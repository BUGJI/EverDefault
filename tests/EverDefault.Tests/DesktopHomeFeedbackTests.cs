using System;
using System.Collections.Generic;
using EverDefault.App;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Xunit;

namespace EverDefault.Tests
{
    // Synthetic poll results only. No host, WPF window or association lookup.
    public sealed class DesktopHomeFeedbackTests
    {
        private static readonly DateTime Now = new DateTime(2031, 7, 12, 9, 15, 0, DateTimeKind.Utc);

        private static RuleRow Rule(RuleMode mode = RuleMode.Monitor, bool enabled = true, int pauseMinutes = 0)
        {
            return new RuleRow(new CustomRegistryRule
            {
                Mode = mode, Enabled = enabled, Action = RuleAction.LogOnly, OnMismatch = RuleAction.LogOnly,
                PausedUntilUtc = pauseMinutes == 0 ? (DateTime?)null : Now.AddMinutes(pauseMinutes)
            });
        }

        private static RefreshSnapshot Online(params RuleRow[] rows)
        {
            return new RefreshSnapshot
            {
                ServiceRunning = true,
                Status = new ServiceStatus
                {
                    Running = true, StartedUtc = Now.AddHours(-1), MonitoringEnabled = true,
                    ActiveWatchers = 1, RulesRevision = 5, RuleCount = rows.Length
                },
                Rules = new List<RuleRow>(rows),
                Logs = new List<ActivityItem>()
            };
        }

        [Theory]
        [InlineData(false, false, "未连接", true)]
        [InlineData(true, false, "连接中", false)]
        [InlineData(true, true, "同步中", false)]
        public void OfflineStatesRejectRetainedRulesAndMonitoringStatus(
            bool starting, bool syncing, string mode, bool reconnect)
        {
            var snapshot = Online(Rule());
            var online = HomeFeedback.Describe(snapshot, Now);
            snapshot.ServiceRunning = false;
            snapshot.ServiceStarting = starting;
            snapshot.RulesUnavailable = syncing;
            var state = HomeFeedback.Describe(snapshot, Now, online);
            Assert.Equal(mode, state.ModeLabel);
            Assert.Equal(reconnect, state.CanReconnect);
            Assert.False(state.Connected);
            Assert.False(state.Automatic);
            Assert.False(state.CanCheck);
            Assert.False(state.UsingCachedLog);
            Assert.NotEqual("暂无活动", state.EmptyLogText);
            Assert.Null(state.Counts);
        }

        [Fact]
        public void MissingStatusOrRulesNeverPublishSuccess()
        {
            Assert.False(HomeFeedback.Describe(null, Now).Connected);
            var missing = Online(Rule());
            missing.Status = null;
            Assert.False(HomeFeedback.Describe(missing, Now).Connected);
            var snapshot = Online(Rule());
            snapshot.Rules = null;
            Assert.False(HomeFeedback.Describe(snapshot, Now).RulesReady);
            snapshot.Rules = new List<RuleRow> { null };
            Assert.False(HomeFeedback.Describe(snapshot, Now).CanCheck);
            snapshot.Rules.Clear();
            Assert.False(HomeFeedback.Describe(snapshot, Now).RulesReady);
        }

        [Fact]
        public void PastFailuresCannotTurnEmptyOrDisabledListsIntoProtection()
        {
            var snapshot = Online();
            snapshot.Status.FailedCount = 7;
            var empty = HomeFeedback.Describe(snapshot, Now);
            Assert.Equal("还没有保护项", empty.Title);
            Assert.True(empty.ShowManage);
            var disabled = HomeFeedback.Describe(Online(Rule(enabled: false)), Now);
            Assert.Equal("全部保护项已停用", disabled.Title);
            Assert.False(disabled.CanCheck);
            Assert.True(disabled.ShowManage);
        }

