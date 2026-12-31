using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.App;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopShellSessionTests
    {
        private static readonly DateTime Now = new DateTime(2031, 2, 3, 10, 0, 0, DateTimeKind.Utc);
        private readonly List<RuleRow> _rows = new List<RuleRow>();
        private readonly List<Guid?> _opened = new List<Guid?>();
        private int _stale;
        private readonly ShellSession _session;

        public DesktopShellSessionTests()
        {
            _session = new ShellSession(Now, _opened.Add, () => _stale++);
        }

        private RefreshSnapshot Poll(bool restart = false, DateTime? pause = null,
            ServiceHostMode mode = ServiceHostMode.Service)
        {
            var snapshot = new RefreshSnapshot
            {
                ServiceRunning = true,
                NewSession = restart,
                Rules = _rows,
                Status = new ServiceStatus
                {
                    Running = true, StartedUtc = Now, RulesRevision = 1, RuleCount = _rows.Count,
                    MonitoringEnabled = true, PauseUntilUtc = pause, HostMode = mode
                }
            };
            _session.Publish(snapshot, Now);
            return snapshot;
        }

        [Fact]
        public void RestartDoesNotWaitForOldSettingsAndItsLateCompletionCannotReleaseTheNewRead()
        {
            Poll(true);
            Assert.True(_session.BeginSettingsRead(out var old));
            Assert.False(_session.BeginSettingsRead(out _));
            Poll(true);
            Assert.True(_session.BeginSettingsRead(out var current));
            Assert.False(_session.CanApplySettings(old));
            _session.EndSettingsRead(old);
            Assert.False(_session.BeginSettingsRead(out _));
            Assert.True(_session.CanApplySettings(current));

            var local = new AppSettings { AdvancedMode = true };
            _session.SettingsApplied(local);
            Assert.False(_session.CanApplySettings(current));
            _session.EndSettingsRead(current);
            Assert.False(_session.BeginSettingsRead(out _));
            Assert.Same(local, _session.Settings);
            Poll(true);
            Assert.Null(_session.Settings);
        }

        [Fact]
        public void FailedReadRetriesAndDisconnectInvalidatesResponsesEvenAfterReconnect()
        {
            Poll(true);
            Assert.True(_session.BeginSettingsRead(out var first));
            _session.EndSettingsRead(first);
            Assert.True(_session.BeginSettingsRead(out var retry));
            _session.Publish(new RefreshSnapshot(), Now);
            Assert.False(_session.BeginSettingsRead(out _));
            Poll();
            Assert.False(_session.CanApplySettings(retry));
            Assert.True(_session.BeginSettingsRead(out _));
        }

        [Fact]
        public void ServiceReloadIsOncePerBackendSessionNotOncePerWindowOrReconnect()
        {
            Poll(true, mode: ServiceHostMode.User);
            Assert.False(_session.RequestServiceReload());
            Poll(true);
            Assert.True(_session.RequestServiceReload());
            Poll();
            Assert.False(_session.RequestServiceReload());
            _session.Publish(new RefreshSnapshot(), Now);
            Poll();
            Assert.False(_session.RequestServiceReload());
            Poll(true);
            Assert.True(_session.RequestServiceReload());
        }

        [Fact]
        public void SamePauseLabelCanReferToADifferentDeadlineOrBackend()
        {
            Poll(true, Now.AddMinutes(15));
            var command = _session.GuardVersion;
            Poll(false, Now.AddMinutes(15));
            Assert.Equal(command, _session.GuardVersion);
            var label = _session.Feedback.PauseLabel;
            Poll(false, Now.AddHours(1));
            Assert.Equal(label, _session.Feedback.PauseLabel);
            Assert.NotEqual(command, _session.GuardVersion);
            command = _session.GuardVersion;
            Poll(true, Now.AddHours(1));
            Assert.NotEqual(command, _session.GuardVersion);
        }

        [Fact]
        public void TenThousandRuleCommandsAreReusedButStaleCommandsCannotOpenAReplacement()
        {
            _rows.AddRange(Enumerable.Range(0, 10000).Select(i => new RuleRow(
                new NameSpaceRule { Name = "Rule " + i, Enabled = i != 3, Action = RuleAction.LogOnly })));
            Poll(true);
            var commands = _session.RuleCommands();
            Assert.Equal(10000, commands.Count);
            Assert.Contains("已停用", commands[3].Subtitle);
            Poll(false, Now.AddHours(1));
            Assert.Same(commands, _session.RuleCommands());
            commands[9999].Invoke();
            Assert.Equal(_rows[9999].Rule.Id, Assert.Single(_opened));

            var replacement = new RefreshSnapshot
            {
                ServiceRunning = true, Status = _session.Snapshot.Status,
                Rules = new List<RuleRow>(_rows)
            };
            replacement.Rules[9999] = new RuleRow(new NameSpaceRule { Id = _opened[0].Value, Name = "Replaced" });
            _session.Publish(replacement, Now);
            commands[9999].Invoke();
            Assert.Single(_opened);
            Assert.Equal(1, _stale);
            var current = _session.RuleCommands();
            Assert.Equal("Replaced", current[9999].Title);
            _session.Publish(new RefreshSnapshot(), Now);
            Assert.Empty(_session.RuleCommands());
            current[9999].Invoke();
            Assert.Equal(2, _stale);
        }

        [Fact]
        public void HiddenPagesSeeRestartExactlyOnceAndOfflinePresentationDoesNotConsumeIt()
        {
            var active = new Page();
            var hidden = new Page();
            var first = Poll(true);
            Assert.True(_session.ForPage(active).NewSession);
            Assert.False(_session.ForPage(active).NewSession);
            Assert.True(first.NewSession);
            _session.Publish(new RefreshSnapshot(), Now);
            Assert.False(_session.ForPage(hidden).NewSession);
            Poll();
            Assert.True(_session.ForPage(hidden).NewSession);
            Assert.False(_session.ForPage(active).NewSession);
            Poll(true);
            Assert.True(_session.ForPage(active).NewSession);
            Assert.True(_session.ForPage(hidden).NewSession);
        }

        private sealed class Page : IAppPage
        {
            public void ApplySnapshot(RefreshSnapshot snapshot) { }
        }
    }
}
