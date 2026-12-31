using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Newtonsoft.Json;

namespace EverDefault.App.Services
{
    /// <summary>Only the polling worker mutates the cache. Published lists are never edited.</summary>
    public sealed class StatusPollingService
    {
        private const int LogPageSize = 500;
        private readonly Func<string, object, IpcResponse> _send;
        private List<RuleRow> _rules;
        private List<string> _conflicts;
        private List<Guid> _conflictingIds;
        private Dictionary<Guid, RuleBase> _ruleMap;
        private List<ChangeLogEntry> _entries;
        private List<ActivityItem> _logs;
        private int _revision;
        private long _lastId;
        private int _logGeneration;
        private int _logRetentionRevision;
        private DateTime _startedUtc;
        private bool _loaded;

        public StatusPollingService(PipeClient client) : this(client.Send) { }

        internal StatusPollingService(Func<string, object, IpcResponse> send)
        {
            _send = send;
        }

        public RefreshSnapshot Fetch()
        {
            var response = _send(IpcProtocol.CommandGetStatus, null);
            var status = Read(response, PipeJson.Deserialize<ServiceStatus>);
            if (status == null || !status.Running)
                return new RefreshSnapshot { StatusError = response?.Error ?? "未收到有效的后台状态" };

            var restart = !_loaded || status.StartedUtc != _startedUtc;
            var revisioned = status.RulesRevision != 0 || status.LogLastId != 0;
            var changed = restart || !revisioned || _revision != status.RulesRevision;

            // Do not advance either cursor until the corresponding response is usable.
            // A failed first poll of a new service must not pin the old revision.
            if (changed)
            {
                var result = Read(_send(IpcProtocol.CommandGetRules, RuleListQuery.Summary),
                    RuleCodec.DeserializeObject<RuleListResult>);
                if (result?.Rules == null || result.Rules.Any(rule => rule == null) ||
                    (result.StartedUtc != default(DateTime) && result.StartedUtc != status.StartedUtc) ||
                    (result.RulesRevision != 0 && result.RulesRevision != status.RulesRevision) ||
                    (status.RuleCount > 0 && result.Rules.Count != status.RuleCount))
                    return new RefreshSnapshot { RulesUnavailable = true, StatusError = "暂时无法同步后台规则，正在重试。" };

                _ruleMap = new Dictionary<Guid, RuleBase>(result.Rules.Count);
                _rules = new List<RuleRow>(result.Rules.Count);
                foreach (var rule in result.Rules)
                {
                    _rules.Add(new RuleRow(rule));
                    if (!_ruleMap.ContainsKey(rule.Id)) _ruleMap.Add(rule.Id, rule);
                }
                _conflicts = result.Conflicts ?? new List<string>();
                _conflictingIds = result.ConflictingRuleIds ?? new List<Guid>();
                _revision = status.RulesRevision;
            }

            var trimmed = !restart && _logRetentionRevision != status.LogRetentionRevision;
            var cleared = !restart && (_logGeneration != status.LogGeneration ||
                                        (!trimmed && status.LogLastId < _lastId));
            if (restart || cleared || trimmed)
            {
                _entries = null;
                _logs = trimmed ? new List<ActivityItem>() : null;
                _lastId = 0;
                _logGeneration = status.LogGeneration;
                _logRetentionRevision = status.LogRetentionRevision;
            }

            var full = _entries == null || !revisioned || status.LogLastId - _lastId >= LogPageSize;
            var refresh = full || status.LogLastId > _lastId;
            var success = !refresh || LoadLog(full, changed, status.LogLastId);
            if (changed && _entries != null && (!refresh || !success))
                _logs = _entries.ConvertAll(entry => ActivityFactory.BuildItem(entry, _ruleMap));

            _loaded = true;
            _startedUtc = status.StartedUtc;
            return new RefreshSnapshot
            {
                ServiceRunning = true, Status = status, NewSession = restart,
                Rules = _rules, RulesChanged = changed, Conflicts = _conflicts,
                ConflictingRuleIds = _conflictingIds, Logs = _logs,
                LogsChanged = restart || cleared || trimmed || changed || refresh && success,
                LogReset = cleared,
                LogUnavailable = !success
            };
        }

        private static T Read<T>(IpcResponse response, Func<string, T> parse) where T : class
        {
            if (response == null || !response.Success || string.IsNullOrWhiteSpace(response.Payload))
                return null;
            try { return parse(response.Payload); }
            catch (JsonException) { return null; }
        }

        private LogPage Page(long? after)
        {
            var response = _send(IpcProtocol.CommandGetLog, new LogQuery { Max = LogPageSize, AfterId = after });
            return Read(response, PipeJson.Deserialize<LogPage>);
        }

        private bool LoadLog(bool full, bool rebuild, long expectedLast)
        {
            var page = Page(full ? (long?)null : _lastId);
            if (!full && !Contiguous(page))
            {
                // A trim, burst or restart can race the status read. Ask for the
                // newest window instead of appending a partial or reordered delta.
                full = true;
                page = Page(null);
            }
            if (page?.Entries == null || page.Entries.Count > LogPageSize ||
                page.Entries.Any(e => e == null)) return false;

            var entries = page.Entries;
            if (full)
            {
                // A missing or incomplete response must not silently replace a valid
                // window or advance the cursor past entries the UI has never seen.
                var newest = entries.Count == 0 ? 0 : entries[0].Id;
                if (newest < expectedLast || (entries.Count != 0 && entries[entries.Count - 1].Id <= 0))
                    return false;
                for (int i = 1; i < entries.Count; i++)
                    if (entries[i].Id >= entries[i - 1].Id) return false;
            }
            else entries.Reverse(); // wire deltas are oldest first

            int keep = full ? 0 : Math.Min(LogPageSize - entries.Count, _entries.Count);
            var next = new List<ChangeLogEntry>(entries.Count + keep);
            var items = new List<ActivityItem>(entries.Count + keep);
            foreach (var entry in entries)
            {
                next.Add(entry);
                items.Add(ActivityFactory.BuildItem(entry, _ruleMap));
            }
            for (int i = 0; i < keep; i++)
            {
                next.Add(_entries[i]);
                items.Add(rebuild ? ActivityFactory.BuildItem(_entries[i], _ruleMap) : _logs[i]);
            }
            _entries = next;
            _logs = items;
            _lastId = next.Count > 0 ? next[0].Id : 0;
            return true;
        }

        private bool Contiguous(LogPage page)
        {
            if (page?.Entries == null || page.Entries.Count == 0 || page.Entries.Count > LogPageSize)
                return false;
            long previous = _lastId;
            foreach (var entry in page.Entries)
            {
                if (entry == null || previous == long.MaxValue || entry.Id != previous + 1) return false;
                previous = entry.Id;
            }
            return page.LastId == 0 || page.LastId == previous;
        }
    }
}
