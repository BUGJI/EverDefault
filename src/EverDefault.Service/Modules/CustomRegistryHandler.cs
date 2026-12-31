using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.RegularExpressions;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Core.Util;
using EverDefault.Registry.Access;

namespace EverDefault.Service.Modules
{
    /// <summary>
    /// Custom-registry rules. Desired state comes from the rule's ExpectedData when a
    /// concrete match type is used, otherwise from the baseline captured at save time.
    /// </summary>
    public sealed class CustomRegistryHandler : IRuleModuleHandler
    {
        private readonly ModuleContext _ctx;

        public CustomRegistryHandler(ModuleContext ctx)
        {
            _ctx = ctx;
        }

        public RuleModule Module
        {
            get { return RuleModule.CustomRegistry; }
        }

        public IEnumerable<WatchRegistration> GetWatchTargets(RuleBase rule)
        {
            var custom = rule as CustomRegistryRule;
            if (custom == null || custom.KeyPatterns == null)
                yield break;

            foreach (var pattern in ResolvePatterns(custom.KeyPatterns))
            {
                if (string.IsNullOrWhiteSpace(pattern))
                    continue;

                var root = Wildcard.HasWildcard(pattern) ? Wildcard.StaticPrefix(pattern) : pattern;
                if (!string.IsNullOrEmpty(root))
                    yield return new WatchRegistration { KeyPath = root, Recursive = true };
            }
        }

        /// <summary>
        /// Expands an HKCU pattern to one HKEY_USERS\&lt;SID&gt; pattern per target user so a
        /// service (SYSTEM) can watch/enforce the right profiles. Non-HKCU paths pass through.
        /// </summary>
        private IEnumerable<string> ResolvePatterns(IEnumerable<string> patterns)
        {
            if (patterns == null)
                yield break;

            foreach (var pattern in patterns)
            {
                foreach (var expanded in UserPathExpander.Expand(_ctx.UserScope, pattern))
                    yield return expanded;
            }
        }

        /// <summary>
        /// Captures only the value the rule targets. A custom-registry rule names exactly one
        /// value, so the whole key must never be treated as the rule's scope.
        /// </summary>
        private Dictionary<string, RegistryValueData> CaptureTargetValues(CustomRegistryRule rule,
            IReadOnlyList<BaselineRecord> previous = null)
        {
            var valueName = rule.ValueName ?? string.Empty;
            var targets = new Dictionary<string, RegistryValueData>(StringComparer.OrdinalIgnoreCase);
            foreach (var pattern in ResolvePatterns(rule.KeyPatterns).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (string.IsNullOrWhiteSpace(pattern)) continue;
                if (!Wildcard.HasWildcard(pattern))
                {
                    ReadTarget(targets, pattern, valueName);
                    continue;
                }

                var prefix = Wildcard.StaticPrefix(pattern);
                if (string.IsNullOrEmpty(prefix)) continue;
                foreach (var path in _ctx.Registry.EnumerateSubKeys(prefix, true))
                    if (Wildcard.IsMatch(path, pattern)) ReadTarget(targets, path, valueName);

                // A previously captured child may itself have disappeared. It must
                // still be under this resolved prefix and match the current rule.
                if (previous == null) continue;
                var root = prefix + "\\";
                foreach (var record in previous)
                    if (IsTarget(record, rule) && record.KeyPath.StartsWith(root, StringComparison.OrdinalIgnoreCase)
                        && Wildcard.IsMatch(record.KeyPath, pattern))
                        ReadTarget(targets, record.KeyPath, valueName);
            }
            return targets;
        }

        private static bool IsTarget(BaselineRecord record, CustomRegistryRule rule)
        {
            return record != null && !string.IsNullOrWhiteSpace(record.KeyPath)
                   && (record.RuleId == rule.Id || record.RuleId == Guid.Empty)
                   && string.Equals(record.ValueName ?? string.Empty, rule.ValueName ?? string.Empty,
                       StringComparison.OrdinalIgnoreCase);
        }

