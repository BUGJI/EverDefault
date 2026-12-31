using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Core.Os;
using EverDefault.Core.Storage;
using EverDefault.Ipc;
using EverDefault.Persistence;
using EverDefault.Registry.Access;
using EverDefault.Registry.Users;
using EverDefault.Service.Modules;

namespace EverDefault.Service.Hosting
{
    /// <summary>
    /// Hosts the monitoring engine: owns lifecycle, rule reloads, log maintenance, the IPC
    /// pipe, and wiring between the catalog, watchers, scheduler, and execution service.
    /// </summary>
    public sealed class EngineHost : IDisposable
    {
        private const int MaxLogEntries = 5000;

        private readonly IRuleStore _rules;
        private readonly IBaselineStore _baselines;
        private readonly IChangeLogStore _log;
        private readonly ISettingsStore _settings;
        private readonly SettingsWriter _settingsWriter;
        private readonly OsInfo _os;
        private readonly Dictionary<RuleModule, IRuleModuleHandler> _handlers;
        private readonly ModuleContext _context;
        private readonly EngineMetrics _metrics = new EngineMetrics();
        private readonly RuleCatalog _catalog = new RuleCatalog();
        private readonly RegistryWatchManager _watchers;
        private readonly RuleScheduler _scheduler;
        private readonly RuleExecutionService _execution;
        private readonly NameSpaceOperations _nameSpaces;
        private readonly object _reloadSync = new object();
        private readonly RuleChangeWriter _ruleChanges;
        private volatile IpcAuthorizationPolicy _authorization =
            new IpcAuthorizationPolicy(ServiceHostMode.User, null);

        private Timer _userWatch;
        private Timer _logMaintenance;
        private PipeServer _pipe;
        private volatile UserScope _userScope;
        private List<string> _scopeSids = new List<string>();
        private DateTime _startedUtc;
        private int _logGeneration;
        private int _logRetentionRevision;
        private bool _disposed;

        public event Action<string> Trace;

        /// <summary>Set by the program entry point: temporary console (User) or installed service.</summary>
        public ServiceHostMode HostMode { get; set; } = ServiceHostMode.User;

        internal IpcAuthorizationPolicy AuthorizationPolicy
        {
            get { return _authorization; }
        }

        public EngineHost(
            IRuleStore rules,
            IBaselineStore baselines,
            IChangeLogStore log,
            ISettingsStore settings,
            IRegistryAccess registry,
            OsInfo os)
        {
            _rules = rules;
            _baselines = baselines;
            _log = log;
            _settings = settings;
            _settingsWriter = new SettingsWriter(settings);
            _os = os;

            log.Appended += _metrics.OnLogAppended;
            _userScope = new UserScope(settings.Load().TargetUserScope);

            _context = new ModuleContext
            {
                Registry = registry,
                Baselines = baselines,
                Log = log,
                GetSettings = settings.Load,
                Os = os,
                GetUserScope = () => _userScope,
                Trace = message => RaiseTrace(message)
            };

            _handlers = new Dictionary<RuleModule, IRuleModuleHandler>
            {
                { RuleModule.CustomRegistry, new CustomRegistryHandler(_context) },
                { RuleModule.NameSpace, new NameSpaceHandler(_context) },
                { RuleModule.DefaultApp, new DefaultAppHandler(_context) }
            };

            _watchers = new RegistryWatchManager(OnWatcherChanged, RaiseTrace);
            _scheduler = new RuleScheduler(OnRuleDue, RaiseTrace);
            _execution = new RuleExecutionService(settings, _catalog, _handlers, os, RaiseTrace);
            _nameSpaces = new NameSpaceOperations(
                registry,
                () => _userScope,
                new NameSpaceBackupStore(),
                RaiseTrace);
            _ruleChanges = new RuleChangeWriter(_reloadSync, _catalog, Reload, () => _disposed);
        }

