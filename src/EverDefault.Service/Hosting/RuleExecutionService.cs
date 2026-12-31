using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using EverDefault.Core.Model;
using EverDefault.Core.Os;
using EverDefault.Core.Storage;
using EverDefault.Ipc;
using EverDefault.Service.Modules;

namespace EverDefault.Service.Hosting
{
    /// <summary>
    /// Runs rules and owns the concurrency policy: executions of the same rule are
    /// serialized, and two manual runs can never overlap. Handlers report real outcomes.
    /// </summary>
    public sealed class RuleExecutionService
    {
        private readonly ISettingsStore _settings;
        private readonly RuleCatalog _catalog;
        private volatile IReadOnlyDictionary<RuleModule, IRuleModuleHandler> _handlers;
        private readonly OsInfo _os;
        private readonly Action<string> _trace;
        private readonly object _gatesSync = new object();
        private readonly Dictionary<Guid, Gate> _gates = new Dictionary<Guid, Gate>();
        private readonly Func<RuleModule, bool> _hasHandler;
        private volatile AutomaticPlan _automatic;
        private int _manualRunInProgress;

        public RuleExecutionService(
            ISettingsStore settings,
            RuleCatalog catalog,
            IReadOnlyDictionary<RuleModule, IRuleModuleHandler> handlers,
            OsInfo os,
            Action<string> trace)
        {
            _settings = settings;
            _catalog = catalog;
            _handlers = handlers;
            _hasHandler = HasHandler;
            _os = os;
            _trace = trace;
        }

        public bool HasHandler(RuleModule module)
        {
            return _handlers.ContainsKey(module);
        }

        public bool TryGetHandler(RuleModule module, out IRuleModuleHandler handler)
        {
            return _handlers.TryGetValue(module, out handler);
        }

        // Called under the catalog publication lock. In-flight calls keep their original
        // handler and its fixed user scope, while per-rule gates survive the handover.
        internal void PublishHandlers(IReadOnlyDictionary<RuleModule, IRuleModuleHandler> handlers)
        {
            _handlers = handlers;
        }

        public bool IsRunnable(RuleBase rule, AppSettings settings)
        {
            return _catalog.IsRunnable(rule, settings, _os, _hasHandler);
        }

        /// <summary>Runs one rule. A paused or superseded automatic callback is a no-op.</summary>
        public RuleRunOutcome RunRule(
            RuleBase rule, IRuleModuleHandler handler, ChangeOrigin origin, bool honorPause = true)
        {
            return RunChecked(rule, handler, origin, honorPause, _catalog.Current, out _) ?? RuleRunOutcome.Ok();
        }

        // Watch and scheduler callbacks carry the exact plan objects. An old
        // callback must not acquire authority over an edited rule with the same ID.
        private sealed class AutomaticPlan
        {
            internal RuleCatalogSnapshot Source;
            internal HashSet<RuleBase> Rules;
        }

        internal void PublishAutomaticPlan(RuleCatalogSnapshot source, IEnumerable<RuleBase> rules)
        {
            _automatic = new AutomaticPlan { Source = source, Rules = new HashSet<RuleBase>(rules) };
        }

        internal void StopAutomatic() => _automatic = null;

        internal void RunAutomatic(RuleBase rule, IRuleModuleHandler handler, ChangeOrigin origin)
        {
            var plan = _automatic;
            if (plan != null && plan.Rules.Contains(rule))
                RunChecked(rule, handler, origin, true, plan.Source, out _, plan);
        }

