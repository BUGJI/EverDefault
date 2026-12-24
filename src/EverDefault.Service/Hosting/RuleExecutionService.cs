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
        private readonly IReadOnlyDictionary<RuleModule, IRuleModuleHandler> _handlers;
        private readonly OsInfo _os;
        private readonly Action<string> _trace;
        private readonly object _gatesSync = new object();
        private readonly Dictionary<Guid, object> _gates = new Dictionary<Guid, object>();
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

        public bool IsRunnable(RuleBase rule, AppSettings settings)
        {
            return _catalog.IsRunnable(rule, settings, _os, HasHandler);
        }

        /// <summary>Runs one rule. Returns Ok when skipped by a pause; Failed on a real error.</summary>
        public RuleRunOutcome RunRule(
            RuleBase rule, IRuleModuleHandler handler, ChangeOrigin origin, bool honorPause = true)
        {
            if (handler == null)
                return RuleRunOutcome.Failed("规则模块不可用");

            var settings = _settings.Load();
            if (!settings.MonitoringEnabled)
                return RuleRunOutcome.Ok();

            var now = DateTime.UtcNow;
            if (honorPause)
            {
                if (settings.PauseUntilUtc.HasValue && settings.PauseUntilUtc.Value > now)
                    return RuleRunOutcome.Ok();

                if (rule != null && rule.PausedUntilUtc.HasValue && rule.PausedUntilUtc.Value > now)
                    return RuleRunOutcome.Ok();
            }

            var gate = GateFor(rule != null ? rule.Id : Guid.Empty);
            lock (gate)
            {
                try
                {
                    var outcome = handler.Handle(rule, origin) ?? RuleRunOutcome.Ok();
                    if ((!outcome.Succeeded || outcome.IsPartial) && !string.IsNullOrEmpty(outcome.Error))
                        Raise("rule '" + (rule != null ? rule.Name : "?") + "': " + outcome.Error);
                    return outcome;
                }
                catch (Exception ex)
                {
                    Raise("rule '" + (rule != null ? rule.Name : "?") + "' failed: " + ex.Message);
                    return RuleRunOutcome.Failed(ex.Message);
                }
            }
        }

        public RunNowResult RunAllNow()
        {
            var settings = _settings.Load();
            if (!settings.MonitoringEnabled)
                return MonitoringDisabled();

            var snapshot = _catalog.Current;
            var total = snapshot.Rules.Count;
            var eligible = snapshot.Rules.Where(r => IsRunnable(r, settings)).ToList();

            if (eligible.Count == 0)
            {
                return new RunNowResult
                {
                    Skipped = total,
                    Message = "没有可执行的保护规则。"
                };
            }

            return ExecuteManualRun(eligible, total);
        }

        public RunNowResult RunRuleNow(Guid id)
        {
            var settings = _settings.Load();
            if (!settings.MonitoringEnabled)
                return MonitoringDisabled();

            var snapshot = _catalog.Current;
            var rule = snapshot.Rules.FirstOrDefault(r => r.Id == id);
            var conflicting = snapshot.Conflicting.Contains(id);

            if (rule == null)
                return new RunNowResult { Message = "规则不存在，可能已被删除。" };

            if (conflicting)
            {
                return new RunNowResult
                {
                    Message = "这条规则与其他规则冲突，暂时不会执行。请先处理冲突。"
                };
            }

            if (!IsRunnable(rule, settings))
            {
                return new RunNowResult
                {
                    Message = rule.Enabled
                        ? "当前系统不支持这条规则。"
                        : "这条规则已停用，启用后再执行。"
                };
            }

            return ExecuteManualRun(new List<RuleBase> { rule }, 1);
        }

        public RunNowResult RunRulesNow(IEnumerable<Guid> ids)
        {
            var settings = _settings.Load();
            if (!settings.MonitoringEnabled)
                return MonitoringDisabled();

            var wanted = (ids ?? Enumerable.Empty<Guid>()).Distinct().ToList();
            if (wanted.Count == 0)
                return new RunNowResult { Message = "没有要执行的规则。" };

            var snapshot = _catalog.Current;
            var eligible = wanted
                .Select(id => snapshot.Rules.FirstOrDefault(r => r.Id == id))
                .Where(r => r != null && IsRunnable(r, settings))
                .ToList();

            if (eligible.Count == 0)
            {
                return new RunNowResult
                {
                    Skipped = wanted.Count,
                    Message = "没有可执行的规则（不存在/停用/冲突/不适用）。"
                };
            }

            return ExecuteManualRun(eligible, wanted.Count);
        }

        /// <summary>Executes the rules synchronously and returns real success/failure counts.</summary>
        public RunNowResult ExecuteManualRun(IReadOnlyList<RuleBase> rules, int total)
        {
            if (Interlocked.CompareExchange(ref _manualRunInProgress, 1, 0) != 0)
            {
                return new RunNowResult
                {
                    Message = "上一次手动执行还没结束，请稍候再试。"
                };
            }

            var succeeded = 0;
            var partial = 0;
            var failed = 0;
            var list = rules ?? new List<RuleBase>();

            try
            {
                foreach (var rule in list)
                {
                    IRuleModuleHandler handler;
                    if (rule == null || !_handlers.TryGetValue(rule.Module, out handler))
                    {
                        failed++;
                        continue;
                    }

                    var outcome = RunRule(rule, handler, ChangeOrigin.Manual, honorPause: false);
                    if (outcome.Succeeded)
                        succeeded++;
                    else if (outcome.IsPartial)
                        partial++;
                    else
                        failed++;
                }

                Raise("manual run finished: " + list.Count + " rule(s)");
            }
            catch (Exception ex)
            {
                Raise("manual run: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _manualRunInProgress, 0);
            }

            var skipped = Math.Max(0, total - list.Count);
            var message = "已执行 " + (succeeded + partial + failed) + " 条规则：完成 " + succeeded + " 条";
            if (partial > 0)
                message += "，部分完成 " + partial + " 条";
            if (failed > 0)
                message += "，出错 " + failed + " 条";
            if (skipped > 0)
                message += "，跳过 " + skipped + " 条（停用/冲突/不适用）";
            message += "。";

            return new RunNowResult
            {
                Started = true,
                Queued = list.Count,
                Skipped = skipped,
                Succeeded = succeeded,
                Partial = partial,
                Failed = failed,
                Message = message
            };
        }

        private static RunNowResult MonitoringDisabled()
        {
            return new RunNowResult
            {
                Message = "保护已关闭，请先在设置中开启保护，再执行。"
            };
        }

        private object GateFor(Guid ruleId)
        {
            lock (_gatesSync)
            {
                object gate;
                if (!_gates.TryGetValue(ruleId, out gate))
                {
                    gate = new object();
                    _gates[ruleId] = gate;
                }

                return gate;
            }
        }

        private void Raise(string message)
        {
            var handler = _trace;
            if (handler != null)
                handler(message);
        }
    }
}
