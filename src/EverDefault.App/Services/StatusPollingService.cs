using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App.Services
{
    /// <summary>
    /// Polls the engine and maintains the incremental rule/log caches. Runs on a worker
    /// thread; the returned snapshot is applied on the UI thread by the caller.
    /// </summary>
    public sealed class StatusPollingService
    {
        private const int LogPageSize = 500;

        private readonly PipeClient _client;

        private List<RuleRow> _cachedRules;
        private List<string> _cachedConflicts;
        private List<Guid> _cachedConflictingIds;
        private List<ChangeLogEntry> _cachedLogEntries;
        private List<ActivityItem> _cachedLogs;
        private readonly Dictionary<long, ActivityItem> _activityCache =
            new Dictionary<long, ActivityItem>();
        private int _cachedRulesRevision = -1;
        private long _cachedLogLastId = -1;
        private DateTime _cachedStartedUtc = DateTime.MinValue;
        private bool _snapshotLoaded;

        public StatusPollingService(PipeClient client)
        {
            _client = client;
        }

        public RefreshSnapshot Fetch()
        {
            var snapshot = new RefreshSnapshot();

            var statusResponse = _client.Send(IpcProtocol.CommandGetStatus);
            snapshot.ServiceRunning = statusResponse.Success;
            snapshot.StatusError = statusResponse.Error;
            if (!statusResponse.Success)
                return snapshot;

            var status = PipeJson.Deserialize<ServiceStatus>(statusResponse.Payload);
            snapshot.Status = status;
            if (status == null)
                return snapshot;

            var serviceRestarted = !_snapshotLoaded || status.StartedUtc != _cachedStartedUtc;

            // Older engines do not report revisions; fall back to fetching every poll.
            var revisioned = status.RulesRevision != 0 || status.LogLastId != 0;

            if (!revisioned || serviceRestarted || status.RulesRevision != _cachedRulesRevision)
            {
                var rulesResponse = _client.Send(IpcProtocol.CommandGetRules);
                if (rulesResponse.Success)
                {
                    var result = RuleCodec.DeserializeObject<RuleListResult>(rulesResponse.Payload);
                    if (result != null)
                    {
                        _cachedRules = result.Rules.Select(r => new RuleRow(r)).ToList();
                        _cachedConflicts = result.Conflicts ?? new List<string>();
                        _cachedConflictingIds = result.ConflictingRuleIds ?? new List<Guid>();
                        _cachedRulesRevision = status.RulesRevision;
                        _activityCache.Clear();
                        snapshot.RulesChanged = true;
                    }
                }
            }

            snapshot.Rules = _cachedRules;
            snapshot.Conflicts = _cachedConflicts;
            snapshot.ConflictingRuleIds = _cachedConflictingIds;

            var logReset = !revisioned || serviceRestarted || status.LogLastId < _cachedLogLastId;
            if (logReset)
            {
                FetchFullLog(snapshot);
            }
            else if (status.LogLastId > _cachedLogLastId)
            {
                if (!FetchIncrementalLog())
                    FetchFullLog(snapshot);
                else
                    snapshot.LogsChanged = true;
            }

            // Rule names/targets appear in log text; rebuild when the rules changed. A full
            // log reset already rebuilt everything with the new rules.
            if (snapshot.RulesChanged && !logReset && _cachedLogEntries != null)
            {
                _activityCache.Clear();
                var ruleMap = CurrentRuleMap();
                foreach (var entry in _cachedLogEntries)
                {
                    var item = ActivityFactory.BuildItem(entry, ruleMap);
                    if (item != null)
                        _activityCache[entry.Id] = item;
                }

                snapshot.LogsChanged = true;
            }

            if (snapshot.LogsChanged || _cachedLogs == null)
            {
                _cachedLogs = new List<ActivityItem>(_cachedLogEntries == null ? 0 : _cachedLogEntries.Count);
                if (_cachedLogEntries != null)
                {
                    foreach (var entry in _cachedLogEntries)
                    {
                        ActivityItem item;
                        if (_activityCache.TryGetValue(entry.Id, out item))
                            _cachedLogs.Add(item);
                    }
                }
            }

            snapshot.Logs = _cachedLogs;

            _cachedStartedUtc = status.StartedUtc;
            _snapshotLoaded = true;
            return snapshot;
        }

        private void FetchFullLog(RefreshSnapshot snapshot)
        {
            var response = _client.Send(IpcProtocol.CommandGetLog, new LogQuery { Max = LogPageSize });
            if (!response.Success)
                return;

            var page = PipeJson.Deserialize<LogPage>(response.Payload);
            var entries = page == null ? new List<ChangeLogEntry>() : page.Entries;
            _cachedLogEntries = new List<ChangeLogEntry>(entries);
            _cachedLogLastId = entries.Count > 0
                ? entries[0].Id
                : (page == null ? 0 : page.LastId);

            _activityCache.Clear();
            var ruleMap = CurrentRuleMap();
            foreach (var entry in _cachedLogEntries)
            {
                var item = ActivityFactory.BuildItem(entry, ruleMap);
                if (item != null)
                    _activityCache[entry.Id] = item;
            }

            snapshot.LogsChanged = true;
        }

        private bool FetchIncrementalLog()
        {
            var response = _client.Send(IpcProtocol.CommandGetLog, new LogQuery
            {
                AfterId = _cachedLogLastId,
                Max = LogPageSize
            });
            if (!response.Success)
                return false;

            var page = PipeJson.Deserialize<LogPage>(response.Payload);
            var entries = page == null ? new List<ChangeLogEntry>() : page.Entries;
            if (entries.Count == 0)
                return true;

            if (_cachedLogEntries == null || entries[0].Id > _cachedLogLastId + 1)
                return false;

            var ruleMap = CurrentRuleMap();
            for (var i = 0; i < entries.Count; i++)
            {
                var entry = entries[i];
                _cachedLogEntries.Insert(0, entry);
                var item = ActivityFactory.BuildItem(entry, ruleMap);
                if (item != null)
                    _activityCache[entry.Id] = item;
            }

            while (_cachedLogEntries.Count > LogPageSize)
            {
                var removed = _cachedLogEntries[_cachedLogEntries.Count - 1];
                _cachedLogEntries.RemoveAt(_cachedLogEntries.Count - 1);
                _activityCache.Remove(removed.Id);
            }

            _cachedLogLastId = entries[entries.Count - 1].Id;
            return true;
        }

        private Dictionary<Guid, RuleBase> CurrentRuleMap()
        {
            if (_cachedRules == null)
                return new Dictionary<Guid, RuleBase>();

            return _cachedRules
                .GroupBy(r => r.Rule.Id)
                .ToDictionary(g => g.Key, g => g.First().Rule);
        }
    }
}