        // Null means that the handler was not attempted. Keep this distinct from
        // a handler returning null, which historically means successful completion.
        private RuleRunOutcome RunChecked(RuleBase rule, IRuleModuleHandler handler, ChangeOrigin origin,
            bool honorPause, RuleCatalogSnapshot source, out string skipped, AutomaticPlan plan = null)
        {
            skipped = null;
            if (handler == null) return RuleRunOutcome.Failed("规则模块不可用");
            var id = rule?.Id ?? Guid.Empty;
            var gate = Acquire(id);
            try
            {
                lock (gate)
                {
                    // The caller may have waited behind a slow run. Recheck before
                    // dispatch, including a reload that deleted or edited this rule.
                    var settings = _settings.Load();
                    if (!settings.MonitoringEnabled)
                    {
                        skipped = "保护已关闭";
                        return null;
                    }
                    if (!ReferenceEquals(source, _catalog.Current) ||
                        (plan != null && !ReferenceEquals(plan, _automatic)))
                    {
                        skipped = "配置已重新加载，请核对后重试";
                        return null;
                    }
                    var now = DateTime.UtcNow;
                    if (honorPause && (settings.PauseUntilUtc > now || rule?.PausedUntilUtc > now))
                    {
                        skipped = "保护已暂停";
                        return null;
                    }

                    try
                    {
                        var outcome = handler.Handle(rule, origin) ?? RuleRunOutcome.Ok();
                        if ((!outcome.Succeeded || outcome.IsPartial) && !string.IsNullOrEmpty(outcome.Error))
                            Raise("rule '" + (rule?.Name ?? "?") + "': " + outcome.Error);
                        return outcome;
                    }
                    catch (Exception ex)
                    {
                        Raise("rule '" + (rule?.Name ?? "?") + "' failed: " + ex.Message);
                        return RuleRunOutcome.Failed(ex.Message);
                    }
                }
            }
            finally { Release(id, gate); }
        }

        private bool Eligible(RuleCatalogSnapshot source, RuleBase rule, AppSettings settings)
        {
            return RuleCatalog.IsRunnable(source, rule, settings, _os, _hasHandler);
        }

        public RunNowResult RunAllNow() => RunAllNow(_catalog.Current);

        internal RunNowResult RunAllNow(RuleCatalogSnapshot snapshot)
        {
            var settings = _settings.Load();
            if (!settings.MonitoringEnabled)
                return MonitoringDisabled(snapshot.RuleCount);

            var total = snapshot.RuleCount;
            var eligible = snapshot.CopyRules();
            eligible.RemoveAll(r => !Eligible(snapshot, r, settings));

            if (eligible.Count == 0)
            {
                return new RunNowResult
                {
                    Skipped = total,
                    Message = "没有可执行的保护规则。"
                };
            }

            return ExecuteManualRun(eligible, total, snapshot);
        }

        public RunNowResult RunRuleNow(Guid id)
        {
            var settings = _settings.Load();
            if (!settings.MonitoringEnabled)
                return MonitoringDisabled(1);

            var snapshot = _catalog.Current;
            var rule = snapshot.CopyRule(id);

            if (rule == null)
                return new RunNowResult { Skipped = 1, Message = "规则不存在，可能已被删除。" };

            if (snapshot.IsConflicting(id))
            {
                return new RunNowResult
                {
                    Skipped = 1,
                    Message = "这条规则与其他规则冲突，暂时不会执行。请先处理冲突。"
                };
            }

            if (!Eligible(snapshot, rule, settings))
            {
                return new RunNowResult
                {
                    Skipped = 1,
                    Message = rule.Enabled
                        ? "当前系统不支持这条规则。"
                        : "这条规则已停用，启用后再执行。"
                };
            }

            return ExecuteManualRun(new[] { rule }, 1, snapshot);
        }

        public RunNowResult RunRulesNow(IEnumerable<Guid> ids)
        {
            return RunRulesNow(ids, _catalog.Current);
        }

