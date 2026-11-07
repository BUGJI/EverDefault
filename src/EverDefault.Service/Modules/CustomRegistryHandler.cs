using System;
using System.Collections.Generic;
using System.Linq;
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
        private const char Separator = '\u0000';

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
        private IReadOnlyList<RegistryValueData> CaptureTargetValues(CustomRegistryRule rule)
        {
            var valueName = rule.ValueName ?? string.Empty;
            return RegistrySnapshotter.Capture(_ctx.Registry, ResolvePatterns(rule.KeyPatterns), true)
                .Where(v => string.Equals(v.Name ?? string.Empty, valueName,
                    StringComparison.OrdinalIgnoreCase))
                .ToList();
        }

        public void CaptureBaseline(RuleBase rule)
        {
            var custom = rule as CustomRegistryRule;
            if (custom == null)
                return;

            var values = CaptureTargetValues(custom);
            var records = values.Select(v => new BaselineRecord
            {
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

        private static RuleAction EffectiveAction(CustomRegistryRule rule)
        {
            return rule.OnMismatch != RuleAction.Restore ? rule.OnMismatch : rule.Action;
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
            var current = CaptureTargetValues(custom);
            var currentMap = current.ToDictionary(v => v.KeyPath + Separator + v.Name, v => v,
                StringComparer.OrdinalIgnoreCase);

            var baseline = _ctx.Baselines.GetForRule(rule.Id)
                .ToDictionary(b => b.KeyPath + Separator + b.ValueName, b => b,
                    StringComparer.OrdinalIgnoreCase);

            var expectedMode = custom.MatchType != ValueMatchType.AnyChange && custom.ExpectedData != null;

            // Present (or newly added) values.
            foreach (var value in current)
            {
                BaselineRecord desired;
                if (expectedMode)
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
                else if (baseline.TryGetValue(value.KeyPath + Separator + value.Name, out desired))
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
                    // Value appeared that was not in the baseline: baseline says "absent".
                    if (!Apply(custom, rule, value, null, origin, "unexpected new value"))
                        failed = true;
                }
            }

            // Values removed since the baseline.
            foreach (var record in baseline.Values)
            {
                if (currentMap.ContainsKey(record.KeyPath + Separator + record.ValueName))
                    continue;

                var removed = new RegistryValueData
                {
                    KeyPath = record.KeyPath,
                    Name = record.ValueName,
                    Exists = false
                };
                if (!Apply(custom, rule, removed, record, origin, "value deleted"))
                    failed = true;
            }

            return failed
                ? RuleRunOutcome.Failed("部分自定义注册表值未能还原")
                : RuleRunOutcome.Ok();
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
                    return System.Text.RegularExpressions.Regex.IsMatch(
                        value.Data ?? string.Empty, expected,
                        System.Text.RegularExpressions.RegexOptions.IgnoreCase);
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
            var action = rule.OnMismatch != RuleAction.Restore ? rule.OnMismatch : baseRule.Action;

            if (_ctx.Settings != null && !_ctx.Settings.MonitoringEnabled)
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
                        else
                        {
                            _ctx.Registry.DeleteValue(current.KeyPath, current.Name);
                            result = "removed";
                        }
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