        public void Start()
        {
            _startedUtc = DateTime.UtcNow;
            UpgradeLegacyDefaultAppRules();
            Reload();

            MaintainLog(_settings.Load());
            _metrics.SetLogLastId(_log.LastId);
            _logMaintenance = new Timer(OnLogMaintenanceTick, null, 60000, 3600000);

            _pipe = new PipeServer(
                IpcProtocol.PipeName,
                HostMode,
                new IpcDispatcher(this, RaiseTrace).Handle);
            _pipe.Log += RaiseTrace;
            _pipe.Start();

            // Only an installed service starts before a user logs on, so only it needs the
            // fallback re-check. Console (user) mode already runs inside a loaded profile.
            if (HostMode == ServiceHostMode.Service)
                _userWatch = new Timer(OnUserWatchTick, null, 60000, 60000);

            RaiseTrace("engine started on " + _os);
        }

        /// <summary>Reloads rules and rebuilds watchers/scheduler. Serialized across callers.</summary>
        public void Reload()
        {
            lock (_reloadSync)
            {
                if (_disposed) return;
                var settings = _settings.Load();
                _authorization = new IpcAuthorizationPolicy(HostMode, settings.ServiceAuthorizedSids);
                _userScope = new UserScope(settings.TargetUserScope);
                _scopeSids = _userScope.Sids
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                var snapshot = _catalog.Rebuild(_rules.GetAll());
                var family = settings.OsOverride != OsFamily.Unknown
                    ? settings.OsOverride
                    : _os.Family;

                var plans = new List<WatchPlan>();
                var scheduled = new List<RuleBase>();

                foreach (var rule in snapshot.CopyRules())
                {
                    if (!rule.Enabled || snapshot.IsConflicting(rule.Id) || !rule.Supports(family))
                        continue;

                    IRuleModuleHandler handler;
                    if (!_handlers.TryGetValue(rule.Module, out handler))
                        continue;

                    if (rule.Mode == RuleMode.Schedule)
                    {
                        scheduled.Add(rule);
                        continue;
                    }

                    if (rule.Mode == RuleMode.Manual)
                        continue;

                    foreach (var target in handler.GetWatchTargets(rule))
                    {
                        plans.Add(new WatchPlan
                        {
                            Rule = rule,
                            Handler = handler,
                            Target = target
                        });
                    }
                }

                _execution.PublishAutomaticPlan(snapshot, scheduled.Concat(plans.Select(plan => plan.Rule)));
                _watchers.Rebuild(plans);
                _scheduler.Configure(scheduled);
            }
        }

        public void StopMonitoring()
        {
            lock (_reloadSync)
            {
                _execution.StopAutomatic();
                _watchers.StopAll();
                _scheduler.Stop();
            }
        }

        /// <summary>Re-checks the loaded user hives and reloads when the resolved scope changes.</summary>
        private void OnUserWatchTick(object state)
        {
            try
            {
                if (_settings.Load().TargetUserScope != UserScopeMode.AllUsers)
                    return;

                var current = new UserScope(UserScopeMode.AllUsers).Sids
                    .OrderBy(s => s, StringComparer.OrdinalIgnoreCase)
                    .ToList();

                bool changed;
                lock (_reloadSync)
                    changed = !_scopeSids.SequenceEqual(current, StringComparer.OrdinalIgnoreCase);

                if (!changed)
                    return;

                RaiseTrace("user scope changed to " + current.Count + " user(s); reloading");
                Reload();
            }
            catch (Exception ex)
            {
                RaiseTrace("user watch: " + ex.Message);
            }
        }