        private void ReadTarget(Dictionary<string, RegistryValueData> targets, string path, string name)
        {
            if (targets.ContainsKey(path)) return;
            var value = _ctx.Registry.ReadValue(path, name);
            if (value == null || !string.Equals(value.KeyPath, path, StringComparison.OrdinalIgnoreCase)
                || !string.Equals(value.Name ?? string.Empty, name, StringComparison.OrdinalIgnoreCase))
                throw new InvalidOperationException("无法确认读取到的是规则指定的值。");
            targets.Add(path, value);
        }

        public void CaptureBaseline(RuleBase rule)
        {
            var custom = rule as CustomRegistryRule;
            if (custom == null)
                return;

            var values = CaptureTargetValues(custom);
            bool includeAbsent = UsesBaselineForRestore(custom);
            var records = values.Values.Where(v => v.Exists || (includeAbsent && v.ConfirmedAbsent))
                .Select(v => new BaselineRecord
            {
                RuleId = rule.Id,
                KeyPath = v.KeyPath,
                ValueName = v.Name,
                Exists = v.Exists,
                ValueKind = v.Kind,
                Data = v.Data,
                KeyLastWriteTimeUtc = v.KeyLastWriteTimeUtc
            }).ToList();

            _ctx.Baselines.ReplaceForRule(rule.Id, records);

            // "WritePolicy" is enforced proactively on save as well as on mismatch, so the
            // policy is asserted even before anything changes the monitored key.
            if (EffectiveAction(custom) == RuleAction.WritePolicy)
                SeedPolicy(custom, records);
        }

        internal static RuleAction EffectiveAction(CustomRegistryRule rule)
        {
            return rule.OnMismatch != RuleAction.Restore ? rule.OnMismatch : rule.Action;
        }

        private static bool UsesBaselineForRestore(CustomRegistryRule rule) =>
            EffectiveAction(rule) == RuleAction.Restore &&
            (rule.MatchType == ValueMatchType.AnyChange || rule.ExpectedData == null);

        private static bool HasEvidence(BaselineRecord record, CustomRegistryRule rule)
        {
            if (record == null || !record.HasExistenceState() || record.RuleId != rule.Id ||
                record.RuleId == Guid.Empty) return false;
            if (!record.Exists)
                return record.ValueName != null && record.ValueKind == null && record.Data == null;
            return !string.IsNullOrWhiteSpace(record.ValueKind) && record.Data != null &&
                   CanRoundTrip(record.ValueKind, record.Data);
        }

        /// <summary>Writes the desired value to the policy key when the rule is saved.</summary>
        private void SeedPolicy(CustomRegistryRule rule, List<BaselineRecord> records)
        {
            if (_ctx.Settings != null && !_ctx.Settings.MonitoringEnabled)
                return;

            if (string.IsNullOrWhiteSpace(rule.PolicyKey))
                return;

            string kind;
            string data;

            if (rule.ExpectedData != null)
            {
                data = rule.ExpectedData;
                kind = !string.IsNullOrWhiteSpace(rule.ExpectedKind) ? rule.ExpectedKind : null;
            }
            else
            {
                var match = records.FirstOrDefault(r => r.Exists
                    && string.Equals(r.ValueName ?? string.Empty, rule.ValueName ?? string.Empty,
                        StringComparison.OrdinalIgnoreCase));
                if (match == null)
                    return;

                data = match.Data;
                kind = match.ValueKind;
            }

            if (string.IsNullOrWhiteSpace(kind))
                return;

            var current = new RegistryValueData { KeyPath = rule.PolicyKey, Name = rule.ValueName, Exists = false };
            var desired = new BaselineRecord
            {
                KeyPath = rule.PolicyKey,
                ValueName = rule.ValueName,
                Exists = true,
                ValueKind = kind,
                Data = data
            };

            WritePolicyValue(rule, rule, current, desired, ChangeOrigin.Manual, "保存规则时预写策略");
        }

