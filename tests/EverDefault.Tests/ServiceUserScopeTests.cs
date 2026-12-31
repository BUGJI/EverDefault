using System;
using System.Collections.Generic;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Core.Os;
using EverDefault.Core.Storage;
using EverDefault.Ipc;
using EverDefault.Registry.Users;
using EverDefault.Service.Hosting;
using EverDefault.Service.Modules;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class ServiceUserScopeTests
    {
        private const string SystemSid = "S-1-5-18";
        private const string Alice = "S-1-5-21-1-2-3-1001";
        private const string Bob = "S-1-5-21-1-2-3-1002";

        [Theory]
        [InlineData(SystemSid)]
        [InlineData("S-1-5-19")]
        [InlineData("S-1-5-20")]
        [InlineData(null)]
        public void NonInteractiveIdentityNeverBecomesFallbackOrSelectsOtherUsers(string identity)
        {
            var current = new UserScope(UserScopeMode.CurrentUser, identity,
                () => throw new InvalidOperationException(), _ => true);
            Assert.Empty(current.Sids);
            Assert.Empty(current.ExpandCurrentUser(@"HKCU\Software\Example"));
            Assert.Empty(new UserScope(UserScopeMode.AllUsers, identity, () => new[] { Alice }, _ => false).Sids);
        }

        [Fact]
        public void LoadedProfilesExcludeBuiltInsAndClassesWhileInteractiveFallbackIsPreserved()
        {
            var probed = new List<string>();
            var scope = new UserScope(UserScopeMode.AllUsers, SystemSid,
                () => new[] { Alice, SystemSid, Alice + "_Classes", "S-1-5-21-1-2-3-500", Bob },
                sid => { probed.Add(sid); return sid == Alice; });
            Assert.True(scope.IsSystem);
            Assert.Equal(new[] { Alice, Bob }, probed);
            Assert.Equal(Alice, Assert.Single(scope.Sids));
            Assert.Equal(Alice, Assert.Single(new UserScope(UserScopeMode.CurrentUser,
                Alice, () => new[] { Bob }, _ => true).Sids));
            Assert.Equal(Alice, Assert.Single(new UserScope(UserScopeMode.AllUsers,
                Alice, () => Array.Empty<string>(), _ => true).Sids));
            Assert.Empty(new UserScope((UserScopeMode)42, Alice, () => new[] { Bob }, _ => true).Sids);
        }

        [Fact]
        public void DesktopPreferencesKeepThePublishedPlanAndStillCheckTheExpectedSettings()
        {
            var fake = new Fixture();
            var until = new DateTime(2040, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            fake.Save(new AppSettings { PauseUntilUtc = until, ServiceAuthorizedSids = { Alice } });
            using (var host = fake.Host())
            {
                host.Reload();
                var scope = host.ActiveScope;
                var revision = host.GetRules().RulesRevision;
                var expected = host.GetSettings();
                var next = host.GetSettings();
                next.Theme = ThemeMode.Dark;
                next.ShowNotifications = false;
                next.AdvancedMode = true;
                next.RunAtStartup = false;
                next.PauseUntilUtc = null;
                next.ServiceAuthorizedSids.Clear();
                host.SaveSettings(next, expected);
                Assert.Throws<InvalidOperationException>(() => host.SaveSettings(new AppSettings(), expected));

                var saved = host.GetSettings();
                Assert.Equal(ThemeMode.Dark, saved.Theme);
                Assert.False(saved.ShowNotifications);
                Assert.True(saved.AdvancedMode);
                Assert.False(saved.RunAtStartup);
                Assert.Equal(until, saved.PauseUntilUtc);
                Assert.Equal(Alice, Assert.Single(saved.ServiceAuthorizedSids));
                Assert.Same(scope, host.ActiveScope);
                Assert.Equal(revision, host.GetRules().RulesRevision);
                Assert.Equal(1, fake.Reads);
                Assert.Equal(0, fake.MaintenanceCalls);
            }
        }

        [Fact]
        public void EveryBackendPreferenceAndLegacyAccessListChangeStillReloads()
        {
            var fake = new Fixture();
            using (var host = fake.Host())
            {
                host.Reload();
                var preferences = host.GetSettings();
                preferences.Theme = ThemeMode.Light;
                host.SaveSettings(preferences);
                Assert.Equal(1, fake.Reads);
                foreach (var change in new Action<AppSettings>[]
                {
                    s => s.MonitoringEnabled = false,
                    s => s.OsOverride = OsFamily.Win10,
                    s => s.LogRetentionDays = 45,
                    s => s.TargetUserScope = UserScopeMode.CurrentUser
                })
                {
                    var revision = host.GetRules().RulesRevision;
                    var next = host.GetSettings();
                    change(next);
                    host.SaveSettings(next, host.GetSettings());
                    Assert.NotEqual(revision, host.GetRules().RulesRevision);
                }
                var legacy = host.GetSettings();
                legacy.ServiceAuthorizedSids.Add(Alice);
                host.SaveSettings(legacy);
                Assert.Equal(6, fake.Reads);
                Assert.Equal(5, fake.MaintenanceCalls);
                Assert.Empty(host.ActiveScope.Sids);
            }
        }

        [Fact]
        public void DesktopSaveCannotSkipInitialLoadFailedReloadOrRestart()
        {
            var fake = new Fixture();
            using (var host = fake.Host())
            {
                host.SaveSettings(new AppSettings { Theme = ThemeMode.Light });
                Assert.Equal(1, fake.Reads);
                fake.FailRead = true;
                Assert.Throws<InvalidOperationException>(() => host.Reload());
                host.SaveSettings(new AppSettings { Theme = ThemeMode.Dark }, host.GetSettings());
                Assert.Equal(3, fake.Reads);
                host.StopMonitoring();
                host.SaveSettings(new AppSettings { Theme = ThemeMode.System }, host.GetSettings());
                Assert.Equal(4, fake.Reads);
            }
        }

        [Fact]
        public void FailedPreparationRetainsScopeAndCatalogAndNextPollRetries()
        {
            var fake = new Fixture();
            using (var host = fake.Host())
            {
                host.Reload();
                var previous = host.ActiveScope;
                var revision = host.GetRules().RulesRevision;
                fake.Users = new[] { Bob };
                fake.FailRead = true;
                host.CheckUserScope();
                Assert.Same(previous, host.ActiveScope);
                Assert.Equal(revision, host.GetRules().RulesRevision);
                host.CheckUserScope();
                Assert.Equal(Bob, Assert.Single(host.ActiveScope.Sids));
                Assert.NotEqual(revision, host.GetRules().RulesRevision);
                Assert.Equal(3, fake.Reads);
                host.CheckUserScope();
                Assert.Equal(3, fake.Reads);
            }
        }

        [Fact]
        public void ProfileOrderDoesNotTriggerReloadAndLastLogoffClearsTargets()
        {
            var fake = new Fixture { Users = new[] { Alice, Bob } };
            using (var host = fake.Host())
            {
                var messages = new List<string>();
                host.Trace += messages.Add;
                host.Reload();
                fake.Users = new[] { Bob, Alice };
                host.CheckUserScope();
                Assert.Equal(1, fake.Reads);
                fake.Users = Array.Empty<string>();
                host.CheckUserScope();
                Assert.Equal(2, fake.Reads);
                Assert.Empty(host.ActiveScope.Sids);
                Assert.Contains(messages, line => line.Contains("no interactive target"));
            }
        }

        [Fact]
        public void SessionBurstUsesOneRefreshAndFailedSameScopeRefreshRetries()
        {
            var fake = new Fixture();
            using (var host = fake.Host())
            {
                host.Reload();
                for (int i = 0; i < 100; i++) host.OnUserSessionChanged();
                var pending = Assert.Single(fake.Timers);
                fake.FailRead = true;
                pending.Fire();
                Assert.True(pending.Disposed);
                Assert.Equal(2, fake.Reads);
                host.CheckUserScope();
                host.CheckUserScope();
                Assert.Equal(3, fake.Reads);
            }
        }

        [Fact]
        public void StoppedAndDisposedHostRejectsAlreadyQueuedRefreshesEvenAfterRestart()
        {
            var fake = new Fixture();
            var host = fake.Host();
            using (host)
            {
                host.Reload();
                host.OnUserSessionChanged();
                var stale = Assert.Single(fake.Timers);
                host.StopMonitoring();
                Assert.True(stale.Disposed);
                fake.Users = new[] { Bob };
                host.OnUserSessionChanged();
                host.CheckUserScope();
                Assert.Single(fake.Timers);
                Assert.Equal(1, fake.Reads);
                host.Reload();
                host.OnUserSessionChanged();
                stale.Fire();
                Assert.False(fake.Timers[1].Disposed);
                Assert.Equal(2, fake.Reads);
            }
            Assert.True(fake.Timers[1].Disposed);
            fake.Timers[1].Fire();
            host.CheckUserScope();
            host.OnUserSessionChanged();
            Assert.Equal(2, fake.Timers.Count);
            Assert.Equal(2, fake.Reads);
        }

        [Fact]
        public void ReloadDuringManualRunDoesNotSendRemainingOldRulesToNewHandlers()
        {
            var catalog = new RuleCatalog();
            var rules = new RuleBase[] { new CustomRegistryRule(), new CustomRegistryRule() };
            catalog.Rebuild(rules);
            var first = new Handler();
            var next = new Handler();
            var execution = new RuleExecutionService(new Fixture(), catalog, first.Map(), new OsInfo(), null);
            var pending = catalog.Prepare(rules);
            first.DuringCall = () => catalog.Publish(pending, () => execution.PublishHandlers(next.Map()));
            var result = execution.ExecuteManualRun(rules, 2);
            Assert.Equal(1, result.Succeeded);
            Assert.Equal(1, result.Skipped);
            Assert.Equal(1, first.Calls);
            Assert.Equal(0, next.Calls);
            Assert.Equal(2, execution.ExecuteManualRun(rules, 2).Succeeded);
            Assert.Equal(2, next.Calls);
        }

        private sealed class Handler : IRuleModuleHandler
        {
            internal int Calls;
            internal Action DuringCall;
            public RuleModule Module => RuleModule.CustomRegistry;
            internal Dictionary<RuleModule, IRuleModuleHandler> Map() =>
                new Dictionary<RuleModule, IRuleModuleHandler> { { Module, this } };
            public IEnumerable<WatchRegistration> GetWatchTargets(RuleBase rule) => throw new NotSupportedException();
            public void CaptureBaseline(RuleBase rule) => throw new NotSupportedException();
            public RuleRunOutcome Handle(RuleBase rule, ChangeOrigin origin)
            {
                Calls++;
                DuringCall?.Invoke();
                return RuleRunOutcome.Ok();
            }
        }

        private sealed class Deferred : IDisposable
        {
            internal Action Fire;
            internal bool Disposed;
            public void Dispose() { Disposed = true; }
        }

        // No host.Start(), OS discovery, live profiles, registry, files or wall-clock delays.
        private sealed class Fixture : IRuleStore, ISettingsStore, IChangeLogStore
        {
            internal string[] Users = { Alice };
            internal readonly List<Deferred> Timers = new List<Deferred>();
            internal int Reads;
            internal bool FailRead;
            internal int MaintenanceCalls;
            private string _settings = PipeJson.Serialize(new AppSettings());
            internal EngineHost Host() => new EngineHost(this, null, this, this, null, new OsInfo(),
                mode => new UserScope(mode, SystemSid, () => Users, _ => true),
                fire =>
                {
                    var timer = new Deferred { Fire = fire };
                    Timers.Add(timer);
                    return timer;
                });

            public IReadOnlyList<RuleBase> GetAll()
            {
                Reads++;
                if (!FailRead) return Array.Empty<RuleBase>();
                FailRead = false;
                throw new InvalidOperationException("simulated read failure");
            }

            public AppSettings Load() => PipeJson.Deserialize<AppSettings>(_settings);
            public void Save(AppSettings settings) => _settings = PipeJson.Serialize(settings);
            public void UpsertMany(IEnumerable<RuleBase> rules) => throw new NotSupportedException();
            public void DeleteMany(IEnumerable<Guid> ids) => throw new NotSupportedException();
            public void ReplaceAll(IEnumerable<RuleBase> rules) => throw new NotSupportedException();
            public event Action<ChangeLogEntry> Appended { add { } remove { } }
            public long LastId => 0;
            public void Append(ChangeLogEntry entry) => throw new NotSupportedException();
            public IReadOnlyList<ChangeLogEntry> Query(int max, Guid? ruleId) => throw new NotSupportedException();
            public IReadOnlyList<ChangeLogEntry> QueryAfter(long afterId, int max) => throw new NotSupportedException();
            public int Maintenance(DateTime cutoffUtc, int maxKeep) { MaintenanceCalls++; return 0; }
            public void Clear() => throw new NotSupportedException();
            public void Flush() { }
        }
    }
}