        /// <summary>Called on session logon/unlock: rebuild the per-user scope once the hive loads.</summary>
        public void OnUserSessionChanged()
        {
            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(2500);
                try
                {
                    Reload();
                }
                catch (Exception ex)
                {
                    RaiseTrace("session reload: " + ex.Message);
                }
            });
        }

        private void OnWatcherChanged(RuleBase rule, IRuleModuleHandler handler)
        {
            _execution.RunAutomatic(rule, handler, ChangeOrigin.Watcher);
        }

        private void OnRuleDue(RuleBase rule)
        {
            IRuleModuleHandler handler;
            if (rule != null && _handlers.TryGetValue(rule.Module, out handler))
                _execution.RunAutomatic(rule, handler, ChangeOrigin.Scheduler);
        }

        private void MaintainLog(AppSettings settings)
        {
            try
            {
                var days = settings == null ? 30 : settings.LogRetentionDays;
                if (days <= 0)
                    days = 30;

                if (_log.Maintenance(DateTime.UtcNow.AddDays(-days), MaxLogEntries) > 0)
                    Interlocked.Increment(ref _logRetentionRevision);
            }
            catch (Exception ex)
            {
                RaiseTrace("log maintenance: " + ex.Message);
            }
        }

        private void OnLogMaintenanceTick(object state)
        {
            MaintainLog(_settings.Load());
        }

        /// <summary>
        /// One-time upgrade: merges legacy per-extension default-app rules (one rule per
        /// ProgId) into grouped rules that carry a per-extension ProgId map.
        /// </summary>
        private void UpgradeLegacyDefaultAppRules()
        {
            try
            {
                var rules = _rules.GetAll().ToList();
                if (DefaultAppRuleGrouper.Upgrade(rules))
                {
                    _rules.ReplaceAll(rules);
                    RaiseTrace("merged legacy default-app rules; " + rules.Count + " rule(s) remain");
                }
            }
            catch (Exception ex)
            {
                RaiseTrace("default-app rule upgrade failed: " + ex.Message);
            }
        }

        // ---- operations used by the IPC dispatcher ----

        public ServiceStatus GetStatus()
        {
            var snapshot = _catalog.Read(out var revision);
            var settings = _settings.Load();

            return new ServiceStatus
            {
                Running = true,
                MonitoringEnabled = settings.MonitoringEnabled,
                PauseUntilUtc = settings.PauseUntilUtc,
                HostMode = HostMode,
                OsDescription = _os.ToString(),
                Version = typeof(EngineHost).Assembly.GetName().Version.ToString(),
                StartedUtc = _startedUtc,
                ActiveWatchers = _watchers.ActiveCount,
                RuleCount = snapshot.RuleCount,
                ObservedCount = _metrics.ObservedCount,
                BlockedCount = _metrics.BlockedCount,
                FailedCount = _metrics.FailedCount,
                RulesRevision = revision,
                LogGeneration = Volatile.Read(ref _logGeneration),
                LogRetentionRevision = Volatile.Read(ref _logRetentionRevision),
                LogLastId = _log.LastId
            };
        }

        public RuleListResult GetRules()
        {
            var snapshot = _catalog.Read(out var revision);
            return new RuleListResult
            {
                RulesRevision = revision,
                StartedUtc = _startedUtc,
                Rules = snapshot.CopyRules(),
                Conflicts = snapshot.ConflictMessages(),
                ConflictingRuleIds = snapshot.Conflicting.ToList()
            };
        }

        internal List<string> GetConflicts() => _catalog.Current.ConflictMessages();

        internal IpcResponse ChangeRules(RuleChange change) =>
            _ruleChanges.Apply(change, _startedUtc, SaveRules, DeleteRules,
                _execution.RunRulesNow, _execution.RunAllNow);

        public void SaveRule(RuleBase rule)
        {
            SaveRules(new[] { rule });
        }

        public void SaveRules(IEnumerable<RuleBase> rules)
        {
            var list = (rules ?? Enumerable.Empty<RuleBase>())
                .Where(r => r != null)
                .ToList();
            if (list.Count == 0)
                return;

            _ruleChanges.Commit(() =>
            {
                RuleStoreBatch.Commit(_rules, _baselines, () => _rules.UpsertMany(list), () =>
                {
                    foreach (var rule in list)
                    {
                        IRuleModuleHandler handler;
                        if (_handlers.TryGetValue(rule.Module, out handler))
                            handler.CaptureBaseline(rule);
                    }
                });
            });
        }

        public void DeleteRule(Guid id)
        {
            DeleteRules(new[] { id });
        }

        public void DeleteRules(IEnumerable<Guid> ids)
        {
            var list = (ids ?? Enumerable.Empty<Guid>()).Distinct().ToList();
            if (list.Count == 0)
                return;

            _ruleChanges.Commit(() =>
            {
                RuleStoreBatch.Commit(_rules, _baselines, () => _rules.DeleteMany(list),
                    () => _baselines.DeleteForRules(list));
            });
        }

        public RunNowResult RunAllNow()
        {
            return _execution.RunAllNow();
        }

        /// <summary>Runs a single rule once, even when its mode is Manual.</summary>
        public RunNowResult RunRuleNow(Guid id)
        {
            return _execution.RunRuleNow(id);
        }

        /// <summary>Runs several rules by id once, even when they are in Manual mode.</summary>
        public RunNowResult RunRulesNow(IEnumerable<Guid> ids)
        {
            return _execution.RunRulesNow(ids);
        }

        /// <summary>
        /// Saves the given rules and then applies them immediately. Use this for edits and
        /// newly added protections; pause/enable toggles should keep using the plain save.
        /// </summary>
        public RunNowResult SaveRuleAndRun(RuleBase rule)
        {
            return SaveRulesAndRun(new[] { rule });
        }

        public RunNowResult SaveRulesAndRun(IEnumerable<RuleBase> rules)
        {
            var list = (rules ?? Enumerable.Empty<RuleBase>())
                .Where(r => r != null)
                .ToList();
            if (list.Count == 0)
                return new RunNowResult { Message = "没有可保存的规则。" };

            RuleCatalogSnapshot saved;
            lock (_reloadSync)
            {
                SaveRules(list);
                saved = _catalog.Current;
            }

            // Upsert keeps the last definition for a repeated ID. Run only the
            // published definition, once, rather than replaying discarded input.
            var result = _execution.RunRulesNow(list.Select(rule => rule.Id), saved);
            result.Message = "已保存。" + result.Message;
            return result;
        }

        public IReadOnlyList<ChangeLogEntry> GetLog(int max, Guid? ruleId, long? afterId = null)
        {
            return afterId.HasValue
                ? _log.QueryAfter(afterId.Value, max)
                : _log.Query(max, ruleId);
        }

        public long GetLogLastId()
        {
            return _log.LastId;
        }

        public void ClearLog()
        {
            _log.Clear();
            _metrics.Reset();
            Interlocked.Increment(ref _logGeneration);
        }

        public AppSettings GetSettings()
        {
            return _settings.Load();
        }

        public void SaveSettings(AppSettings settings, AppSettings expected = null)
        {
            _settingsWriter.Save(settings, expected);
            MaintainLog(_settings.Load());
            Reload();
        }

        public void SetMonitoring(bool enabled)
        {
            _settingsWriter.SetMonitoring(enabled);
            Reload();
        }

        public void PauseAll(int minutes)
        {
            _settingsWriter.SetPause(DateTime.UtcNow.AddMinutes(Math.Max(1, minutes)));
        }

        public void ResumeAll()
        {
            _settingsWriter.SetPause(null);
        }

        public List<NameSpaceScanEntry> ScanNameSpaces()
        {
            return _nameSpaces.Scan();
        }

        public List<NameSpaceBackupInfo> ListNameSpaceBackups()
        {
            return _nameSpaces.ListBackups();
        }

        public NameSpaceRestoreResult RestoreLatestNameSpaceBackup()
        {
            return _nameSpaces.RestoreLatest();
        }

        public NameSpaceRestoreResult RestoreNameSpaceBackup(string id)
        {
            return _nameSpaces.Restore(id);
        }

        private void RaiseTrace(string message)
        {
            var handler = Trace;
            if (handler != null)
                handler(message);
        }

        public void Dispose()
        {
            lock (_reloadSync)
            {
                if (_disposed) return;
                _disposed = true;
                _execution.StopAutomatic();
            }
            _watchers.Dispose();
            _scheduler.Dispose();

            if (_userWatch != null)
            {
                _userWatch.Dispose();
                _userWatch = null;
            }

            if (_logMaintenance != null)
            {
                _logMaintenance.Dispose();
                _logMaintenance = null;
            }

            _log.Appended -= _metrics.OnLogAppended;
            _log.Flush();

            _pipe?.Dispose();
        }
    }
}