        public RuleRunOutcome Handle(RuleBase rule, ChangeOrigin origin)
        {
            var custom = rule as CustomRegistryRule;
            if (custom == null)
                return RuleRunOutcome.Ok();

            var failed = false;
            var records = _ctx.Baselines.GetForRule(rule.Id);
            var current = CaptureTargetValues(custom, records);
            var baseline = new Dictionary<string, BaselineRecord>(StringComparer.OrdinalIgnoreCase);
            foreach (var record in records)
            {
                if (!IsTarget(record, custom) || !current.ContainsKey(record.KeyPath)) continue;
                if (baseline.ContainsKey(record.KeyPath))
                    return RuleRunOutcome.Failed("指定的注册表值存在多份基线，未执行更改。");
                baseline.Add(record.KeyPath, record);
            }

            // Validate the entire resolved scope before the first mutation. A
            // missing file, a new profile or a new wildcard child is unknown.
            bool restoreBaseline = UsesBaselineForRestore(custom);
            if (restoreBaseline)
            {
                if (_ctx.Settings?.MonitoringEnabled == false) return RuleRunOutcome.Ok();
                foreach (var value in current.Values)
                {
                    if (baseline.TryGetValue(value.KeyPath, out var record) && HasEvidence(record, custom))
                        continue;
                    const string message = "缺少可信的原始状态，未执行此规则。请核对目标后重新保存以采集基线。";
                    CannotRestore(custom, value, origin, message);
                    return RuleRunOutcome.Failed(message);
                }
            }

            var expectedMode = custom.MatchType != ValueMatchType.AnyChange && custom.ExpectedData != null;
            var explicitRestore = expectedMode && EffectiveAction(custom) == RuleAction.Restore
                && (custom.MatchType == ValueMatchType.Exact || custom.MatchType == ValueMatchType.Regex
                    || custom.MatchType == ValueMatchType.Contains);

            foreach (var value in current.Values)
            {
                baseline.TryGetValue(value.KeyPath, out var desired);
                if (desired != null && !desired.Exists && !restoreBaseline) desired = null;
                // Reading a missing target does not authorize creating a new value.
                if (!value.Exists && desired?.Exists != true) continue;

                if (explicitRestore)
                {
                    if (!RestoreExpected(custom, value, desired, origin)) failed = true;
                }
                else if (!value.Exists)
                {
                    if (!Apply(custom, rule, value, desired, origin, "value deleted")) failed = true;
                }
                else if (expectedMode)
                {
                    if (!MatchesExpected(custom, value))
                    {
                        desired = new BaselineRecord
                        {
                            KeyPath = value.KeyPath,
                            ValueName = value.Name,
                            Exists = true,
                            ValueKind = custom.ExpectedKind ?? value.Kind,
                            Data = custom.ExpectedData
                        };
                        if (!Apply(custom, rule, value, desired, origin, "expected value mismatch"))
                            failed = true;
                    }
                }
                else if (desired?.Exists == true)
                {
                    if (!string.Equals(desired.Data, value.Data, StringComparison.Ordinal)
                        || !string.Equals(desired.ValueKind, value.Kind, StringComparison.Ordinal))
                    {
                        if (!Apply(custom, rule, value, desired, origin, "value changed"))
                            failed = true;
                    }
                }
                else
                {
                    if (!Apply(custom, rule, value, desired, origin, "unexpected new value"))
                        failed = true;
                }
            }

            return failed
                ? RuleRunOutcome.Failed("部分自定义注册表值未能还原")
                : RuleRunOutcome.Ok();
        }

