using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Newtonsoft.Json.Linq;

namespace EverDefault.App
{
    /// <summary>One modal conflict list. Its rows never edit the shared polling snapshot.</summary>
    internal sealed class ConflictResolution
    {
        private readonly IAppConnection _host;
        private bool _busy;

        internal ConflictResolution(IAppConnection host, IEnumerable<RuleBase> rules, IEnumerable<Guid> ids)
        {
            _host = host;
            Rows = Project(rules, ids);
        }

        internal IReadOnlyList<ConflictRow> Rows { get; private set; }
        internal bool Closed { get; private set; }
        internal void Close() => Closed = true;

        internal bool CanDisable(ConflictRow row) =>
            !Closed && !_busy && row != null && row.Rule.Enabled && Rows.Contains(row);

        internal async Task<string> DisableAsync(ConflictRow row)
        {
            if (!CanDisable(row)) return null;
            _busy = true;
            var submitted = false;
            var saved = false;
            try
            {
                // A modal window can outlive the conflict or even the rule itself.
                var before = await ReadAsync();
                if (Closed) return null;
                var latest = before.Rules.SingleOrDefault(r => r.Id == row.Rule.Id);
                if (!before.ConflictingRuleIds.Contains(row.Rule.Id) ||
                    !RuleDraft.StillCurrent(row.Rule, latest, _host.ServiceRunning))
                {
                    Rows = Project(before.Rules, before.ConflictingRuleIds);
                    return "规则或冲突已变化，未停用。请核对最新列表。";
                }

                var copy = RuleClone.Clone(latest);
                copy.Enabled = false;
                submitted = true;
                // A different client can resolve the pair even without changing this rule.
                var response = await ConditionalRules.SaveAsync(
                    _host, new[] { copy }, new[] { row.Rule }, requireConflict: true, canSubmit: () => !Closed);
                if (Closed) return null;
                if (response?.Success != true)
                    throw new InvalidDataException(response?.Error ?? "未收到保存结果。");

                saved = true;
                var after = await ReadAsync();
                if (Closed) return null;
                if (before.StartedUtc != after.StartedUtc || after.Rules.Any(r => r.Id == copy.Id && r.Enabled))
                    throw new InvalidDataException("后台或规则再次发生变化。");
                Rows = Project(after.Rules, after.ConflictingRuleIds);
                return null;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                if (Closed) return null;
                // A timeout may have committed the save. Never offer the old rows for a retry.
                Rows = Array.Empty<ConflictRow>();
                return (saved ? "已提交停用，但无法刷新冲突。" :
                    submitted ? "未能确认停用结果。" : "无法核对冲突，未停用。") +
                    "请重新打开冲突列表核对。\n" + ex.Message;
            }
            finally
            {
                _busy = false;
                // The caller refreshes when the dialog exits, possibly before the save completes.
                if (submitted && Closed) _host.Refresh();
            }
        }

        private async Task<RuleListResult> ReadAsync()
        {
            var response = await _host.SendAsync(IpcProtocol.CommandGetRules, RuleListQuery.Summary);
            if (response?.Success != true || string.IsNullOrWhiteSpace(response.Payload))
                throw new InvalidDataException(response?.Error ?? "未收到规则列表。");
            return await Task.Run(() =>
            {
                var result = RuleCodec.DeserializeObject<RuleListResult>(response.Payload);
                // RuleListResult initializes both lists even if omitted from the reply.
                if (result?.Rules == null || result.ConflictingRuleIds == null || result.Rules.Any(r => r == null))
                    throw new InvalidDataException("后台冲突列表不完整。");
                if (result.Rules.Count == 0 || result.ConflictingRuleIds.Count == 0)
                {
                    var json = JObject.Parse(response.Payload);
                    if (!(json.GetValue("Rules", StringComparison.OrdinalIgnoreCase) is JArray) ||
                        !(json.GetValue("ConflictingRuleIds", StringComparison.OrdinalIgnoreCase) is JArray))
                        throw new InvalidDataException("后台冲突列表不完整。");
                }
                var missing = new HashSet<Guid>(result.ConflictingRuleIds);
                if (missing.Count > 0)
                {
                    foreach (var rule in result.Rules)
                        if (rule.Enabled) missing.Remove(rule.Id);
                    if (missing.Count > 0)
                        throw new InvalidDataException("后台冲突列表与规则不匹配。");
                }
                return result;
            });
        }

        private static List<ConflictRow> Project(IEnumerable<RuleBase> rules, IEnumerable<Guid> ids)
        {
            var wanted = new HashSet<Guid>(ids ?? Enumerable.Empty<Guid>());
            return (rules ?? Enumerable.Empty<RuleBase>())
                .Where(r => r != null && r.Enabled && wanted.Remove(r.Id))
                .Select(r => new ConflictRow(r)).ToList();
        }
    }
}
