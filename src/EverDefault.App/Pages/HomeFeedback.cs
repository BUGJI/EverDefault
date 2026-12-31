using System;
using System.Collections.Generic;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App
{
    /// <summary>
    /// Describe a single poll without assuming a one-to-one relationship between
    /// rules and watchers. The service reports a total, not per-rule readiness.
    /// </summary>
    internal sealed class HomeFeedback
    {
        internal string Title { get; private set; }
        internal string Detail { get; private set; }
        internal string Summary { get; private set; }
        internal string ForegroundKey { get; private set; }
        internal string ModeLabel { get; private set; }
        internal bool Connected { get; private set; }
        internal bool MonitoringEnabled { get; private set; }
        internal bool Paused { get; private set; }
        internal bool Automatic { get; private set; }
        internal bool RulesReady => Counts != null;
        internal bool CanReconnect { get; private set; }
        internal bool ShowManage { get; private set; }
        internal bool HasConflicts { get; private set; }
        internal bool UsingCachedLog { get; private set; }
        internal string EmptyLogText { get; private set; }
        internal RuleCounts Counts { get; private set; }
        internal int Enabled => Counts?.Enabled ?? 0;
        internal int IndividuallyPaused => Counts?.IndividuallyPaused ?? 0;
        internal int Scheduled => Counts?.Scheduled ?? 0;
        internal int Monitored => Counts?.Monitored ?? 0;
        internal int Conflicting => Counts?.Conflicting ?? 0;
        internal bool CanCheck => RulesReady && MonitoringEnabled && Enabled > Conflicting;
        private DateTime _observedUtc;

        // Clearing a pending pause and enabling a disabled monitor are distinct actions.
        internal string PauseLabel => Paused
            ? (MonitoringEnabled ? "立即恢复" : "取消暂停")
            : (MonitoringEnabled ? "暂停 1 小时" : "开启保护");

        internal string PauseHint => Paused
            ? (MonitoringEnabled ? "提前结束全局暂停。单独暂停的规则保留原定时间。"
                : "清除暂停时间后，仍需手动开启保护。")
            : (MonitoringEnabled ? "暂停后台自动检查 1 小时。右侧可选择其他时长。"
                : "开启后台自动检查。");

        internal string RunHint
        {
            get
            {
                if (!Connected || !RulesReady) return "等待后台和规则同步完成。";
                if (!MonitoringEnabled) return "请先开启保护。";
                if (Enabled == 0) return "先在“我的保护”中添加并启用规则。";
                if (Conflicting == Enabled) return "请先解决规则冲突。";
                if (Paused || IndividuallyPaused > 0)
                    return "手动检查也会处理暂停中的规则，可能修改设置。暂停时间保持不变。";
                return "按可执行的规则检查一次，可能修改设置。";
            }
        }

        internal static HomeFeedback Describe(RefreshSnapshot snapshot, DateTime utcNow, HomeFeedback previous = null)
        {
            var result = new HomeFeedback { _observedUtc = utcNow };
            result.Read(snapshot, utcNow, previous);
            return result;
        }

        private void Read(RefreshSnapshot snapshot, DateTime now, HomeFeedback previous)
        {
            EmptyLogText = "连接后可查看最近活动";
            if (snapshot?.RulesUnavailable == true)
            {
                ModeLabel = "同步中";
                Show("正在同步规则", "正在等待最新规则，暂时无法确认保护状态。");
                return;
            }
            if (snapshot?.ServiceRunning != true || snapshot.Status == null)
            {
                if (snapshot?.ServiceStarting == true)
                {
                    ModeLabel = "连接中";
                    Show("正在连接后台", "连接成功后将自动更新保护状态。");
                    return;
                }
                ModeLabel = "未连接";
                CanReconnect = true;
                Show("未连接到后台", "暂时无法确认保护状态，请重试连接。", "DangerBrush");
                return;
            }

            var status = snapshot.Status;
            Connected = true;
            MonitoringEnabled = status.MonitoringEnabled;
            Paused = status.PauseUntilUtc > now;
            ModeLabel = status.HostMode == ServiceHostMode.Service ? "服务模式" : "用户模式";
            UsingCachedLog = snapshot.LogUnavailable && snapshot.Logs?.Count > 0;
            EmptyLogText = snapshot.LogUnavailable ? "暂时无法读取活动记录"
                : snapshot.Logs == null ? "正在读取活动记录" : "暂无活动";

            if (snapshot.Rules != null && (status.RuleCount <= 0 || status.RuleCount == snapshot.Rules.Count))
            {
                if (previous?.Counts != null && now >= previous._observedUtc && previous.Counts.Matches(snapshot, now))
                    Counts = previous.Counts;
                else
                {
                    var counts = new RuleCounts(snapshot, now);
                    if (counts.Complete) Counts = counts;
                }
            }
            HasConflicts = RulesReady && (Conflicting > 0 || snapshot.Conflicts?.Count > 0);
            if (!MonitoringEnabled)
            {
                Show("保护已关闭", Paused
                    ? "请先取消全局暂停，再开启保护。"
                    : "开启保护后，后台才能自动检查变更。");
            }
            else if (Paused)
            {
                Show("保护已暂停", "全局暂停至 " + LocalTime(status.PauseUntilUtc.Value) +
                    (RulesReady && Enabled > Conflicting ? "。手动检查仍可修改设置。" : "。"));
            }
            else if (!RulesReady)
                Show("正在读取保护项", "等待最新规则，暂时无法确认保护状态。");
            else if (Enabled == 0)
            {
                ShowManage = true;
                if (snapshot.Rules.Count == 0)
                    Show("还没有保护项", "添加保护项后，后台才能按规则检查变更。");
                else
                    Show("全部保护项已停用", "在“我的保护”中启用需要的项目。");
            }
            else if (Conflicting == Enabled)
                Show("启用的规则均有冲突", "请先解决冲突，冲突规则暂时不会生效。");
            else if (Scheduled + Monitored == 0)
            {
                ShowManage = true;
                if (Counts.FirstResume.HasValue)
                    Show("自动规则均已暂停", "最早的暂停将在 " + LocalTime(Counts.FirstResume.Value) +
                        " 结束。可在“我的保护”中提前恢复。");
                else
                    Show("仅可手动检查", "当前没有可自动检查的规则。可立即检查，或调整规则模式。");
            }
            else
            {
                Automatic = Scheduled > 0 || status.ActiveWatchers > 0;
                var details = Monitored > 0 ? "后台报告 " + status.ActiveWatchers + " 个监视器" : "";
                if (Scheduled > 0)
                    details += (details.Length == 0 ? "" : "，") + "已配置 " + Scheduled + " 条定时规则";
                if (IndividuallyPaused > 0)
                    details += "，另有 " + IndividuallyPaused + " 条自动规则暂停中";

                if (Monitored > 0 && status.ActiveWatchers <= 0)
                {
                    ShowManage = true;
                    Show("实时监控未就绪", details + "。请检查规则配置。");
                }
                else if (HasConflicts)
                    Show("存在规则冲突", details + "。");
                else
                    Show(Monitored > 0 ? "实时监控已开启" : "已配置定时检查",
                        details + "。", "SuccessBrush");
            }
        }

        // Reuse only a completed aggregate over the polling worker's immutable lists.
        // It holds no reference to a previous feedback object, status or log window.
        internal sealed class RuleCounts
        {
            private readonly List<RuleRow> _rows;
            private readonly List<Guid> _conflictIds;
            private readonly int _rowCount;
            private readonly int _conflictCount;
            private readonly DateTime _startedUtc;
            private readonly int _revision;
            internal readonly bool Complete;
            internal readonly int Enabled;
            internal readonly int Conflicting;
            internal readonly int IndividuallyPaused;
            internal readonly int Scheduled;
            internal readonly int Monitored;
            internal readonly DateTime? FirstResume;

            internal bool Matches(RefreshSnapshot snapshot, DateTime now)
            {
                return !snapshot.NewSession && !snapshot.RulesChanged &&
                    ReferenceEquals(_rows, snapshot.Rules) && _rowCount == snapshot.Rules.Count &&
                    ReferenceEquals(_conflictIds, snapshot.ConflictingRuleIds) &&
                    _conflictCount == (snapshot.ConflictingRuleIds?.Count ?? 0) &&
                    _startedUtc == snapshot.Status.StartedUtc && _revision == snapshot.Status.RulesRevision &&
                    (!FirstResume.HasValue || FirstResume.Value > now);
            }

            internal RuleCounts(RefreshSnapshot snapshot, DateTime now)
            {
                _rows = snapshot.Rules;
                _rowCount = _rows.Count;
                _conflictIds = snapshot.ConflictingRuleIds;
                _conflictCount = _conflictIds?.Count ?? 0;
                _startedUtc = snapshot.Status.StartedUtc;
                _revision = snapshot.Status.RulesRevision;
                var conflicts = _conflictCount == 0 ? null : new HashSet<Guid>(_conflictIds);
                foreach (var row in _rows)
                {
                    var rule = row?.Rule;
                    if (rule == null) return;
                    if (!rule.Enabled) continue;
                    Enabled++;
                    if (conflicts != null && conflicts.Contains(rule.Id))
                    {
                        Conflicting++;
                        continue;
                    }
                    if (rule.Mode == RuleMode.Manual) continue;
                    if (rule.PausedUntilUtc > now)
                    {
                        IndividuallyPaused++;
                        if (!FirstResume.HasValue || rule.PausedUntilUtc < FirstResume)
                            FirstResume = rule.PausedUntilUtc;
                    }
                    else if (rule.Mode == RuleMode.Schedule) Scheduled++;
                    else if (rule.Mode == RuleMode.Monitor) Monitored++;
                }
                Complete = true;
            }
        }

        private static string LocalTime(DateTime utc) => utc.ToLocalTime().ToString("MM-dd HH:mm");

        private void Show(string title, string detail, string foreground = "WarningBrush")
        {
            Title = Summary = title;
            Detail = detail;
            ForegroundKey = foreground;
        }
    }
}
