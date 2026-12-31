using System;
using System.Collections.Generic;
using System.IO;
using EverDefault.App;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopSettingsTests
    {
        [Fact]
        public void ThemeEditPreservesWizardTrayAndServiceChanges()
        {
            var baseline = new AppSettings { MonitoringEnabled = false };
            var edited = new AppSettings
            {
                MonitoringEnabled = false,
                Theme = ThemeMode.Dark,
                ServiceAuthorizedSids = new List<string> { "old" }
            };
            var latest = new AppSettings
            {
                MonitoringEnabled = true,
                RunAtStartup = false,
                OnboardingCompleted = true,
                LogRetentionDays = 90,
                CheckForUpdates = false,
                ServiceAuthorizedSids = new List<string> { "current" },
                PauseUntilUtc = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc)
            };
            var merged = SettingsPage.MergeEdits(baseline, edited, latest);
            Assert.Equal(ThemeMode.Dark, merged.Theme);
            Assert.True(merged.MonitoringEnabled);
            Assert.False(merged.RunAtStartup);
            Assert.True(merged.OnboardingCompleted);
            Assert.Equal(90, merged.LogRetentionDays);
            Assert.False(merged.CheckForUpdates);
            Assert.Equal(latest.PauseUntilUtc, merged.PauseUntilUtc);
            Assert.Equal("current", Assert.Single(merged.ServiceAuthorizedSids));
            Assert.NotSame(latest.ServiceAuthorizedSids, merged.ServiceAuthorizedSids);
            Assert.Equal(ThemeMode.System, latest.Theme);
        }

        [Fact]
        public void FollowUpEditUsesSubmittedFormInsteadOfUnseenServerChanges()
        {
            var submitted = new AppSettings { LogRetentionDays = 45 };
            var latest = new AppSettings { RunAtStartup = false };
            var first = SettingsPage.MergeEdits(new AppSettings(), submitted, latest);
            var next = new AppSettings { LogRetentionDays = 46, NotifyOnFailure = false };
            var merged = SettingsPage.MergeEdits(submitted, next, first);
            Assert.False(merged.RunAtStartup);
            Assert.False(merged.NotifyOnFailure);
            Assert.Equal(46, merged.LogRetentionDays);
        }

        [Fact]
        public void ExplicitControlEditsWinButFormCannotChangeAuthorizationOrPause()
        {
            var edited = new AppSettings
            {
                MonitoringEnabled = false,
                RunAtStartup = false,
                HideToTrayOnStartup = true,
                ShowNotifications = false,
                NotifyOnFailure = false,
                AdvancedMode = true,
                CheckForUpdates = false,
                UpdateCheckInterval = UpdateInterval.Daily,
                Theme = ThemeMode.Light,
                OsOverride = OsFamily.Win10,
                LogRetentionDays = 7,
                TargetUserScope = UserScopeMode.CurrentUser,
                OnboardingCompleted = true,
                ServiceAuthorizedSids = new List<string> { "ignored" },
                PauseUntilUtc = DateTime.MaxValue
            };
            var merged = SettingsPage.MergeEdits(new AppSettings(), edited, new AppSettings());
            Assert.False(merged.MonitoringEnabled);
            Assert.False(merged.RunAtStartup);
            Assert.True(merged.HideToTrayOnStartup);
            Assert.False(merged.ShowNotifications);
            Assert.False(merged.NotifyOnFailure);
            Assert.True(merged.AdvancedMode);
            Assert.False(merged.CheckForUpdates);
            Assert.Equal(UpdateInterval.Daily, merged.UpdateCheckInterval);
            Assert.Equal(ThemeMode.Light, merged.Theme);
            Assert.Equal(OsFamily.Win10, merged.OsOverride);
            Assert.Equal(7, merged.LogRetentionDays);
            Assert.Equal(UserScopeMode.CurrentUser, merged.TargetUserScope);
            Assert.False(merged.OnboardingCompleted);
            Assert.Empty(merged.ServiceAuthorizedSids);
            Assert.Null(merged.PauseUntilUtc);
        }

        [Fact]
        public void MissingLatestSettingsCannotFallBackToDefaults()
        {
            Assert.Throws<InvalidDataException>(() =>
                SettingsPage.MergeEdits(new AppSettings(), new AppSettings(), null));
        }

        [Fact]
        public void ManualRunRequiresConnectedMonitoringAndCompleteEnabledRules()
        {
            Assert.False(HomePage.CanRunNow(null));
            var snapshot = Ready();
            Assert.True(HomePage.CanRunNow(snapshot));
            snapshot.ServiceRunning = false;
            Assert.False(HomePage.CanRunNow(snapshot));
            snapshot.ServiceRunning = true;
            snapshot.Status.MonitoringEnabled = false;
            Assert.False(HomePage.CanRunNow(snapshot));
            snapshot.Status.MonitoringEnabled = true;
            snapshot.RulesUnavailable = true;
            Assert.False(HomePage.CanRunNow(snapshot));
            snapshot.RulesUnavailable = false;
            snapshot.Rules.Add(null);
            Assert.False(HomePage.CanRunNow(snapshot));
            snapshot.Rules.RemoveAt(1);
            snapshot.Rules[0].Rule.Enabled = false;
            Assert.False(HomePage.CanRunNow(snapshot));
            snapshot.Rules.Clear();
            Assert.False(HomePage.CanRunNow(snapshot));
            snapshot.Rules = null;
            Assert.False(HomePage.CanRunNow(snapshot));
        }

        [Fact]
        public void ManualRunRechecksRulesAndSessionAfterConfirmation()
        {
            var confirmed = Ready();
            var now = Ready();
            Assert.False(HomePage.CanRunNow(now, confirmed));
            now.Rules = confirmed.Rules;
            Assert.True(HomePage.CanRunNow(now, confirmed));
            now.Status.RulesRevision++;
            Assert.False(HomePage.CanRunNow(now, confirmed));
            now.Status.RulesRevision--;
            now.Status.StartedUtc = now.Status.StartedUtc.AddSeconds(1);
            Assert.False(HomePage.CanRunNow(now, confirmed));
        }

        [Fact]
        public void RunAllRequiresAnIdentifiableServiceAndRuleVersion()
        {
            var snapshot = Ready();
            snapshot.Status.StartedUtc = default(DateTime);
            Assert.False(HomePage.CanRunNow(snapshot));
            snapshot = Ready();
            snapshot.Status.RulesRevision = 0;
            Assert.False(HomePage.CanRunNow(snapshot));
        }

        private static RefreshSnapshot Ready() => new RefreshSnapshot
        {
            ServiceRunning = true,
            Status = new ServiceStatus { MonitoringEnabled = true, RulesRevision = 1,
                StartedUtc = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc) },
            Rules = new List<RuleRow> { new RuleRow(new CustomRegistryRule { Enabled = true }) }
        };
    }
}