        internal RunNowResult RunRulesNow(IEnumerable<Guid> ids, RuleCatalogSnapshot snapshot)
        {
            var wanted = (ids ?? Enumerable.Empty<Guid>()).Distinct().ToList();
            if (wanted.Count == 0)
                return new RunNowResult { Message = "没有要执行的规则。" };

            var settings = _settings.Load();
            if (!settings.MonitoringEnabled) return MonitoringDisabled(wanted.Count);
            var eligible = new List<RuleBase>(Math.Min(wanted.Count, snapshot.RuleCount));
            foreach (var id in wanted)
            {
                var rule = snapshot.CopyRule(id);
                if (Eligible(snapshot, rule, settings)) eligible.Add(rule);
            }

            if (eligible.Count == 0)
            {
                return new RunNowResult
                {
                    Skipped = wanted.Count,
                    Message = "没有可执行的规则（不存在/停用/冲突/不适用）。"
                };
            }

            return ExecuteManualRun(eligible, wanted.Count, snapshot);
        }

        /// <summary>Executes the rules synchronously and returns real success/failure counts.</summary>
        public RunNowResult ExecuteManualRun(IReadOnlyList<RuleBase> rules, int total)
        {
            return ExecuteManualRun(rules, total, _catalog.Current);
        }

        private RunNowResult ExecuteManualRun(
            IReadOnlyList<RuleBase> rules, int total, RuleCatalogSnapshot source)
        {
            if (Interlocked.CompareExchange(ref _manualRunInProgress, 1, 0) != 0)
            {
                return new RunNowResult
                {
                    Skipped = total, Message = "上一次手动执行还没结束，请稍候再试。"
                };
            }

            int succeeded = 0, partial = 0, failed = 0;
            string stopped = null;
            try
            {
                foreach (var rule in rules ?? Array.Empty<RuleBase>())
                {
                    if (rule == null || !_handlers.TryGetValue(rule.Module, out var handler))
                    {
                        failed++;
                        continue;
                    }

                    var outcome = RunChecked(rule, handler, ChangeOrigin.Manual, false, source, out stopped);
                    if (outcome == null) break;
                    if (outcome.Succeeded) succeeded++;
                    else if (outcome.IsPartial) partial++;
                    else failed++;
                }
            }
            catch (Exception ex)
            {
                stopped = "执行中断，请核对设置和活动记录";
                Raise("manual run: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _manualRunInProgress, 0);
            }

            int attempted = succeeded + partial + failed;
            int skipped = Math.Max(0, total - attempted);
            Raise("manual run finished: " + attempted + " rule(s)");
            var message = "已执行 " + attempted + " 条规则，完成 " + succeeded + " 条";
            if (partial > 0) message += "，部分完成 " + partial + " 条";
            if (failed > 0) message += "，出错 " + failed + " 条";
            if (skipped > 0) message += "，跳过 " + skipped + " 条";
            message += "。";
            if (stopped != null) message += stopped + "。";
            return new RunNowResult
            {
                Started = attempted != 0, Queued = attempted, Skipped = skipped,
                Succeeded = succeeded, Partial = partial, Failed = failed, Message = message
            };
        }

        private static RunNowResult MonitoringDisabled(int skipped)
        {
            return new RunNowResult
            {
                Skipped = skipped,
                Message = "保护已关闭，请先在设置中开启保护，再执行。"
            };
        }

        // A gate lives only while a caller owns it or waits for it. Repeated
        // add/remove cycles must not keep every historic rule ID alive.
        private sealed class Gate
        {
            public int Users;
        }

        private Gate Acquire(Guid id)
        {
            lock (_gatesSync)
            {
                if (!_gates.TryGetValue(id, out var gate))
                    _gates.Add(id, gate = new Gate());
                gate.Users++;
                return gate;
            }
        }

        private void Release(Guid id, Gate gate)
        {
            lock (_gatesSync)
                if (--gate.Users == 0) _gates.Remove(id);
        }

        internal int Participants(Guid id)
        {
            lock (_gatesSync)
                return _gates.TryGetValue(id, out var gate) ? gate.Users : 0;
        }

        private void Raise(string message)
        {
            try { _trace?.Invoke(message); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // A failing trace sink cannot change the result of a completed rule.
            }
        }
    }
}