        [Fact]
        public void MonitoringOffWithPendingPauseExplainsTheActualNextButtonAction()
        {
            var snapshot = Online(Rule());
            snapshot.Status.MonitoringEnabled = false;
            snapshot.Status.PauseUntilUtc = Now.AddMinutes(5);
            var both = HomeFeedback.Describe(snapshot, Now);
            Assert.True(both.Paused);
            Assert.False(both.Automatic);
            Assert.False(both.CanCheck);
            Assert.Equal("保护已关闭", both.Title);
            Assert.Equal("取消暂停", both.PauseLabel);
            Assert.Contains("仍需手动开启保护", both.PauseHint);
            snapshot.Status.PauseUntilUtc = null;
            var off = HomeFeedback.Describe(snapshot, Now, both);
            Assert.Equal("开启保护", off.PauseLabel);
            Assert.False(off.Paused);
        }

        [Fact]
        public void GlobalPauseOverridesLiveWatchersAndExpiresExactlyAtDeadline()
        {
            var snapshot = Online(Rule());
            snapshot.Status.PauseUntilUtc = Now.AddMinutes(2);
            var paused = HomeFeedback.Describe(snapshot, Now);
            Assert.Equal("立即恢复", paused.PauseLabel);
            Assert.True(paused.CanCheck);
            Assert.Contains("手动检查", paused.RunHint);
            Assert.False(paused.Automatic);
            var resumed = HomeFeedback.Describe(snapshot, Now.AddMinutes(2), paused);
            Assert.True(resumed.Automatic);
            Assert.False(resumed.Paused);
            Assert.Equal("暂停 1 小时", resumed.PauseLabel);
            Assert.Same(paused.Counts, resumed.Counts);
        }

        [Fact]
        public void IndividualPausesUseEarliestDeadlineAndIgnoreDisabledAndManualRows()
        {
            var snapshot = Online(Rule(pauseMinutes: 9), Rule(pauseMinutes: 5),
                Rule(RuleMode.Manual, pauseMinutes: 1), Rule(enabled: false, pauseMinutes: 2));
            var paused = HomeFeedback.Describe(snapshot, Now);
            Assert.Equal(2, paused.IndividuallyPaused);
            Assert.False(paused.Paused);
            Assert.False(paused.Automatic);
            Assert.True(paused.CanCheck);
            Assert.True(paused.ShowManage);
            Assert.Contains(Now.AddMinutes(5).ToLocalTime().ToString("MM-dd HH:mm"), paused.Detail);
            var before = HomeFeedback.Describe(snapshot, Now.AddMinutes(4), paused);
            Assert.Same(paused.Counts, before.Counts);
            var first = HomeFeedback.Describe(snapshot, Now.AddMinutes(5), before);
            Assert.NotSame(before.Counts, first.Counts);
            Assert.True(first.Automatic);
            Assert.Equal(1, first.IndividuallyPaused);
            var rollback = HomeFeedback.Describe(snapshot, Now, first);
            Assert.NotSame(first.Counts, rollback.Counts);
            Assert.False(rollback.Automatic);
        }

        [Fact]
        public void ManualRulesAndUnregisteredMonitorsCannotClaimLiveProtection()
        {
            var manual = HomeFeedback.Describe(Online(Rule(RuleMode.Manual)), Now);
            Assert.False(manual.Automatic);
            Assert.True(manual.CanCheck);
            Assert.Equal("仅可手动检查", manual.Title);
            var snapshot = Online(Rule());
            snapshot.Status.ActiveWatchers = 0;
            var none = HomeFeedback.Describe(snapshot, Now);
            Assert.False(none.Automatic);
            Assert.Equal("WarningBrush", none.ForegroundKey);
            snapshot.Status.ActiveWatchers = 3;
            snapshot.Status.FailedCount = 4;
            var live = HomeFeedback.Describe(snapshot, Now, none);
            Assert.Same(none.Counts, live.Counts);
            Assert.True(live.Automatic);
            Assert.Contains("3 个监视器", live.Detail);
            Assert.Equal("SuccessBrush", live.ForegroundKey);
        }

        [Fact]
        public void ScheduledRulesDoNotRequireWatchersOrPretendToMonitorInRealTime()
        {
            var snapshot = Online(Rule(RuleMode.Schedule));
            snapshot.Status.ActiveWatchers = 0;
            var scheduled = HomeFeedback.Describe(snapshot, Now);
            Assert.True(scheduled.Automatic);
            Assert.Equal("已配置定时检查", scheduled.Title);
            Assert.Equal(1, scheduled.Scheduled);
            var mixed = Online(Rule(RuleMode.Schedule), Rule());
            mixed.Status.ActiveWatchers = 0;
            var state = HomeFeedback.Describe(mixed, Now);
            Assert.True(state.Automatic);
            Assert.Equal("WarningBrush", state.ForegroundKey);
            Assert.Contains("定时规则", state.Detail);
        }

