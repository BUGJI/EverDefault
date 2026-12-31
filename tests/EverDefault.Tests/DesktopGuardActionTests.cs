using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EverDefault.App;
using EverDefault.App.Services;
using EverDefault.App.Tray;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopGuardActionTests
    {
        private sealed class Connection : IAppConnection
        {
            public bool ServiceRunning { get; set; } = true;
            public readonly List<string> Commands = new List<string>();
            public object Payload;
            public Task<IpcResponse> SendAsync(string command, object payload)
            {
                Commands.Add(command);
                Payload = payload;
                return Task.FromResult(IpcResponse.Ok());
            }
            public void Refresh() { }
        }

        [Theory]
        [InlineData(false, false, TrayProtectionState.Disabled, "开启保护", IpcProtocol.CommandSetMonitoring)]
        [InlineData(false, true, TrayProtectionState.DisabledAndPaused, "取消暂停（保护仍关闭）", IpcProtocol.CommandResumeAll)]
        [InlineData(true, true, TrayProtectionState.Paused, "结束全局暂停", IpcProtocol.CommandResumeAll)]
        [InlineData(true, false, TrayProtectionState.Active, "暂停保护 1 小时", IpcProtocol.CommandPauseAll)]
        public async Task ShortcutActsOnTheLabelEvenAfterTheDisplayedPauseExpires(
            bool enabled, bool paused, TrayProtectionState state, string label, string command)
        {
            var connection = new Connection();
            var shownAt = new DateTime(2023, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            var snapshot = new RefreshSnapshot
            {
                ServiceRunning = true,
                Status = new ServiceStatus
                {
                    MonitoringEnabled = enabled, ActiveWatchers = 1,
                    PauseUntilUtc = paused ? shownAt.AddSeconds(1) : (DateTime?)null
                },
                Rules = new List<RuleRow> { new RuleRow(new CustomRegistryRule()) }
            };
            var displayed = HomeFeedback.Describe(snapshot, shownAt);
            Assert.Equal(state, TrayFeedback.State(displayed));
            Assert.Equal(label, TrayFeedback.Label(state));
            var response = await ProtectionCommands.ApplyDisplayedActionAsync(connection, displayed);
            Assert.True(response.Success);
            Assert.Equal(command, Assert.Single(connection.Commands));
            if (paused) Assert.Null(connection.Payload);
            else if (enabled) Assert.Equal(60, connection.Payload);
            else Assert.Equal(true.ToString(), connection.Payload);
        }

        [Fact]
        public async Task NoWatchersOrManualOnlyDoNotReportAnActiveTray()
        {
            var snapshot = new RefreshSnapshot
            {
                ServiceRunning = true, Status = new ServiceStatus { MonitoringEnabled = true },
                Rules = new List<RuleRow> { new RuleRow(new CustomRegistryRule()) }
            };
            var shown = HomeFeedback.Describe(snapshot, DateTime.UtcNow);
            Assert.Equal(TrayProtectionState.Idle, TrayFeedback.State(shown));
            snapshot.Rules[0].Rule.Mode = RuleMode.Manual;
            var manual = HomeFeedback.Describe(snapshot, DateTime.UtcNow);
            Assert.Equal(TrayProtectionState.Idle, TrayFeedback.State(manual));

            var connection = new Connection { ServiceRunning = false };
            Assert.False((await ProtectionCommands.ApplyDisplayedActionAsync(connection, manual)).Success);
            connection.ServiceRunning = true;
            var offline = HomeFeedback.Describe(new RefreshSnapshot(), DateTime.UtcNow);
            Assert.Equal(TrayProtectionState.Unavailable, TrayFeedback.State(offline));
            Assert.False((await ProtectionCommands.ApplyDisplayedActionAsync(connection, offline)).Success);
            Assert.Empty(connection.Commands);
        }
    }
}
