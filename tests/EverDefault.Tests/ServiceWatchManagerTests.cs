using System;
using System.Collections.Generic;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Service.Hosting;
using Xunit;

namespace EverDefault.Tests
{
    // All registrations stop at a synthetic factory. No registry handles or native watchers.
    public sealed class ServiceWatchManagerTests
    {
        private const string Prefix = @"HKEY_CURRENT_USER\VirtualWatchTests\";

        private static WatchPlan Plan(string name)
        {
            return new WatchPlan
            {
                Rule = new CustomRegistryRule { Enabled = false, Action = RuleAction.LogOnly },
                Target = new WatchRegistration { KeyPath = Prefix + name }
            };
        }

        [Fact]
        public void ThrowingTraceDoesNotAbortLaterRegistrations()
        {
            var attempted = new List<string>();
            var traces = 0;
            using (var manager = new RegistryWatchManager(null, message =>
            {
                traces++;
                throw new InvalidOperationException("broken observer");
            }, (root, key) =>
            {
                attempted.Add(key);
                throw new InvalidOperationException("synthetic failure");
            }))
            {
                manager.Rebuild(new[] { Plan("first"), Plan("second") });

                Assert.Equal(new[] { @"VirtualWatchTests\first", @"VirtualWatchTests\second" }, attempted);
                Assert.Equal(2, traces);
                Assert.Equal(0, manager.ActiveCount);
                Assert.Collection(manager.Diagnostics,
                    first => Assert.Equal(Prefix + "first", first.RequestedPath),
                    second => Assert.Equal(Prefix + "second", second.RequestedPath));
            }
        }

        [Fact]
        public void StopAndDisposeClearCurrentDiagnosticsWithoutRewritingSnapshots()
        {
            var attempts = 0;
            var manager = new RegistryWatchManager(null, null, (root, key) =>
            {
                attempts++;
                throw new InvalidOperationException("synthetic failure");
            });
            using (manager)
            {
                manager.Rebuild(new[] { Plan("old") });
                var before = manager.Diagnostics;
                manager.StopAll();
                manager.StopAll();
                Assert.Empty(manager.Diagnostics);
                Assert.Equal(Prefix + "old", Assert.Single(before).RequestedPath);

                manager.Rebuild(new[] { Plan("new") });
                Assert.Equal(Prefix + "new", Assert.Single(manager.Diagnostics).RequestedPath);
                manager.Dispose();
                manager.Rebuild(new[] { Plan("ignored") });
                Assert.Empty(manager.Diagnostics);
                Assert.Equal(0, manager.ActiveCount);
                Assert.Equal(2, attempts);
            }
        }

        [Fact]
        public void ModifyingReturnedDiagnosticCannotCorruptLaterReads()
        {
            using (var manager = new RegistryWatchManager(null, null, (root, key) =>
                throw new InvalidOperationException("original")))
            {
                manager.Rebuild(new[] { Plan("item") });
                var copy = Assert.Single(manager.Diagnostics);
                copy.Mode = WatchMode.Exact;
                copy.Reason = "changed";
                copy.RequestedPath = null;
                copy.EffectivePath = null;
                copy.Win32Error = 42;
                copy.FailureKind = "changed";

                var current = Assert.Single(manager.Diagnostics);
                Assert.Equal(WatchMode.Failed, current.Mode);
                Assert.Equal("original", current.Reason);
                Assert.Equal(Prefix + "item", current.RequestedPath);
                Assert.Equal(Prefix + "item", current.EffectivePath);
                Assert.Equal(0, current.Win32Error);
                Assert.Equal("Other", current.FailureKind);
            }
        }

        [Fact]
        public void NestedRebuildFromTraceSupersedesTheOuterPlan()
        {
            var attempts = 0;
            var replaced = false;
            RegistryWatchManager manager = null;
            manager = new RegistryWatchManager(null, message =>
            {
                if (replaced) return;
                replaced = true;
                manager.Rebuild(new[] { Plan("replacement") });
            }, (root, key) =>
            {
                attempts++;
                throw new InvalidOperationException("synthetic failure");
            });
            using (manager)
            {
                manager.Rebuild(new[] { Plan("old"), Plan("stale") });
                Assert.True(replaced);
                Assert.Equal(2, attempts);
                Assert.Equal(Prefix + "replacement", Assert.Single(manager.Diagnostics).RequestedPath);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void FailureAfterReentrantStopCannotRepopulateDiagnostics(bool dispose)
        {
            var attempts = 0;
            var traces = 0;
            RegistryWatchManager manager = null;
            manager = new RegistryWatchManager(null, message => traces++, (root, key) =>
            {
                attempts++;
                if (dispose) manager.Dispose();
                else manager.StopAll();
                throw new InvalidOperationException("late failure");
            });
            using (manager)
            {
                manager.Rebuild(new[] { Plan("late"), Plan("ignored") });
                Assert.Equal(1, attempts);
                Assert.Equal(0, traces);
                Assert.Equal(0, manager.ActiveCount);
                Assert.Empty(manager.Diagnostics);
            }
        }
    }
}