        [Fact]
        public void ConflictIdsAreCountedOnceAndReplacedWithEachPublishedList()
        {
            var rule = Rule();
            var snapshot = Online(rule);
            snapshot.ConflictingRuleIds = new List<Guid> { rule.Rule.Id, rule.Rule.Id };
            var conflict = HomeFeedback.Describe(snapshot, Now);
            Assert.True(conflict.HasConflicts);
            Assert.Equal(1, conflict.Conflicting);
            Assert.False(conflict.Automatic);
            Assert.False(conflict.CanCheck);
            var repeat = HomeFeedback.Describe(snapshot, Now.AddSeconds(1), conflict);
            Assert.Same(conflict.Counts, repeat.Counts);
            snapshot.ConflictingRuleIds = new List<Guid> { Guid.NewGuid() };
            var resolved = HomeFeedback.Describe(snapshot, Now.AddSeconds(2), repeat);
            Assert.NotSame(repeat.Counts, resolved.Counts);
            Assert.True(resolved.Automatic);
            snapshot.Conflicts = new List<string> { "legacy report" };
            var unknown = HomeFeedback.Describe(snapshot, Now.AddSeconds(3), resolved);
            Assert.True(unknown.HasConflicts);
            Assert.Equal("WarningBrush", unknown.ForegroundKey);
        }

        [Fact]
        public void ManualCheckAndPaletteUseTheSameConflictEligibility()
        {
            var enabled = Rule();
            var snapshot = Online(enabled, Rule(enabled: false));
            snapshot.ConflictingRuleIds = new List<Guid> { enabled.Rule.Id };
            Assert.False(HomeFeedback.Describe(snapshot, Now).CanCheck);
            Assert.False(HomePage.CanRunNow(snapshot));
            snapshot.ConflictingRuleIds = new List<Guid>();
            Assert.True(HomeFeedback.Describe(snapshot, Now).CanCheck);
            Assert.True(HomePage.CanRunNow(snapshot));
        }

        [Fact]
        public void ChangedSnapshotRevisionOrSessionInvalidatesCounts()
        {
            var snapshot = Online(Rule());
            var old = HomeFeedback.Describe(snapshot, Now);
            snapshot.Rules = new List<RuleRow> { Rule(RuleMode.Manual) };
            var replaced = HomeFeedback.Describe(snapshot, Now, old);
            Assert.NotSame(old.Counts, replaced.Counts);
            Assert.False(replaced.Automatic);
            snapshot.Status.RulesRevision++;
            var revised = HomeFeedback.Describe(snapshot, Now, replaced);
            Assert.NotSame(replaced.Counts, revised.Counts);
            snapshot.Status.StartedUtc = Now;
            var restarted = HomeFeedback.Describe(snapshot, Now, revised);
            Assert.NotSame(revised.Counts, restarted.Counts);
            snapshot.RulesChanged = true;
            var changed = HomeFeedback.Describe(snapshot, Now, restarted);
            Assert.NotSame(restarted.Counts, changed.Counts);
        }

        [Fact]
        public void UnavailableActivityIsDistinctFromAnEmptyOrCachedList()
        {
            var snapshot = Online(Rule());
            var empty = HomeFeedback.Describe(snapshot, Now);
            Assert.Equal("暂无活动", empty.EmptyLogText);
            snapshot.LogUnavailable = true;
            var missing = HomeFeedback.Describe(snapshot, Now, empty);
            Assert.False(missing.UsingCachedLog);
            Assert.Contains("无法读取", missing.EmptyLogText);
            snapshot.Logs.Add(new ActivityItem { Title = "older" });
            var cached = HomeFeedback.Describe(snapshot, Now, missing);
            Assert.True(cached.UsingCachedLog);
            snapshot.LogUnavailable = false;
            Assert.False(HomeFeedback.Describe(snapshot, Now, cached).UsingCachedLog);
        }
    }
}