        private bool RestoreExpected(CustomRegistryRule rule, RegistryValueData current,
            BaselineRecord baseline, ChangeOrigin origin)
        {
            var reason = current.Exists ? "expected value mismatch" : "value deleted";
            var kind = string.IsNullOrWhiteSpace(rule.ExpectedKind)
                ? current.Kind ?? baseline?.ValueKind
                : rule.ExpectedKind.Trim();
            BaselineRecord desired = null;
            if (rule.MatchType == ValueMatchType.Exact)
            {
                if (current.Exists && string.Equals(current.Data, rule.ExpectedData, StringComparison.Ordinal)
                    && string.Equals(current.Kind, kind, StringComparison.OrdinalIgnoreCase))
                    return true;
            }
            else if (rule.MatchType == ValueMatchType.Contains)
            {
                if (current.Exists && MatchesExpected(rule, current)) return true;
                if (!current.Exists && baseline != null && (baseline.Data ?? string.Empty)
                    .IndexOf(rule.ExpectedData, StringComparison.OrdinalIgnoreCase) >= 0)
                    desired = baseline;
            }
            else
            {
                bool useBaseline, canRestore;
                try
                {
                    if (current.Exists && SatisfiesPattern(rule, current.Data)) return true;
                    useBaseline = baseline != null && SatisfiesPattern(rule, baseline.Data);
                    canRestore = useBaseline || SatisfiesPattern(rule, rule.ExpectedData);
                }
                catch (ArgumentException)
                {
                    return CannotRestore(rule, current, origin, "正则表达式无效。");
                }
                catch (RegexMatchTimeoutException)
                {
                    return CannotRestore(rule, current, origin, "正则表达式匹配超时。");
                }
                // A pattern describes acceptable text. Prefer the last known
                // valid value, and never write a literal that fails its own test.
                if (!canRestore)
                    return CannotRestore(rule, current, origin, "正则表达式没有可用于还原的匹配值。");
                if (useBaseline) desired = baseline;
            }

            desired = desired ?? new BaselineRecord
            {
                KeyPath = current.KeyPath, ValueName = current.Name,
                Exists = true, ValueKind = kind, Data = rule.ExpectedData
            };
            if (!CanRoundTrip(desired.ValueKind ?? current.Kind, desired.Data))
                return CannotRestore(rule, current, origin, "期望值类型无效或写入后文本会改变，请检查类型和数据格式。");
            return Apply(rule, rule, current, desired, origin, reason);
        }

        // For example, a DWord written as "001" is always read back as "1".
        // Repeating that same write on every notification can never satisfy Exact.
        private static bool CanRoundTrip(string kind, string data)
        {
            var type = RegistryDataConverter.ParseKind(kind);
            if (!Enum.IsDefined(typeof(Microsoft.Win32.RegistryValueKind), type)
                || type == Microsoft.Win32.RegistryValueKind.Unknown || type == Microsoft.Win32.RegistryValueKind.None
                || (kind != null && !string.Equals(type.ToString(), kind, StringComparison.OrdinalIgnoreCase)))
                return false;
            if (type != Microsoft.Win32.RegistryValueKind.DWord && type != Microsoft.Win32.RegistryValueKind.QWord
                && type != Microsoft.Win32.RegistryValueKind.Binary) return true;
            try
            {
                var raw = RegistryDataConverter.Decode(data, type);
                return string.Equals(RegistryDataConverter.Encode(raw, type), data, StringComparison.Ordinal);
            }
            catch (Exception ex) when (ex is FormatException || ex is OverflowException) { return false; }
        }

        private static bool SatisfiesPattern(CustomRegistryRule rule, string data)
        {
            return Regex.IsMatch(data ?? string.Empty, rule.ExpectedData, RegexOptions.IgnoreCase,
                TimeSpan.FromSeconds(1));
        }

        private bool CannotRestore(CustomRegistryRule rule, RegistryValueData current,
            ChangeOrigin origin, string reason)
        {
            if (_ctx.Settings?.MonitoringEnabled == false) return true;
            _ctx.WriteLog(rule, current.KeyPath, current.Name, current.Data, null,
                RuleAction.Restore.ToString(), "failed", origin, reason);
            return false;
        }

        private static bool MatchesExpected(CustomRegistryRule rule, RegistryValueData value)
        {
            var expected = rule.ExpectedData ?? string.Empty;

            switch (rule.MatchType)
            {
                case ValueMatchType.Exact:
                    return string.Equals(value.Data, expected, StringComparison.Ordinal);
                case ValueMatchType.Contains:
                    return (value.Data ?? string.Empty).IndexOf(expected, StringComparison.OrdinalIgnoreCase) >= 0;
                case ValueMatchType.Regex:
                    return SatisfiesPattern(rule, value.Data);
                default:
                    return true;
            }
        }

