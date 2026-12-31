using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App.Services
{
    /// <summary>Shared pause/resume command logic for the window, home page, and protection page.</summary>
    public static class ProtectionCommands
    {
        // Follow the action the user actually saw. Recomputing a toggle from
        // the wall clock can turn a just-expired "resume" into a new hour pause.
        internal static Task<IpcResponse> ApplyDisplayedActionAsync(IAppConnection host, HomeFeedback feedback)
        {
            if (host?.ServiceRunning != true || feedback?.Connected != true)
                return Task.FromResult(IpcResponse.Fail("暂时无法连接后台。"));
            if (feedback.Paused)
                return host.SendAsync(IpcProtocol.CommandResumeAll);
            if (!feedback.MonitoringEnabled)
                return host.SendAsync(IpcProtocol.CommandSetMonitoring, true.ToString());
            return host.SendAsync(IpcProtocol.CommandPauseAll, 60);
        }

        public static async Task<IpcResponse> TogglePauseAsync(IAppConnection host, ServiceStatus status)
        {
            if (host == null)
                return IpcResponse.Fail("no host");

            if (status == null)
                return IpcResponse.Fail("后台保护未运行");

            var paused = status.PauseUntilUtc.HasValue
                         && status.PauseUntilUtc.Value > DateTime.UtcNow;

            if (paused)
                return await host.SendAsync(IpcProtocol.CommandResumeAll);

            if (!status.MonitoringEnabled)
                return await host.SendAsync(IpcProtocol.CommandSetMonitoring, true.ToString());

            return await host.SendAsync(IpcProtocol.CommandPauseAll, 60);
        }

        public static async Task<IpcResponse> PauseForAsync(
            IAppConnection host, int minutes, bool monitoringEnabled)
        {
            if (host == null)
                return IpcResponse.Fail("no host");

            if (minutes > 0 && !monitoringEnabled)
                return IpcResponse.Fail("保护已关闭，请先开启保护。");

            return minutes > 0
                ? await host.SendAsync(IpcProtocol.CommandPauseAll, minutes)
                : await host.SendAsync(IpcProtocol.CommandResumeAll);
        }

        /// <summary>Sets a per-rule pause window and returns the rules that changed.</summary>
        public static List<RuleBase> PauseRules(IEnumerable<RuleBase> rules, DateTime until)
        {
            var changed = new List<RuleBase>();
            foreach (var rule in rules ?? new List<RuleBase>())
            {
                if (rule == null || !rule.Enabled)
                    continue;

                var next = RuleClone.Clone(rule);
                next.PausedUntilUtc = until;
                changed.Add(next);
            }

            return changed;
        }

        /// <summary>Clears per-rule pause windows and returns the rules that changed.</summary>
        public static List<RuleBase> ResumeRules(IEnumerable<RuleBase> rules)
        {
            var changed = new List<RuleBase>();
            foreach (var rule in rules ?? new List<RuleBase>())
            {
                if (rule == null || !rule.PausedUntilUtc.HasValue)
                    continue;

                var next = RuleClone.Clone(rule);
                next.PausedUntilUtc = null;
                changed.Add(next);
            }

            return changed;
        }
    }
}