        private bool Apply(
            CustomRegistryRule rule,
            RuleBase baseRule,
            RegistryValueData current,
            BaselineRecord desired,
            ChangeOrigin origin,
            string reason)
        {
            var action = EffectiveAction(rule);

            if (_ctx.Settings?.MonitoringEnabled == false)
                return true;

            try
            {
                string result;
                switch (action)
                {
                    case RuleAction.LogOnly:
                        result = "logged";
                        break;

                    case RuleAction.Delete:
                        _ctx.Registry.DeleteValue(current.KeyPath, current.Name);
                        result = "deleted";
                        break;

                    case RuleAction.WritePolicy:
                        return WritePolicyValue(rule, baseRule, current, desired, origin, reason);

                    default:
                        if (desired != null && desired.Exists)
                        {
                            _ctx.Registry.WriteValue(current.KeyPath, current.Name,
                                desired.ValueKind ?? current.Kind, desired.Data);
                            result = "restored";
                        }
                        else if (desired != null && !desired.Exists && HasEvidence(desired, rule))
                        {
                            _ctx.Registry.DeleteValue(current.KeyPath, current.Name);
                            result = "removed";
                        }
                        else return CannotRestore(rule, current, origin, "无法确认原值不存在，未删除当前值。");
                        break;
                }

                _ctx.WriteLog(baseRule, current.KeyPath, current.Name, current.Data,
                    desired != null && desired.Exists ? desired.Data : null,
                    action.ToString(), result, origin, reason);
                return true;
            }
            catch (Exception ex)
            {
                _ctx.WriteLog(baseRule, current.KeyPath, current.Name, current.Data, null,
                    action.ToString(), "failed", origin, reason + ": " + ex.Message);
                _ctx.WriteTrace("custom rule failed: " + ex.Message);
                return false;
            }
        }

        /// <summary>
        /// Writes the desired value to the rule's policy key so Windows enforces it, rather
        /// than merely reverting the monitored key. HKCU policy keys are expanded per target user.
        /// </summary>
        private bool WritePolicyValue(
            CustomRegistryRule rule,
            RuleBase baseRule,
            RegistryValueData current,
            BaselineRecord desired,
            ChangeOrigin origin,
            string reason)
        {
            var valueName = rule.ValueName ?? string.Empty;
            var action = RuleAction.WritePolicy.ToString();

            if (string.IsNullOrWhiteSpace(rule.PolicyKey))
            {
                _ctx.WriteLog(baseRule, rule.PolicyKey, valueName, current.Data, null,
                    action, "failed", origin, "未配置策略键(PolicyKey)");
                return false;
            }

            if (desired == null || !desired.Exists)
            {
                _ctx.WriteLog(baseRule, rule.PolicyKey, valueName, current.Data, null,
                    action, "failed", origin, "写策略需要期望值或基线值");
                return false;
            }

            var kind = !string.IsNullOrWhiteSpace(desired.ValueKind) ? desired.ValueKind : current.Kind;

            var targets = ResolvePatterns(new[] { rule.PolicyKey })
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            if (targets.Count == 0)
                targets.Add(rule.PolicyKey);

            var ok = true;
            foreach (var target in targets)
            {
                try
                {
                    _ctx.Registry.WriteValue(target, valueName, kind, desired.Data);
                    _ctx.WriteLog(baseRule, target, valueName, current.Data, desired.Data,
                        action, "restored", origin, "策略已写入: " + reason);
                }
                catch (Exception ex)
                {
                    ok = false;
                    _ctx.WriteLog(baseRule, target, valueName, current.Data, null,
                        action, "failed", origin, "策略写入失败: " + ex.Message);
                    _ctx.WriteTrace("policy write failed: " + ex.Message);
                }
            }

            return ok;
        }
    }
}
