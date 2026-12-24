using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Registry.Access;
using EverDefault.Registry.Watching;
using EverDefault.Service.Hosting;
using Win32Registry = Microsoft.Win32.Registry;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class RegistryWatcherTests
    {
        private const int NotifyLastSet = 0x00000004;

        private static string CreateTestKey(out string relativePath)
        {
            relativePath = @"Software\EverDefault.Tests\" + Guid.NewGuid().ToString("N");
            using (Win32Registry.CurrentUser.CreateSubKey(relativePath))
            {
            }

            return relativePath;
        }

        private static void DeleteTestKey(string relativePath)
        {
            try
            {
                Win32Registry.CurrentUser.DeleteSubKeyTree(relativePath, false);
            }
            catch
            {
            }
        }

        [Fact]
        public void Dispose_WaitsForWorkerAndReleasesResources()
        {
            var relative = CreateTestKey(out _);
            try
            {
                var watcher = new RegistryWatcher(Win32Registry.CurrentUser, relative, NotifyLastSet);
                watcher.Start();
                watcher.Dispose();
                watcher.Dispose();

                Assert.True(watcher.IsCleanedUp);
            }
            finally
            {
                DeleteTestKey(relative);
            }
        }

        [Fact]
        public void Dispose_TimeoutDoesNotReleaseResourcesStillUsedByWorker()
        {
            var relative = CreateTestKey(out _);
            try
            {
                var root = Win32Registry.CurrentUser.OpenSubKey(relative, true);
                var entered = new ManualResetEvent(false);
                var release = new ManualResetEvent(false);

                var watcher = new RegistryWatcher(
                    root,
                    relative,
                    NotifyLastSet,
                    (key, subtree, filter, evt, async) =>
                    {
                        entered.Set();
                        release.WaitOne();
                        return 0;
                    },
                    TimeSpan.FromMilliseconds(50));

                try
                {
                    watcher.Start();
                    Assert.True(entered.WaitOne(2000));

                    watcher.Dispose();

                    // The blocked worker still owns the native handles, so cleanup must wait.
                    Assert.False(watcher.IsCleanedUp);
                    Assert.True(watcher.WorkerAlive);

                    release.Set();
                    Assert.True(SpinWait.SpinUntil(() => watcher.IsCleanedUp, 2000));
                }
                finally
                {
                    release.Set();
                    watcher.Dispose();
                }
            }
            finally
            {
                DeleteTestKey(relative);
            }
        }

        [Fact]
        public void NativeNotificationFailure_IsSurfacedAndStopsWorker()
        {
            var relative = CreateTestKey(out _);
            try
            {
                var root = Win32Registry.CurrentUser.OpenSubKey(relative, true);
                RegistryWatchException captured = null;
                var watcher = new RegistryWatcher(
                    root,
                    relative,
                    NotifyLastSet,
                    (key, subtree, filter, evt, async) => 5, // ERROR_ACCESS_DENIED
                    TimeSpan.FromSeconds(1));
                try
                {
                    watcher.Error += (sender, args) => captured = args.Error;
                    watcher.Start();

                    Assert.True(SpinWait.SpinUntil(() => captured != null, 2000));
                    Assert.Equal(RegistryWatchFailureKind.AccessDenied, captured.Kind);
                    Assert.Equal(5, captured.Win32Error);
                    Assert.True(SpinWait.SpinUntil(() => watcher.IsCleanedUp, 2000));
                }
                finally
                {
                    watcher.Dispose();
                }
            }
            finally
            {
                DeleteTestKey(relative);
            }
        }

        [Fact]
        public void Stress_StartCancelRecreateDispose_IsStable()
        {
            var relative = CreateTestKey(out _);
            try
            {
                for (var i = 0; i < 100; i++)
                {
                    var watcher = new RegistryWatcher(Win32Registry.CurrentUser, relative, NotifyLastSet);
                    watcher.Start();
                    watcher.Dispose();
                    Assert.True(SpinWait.SpinUntil(() => watcher.IsCleanedUp, 2000));
                }
            }
            finally
            {
                DeleteTestKey(relative);
            }
        }

        [Fact]
        public async Task ConcurrentDispose_IsSafe()
        {
            var relative = CreateTestKey(out _);
            try
            {
                var watcher = new RegistryWatcher(Win32Registry.CurrentUser, relative, NotifyLastSet);
                watcher.Start();

                var tasks = new Task[4];
                for (var i = 0; i < tasks.Length; i++)
                    tasks[i] = Task.Run(() => watcher.Dispose());
                await Task.WhenAll(tasks);

                Assert.True(SpinWait.SpinUntil(() => watcher.IsCleanedUp, 2000));
            }
            finally
            {
                DeleteTestKey(relative);
            }
        }

        [Fact]
        public void WatchedKeyDeleted_ShutdownRemainsDeterministic()
        {
            var relative = CreateTestKey(out _);
            try
            {
                var watcher = new RegistryWatcher(Win32Registry.CurrentUser, relative, NotifyLastSet);
                watcher.Start();

                Win32Registry.CurrentUser.DeleteSubKeyTree(relative, false);

                watcher.Dispose();
                Assert.True(SpinWait.SpinUntil(() => watcher.IsCleanedUp, 2000));
            }
            finally
            {
                DeleteTestKey(relative);
            }
        }
    }

    public sealed class RegistryWatchManagerTests
    {
        private static WatchPlan Plan(string keyPath)
        {
            return new WatchPlan
            {
                Rule = new CustomRegistryRule { Name = "r", KeyPatterns = new List<string> { keyPath } },
                Target = new WatchRegistration { KeyPath = keyPath, Recursive = true }
            };
        }

        [Fact]
        public void MissingTarget_UsesNearestExistingAncestorAndRecordsFallback()
        {
            var relative = @"Software\EverDefault.Tests\" + Guid.NewGuid().ToString("N");
            Win32Registry.CurrentUser.CreateSubKey(relative).Dispose();
            try
            {
                var target = @"HKEY_CURRENT_USER\" + relative + @"\missing\leaf";
                var traces = new List<string>();
                using (var manager = new RegistryWatchManager((r, h) => { }, traces.Add))
                {
                    manager.Rebuild(new[] { Plan(target) });

                    var diagnostic = Assert.Single(manager.Diagnostics);
                    Assert.Equal(WatchMode.AncestorFallback, diagnostic.Mode);
                    Assert.Equal(target, diagnostic.RequestedPath);
                    Assert.Equal(@"HKEY_CURRENT_USER\" + relative, diagnostic.EffectivePath);
                    Assert.True(diagnostic.Reason.IndexOf("ancestor", StringComparison.OrdinalIgnoreCase) >= 0);
                    Assert.Contains(traces, t => t.IndexOf("ancestor", StringComparison.OrdinalIgnoreCase) >= 0);
                    Assert.Equal(1, manager.ActiveCount);
                }
            }
            finally
            {
                try { Win32Registry.CurrentUser.DeleteSubKeyTree(relative, false); } catch { }
            }
        }

        [Fact]
        public void ExistingTarget_IsRecordedAsExactWatch()
        {
            var relative = @"Software\EverDefault.Tests\" + Guid.NewGuid().ToString("N");
            Win32Registry.CurrentUser.CreateSubKey(relative).Dispose();
            try
            {
                var target = @"HKEY_CURRENT_USER\" + relative;
                using (var manager = new RegistryWatchManager((r, h) => { }, _ => { }))
                {
                    manager.Rebuild(new[] { Plan(target) });

                    var diagnostic = Assert.Single(manager.Diagnostics);
                    Assert.Equal(WatchMode.Exact, diagnostic.Mode);
                    Assert.Equal(target, diagnostic.EffectivePath);
                }
            }
            finally
            {
                try { Win32Registry.CurrentUser.DeleteSubKeyTree(relative, false); } catch { }
            }
        }

        [Fact]
        public void AccessDenied_DoesNotFallBackAndRecordsFailure()
        {
            var calls = 0;
            var traces = new List<string>();
            using (var manager = new RegistryWatchManager(
                (r, h) => { },
                traces.Add,
                (root, subKey) =>
                {
                    calls++;
                    throw new RegistryWatchException(
                        RegistryWatchFailureKind.AccessDenied,
                        subKey,
                        5,
                        "Access denied");
                }))
            {
                manager.Rebuild(new[]
                {
                    Plan(@"HKEY_CURRENT_USER\Software\EverDefault.Tests\secret\child")
                });

                Assert.Equal(1, calls);
                var diagnostic = Assert.Single(manager.Diagnostics);
                Assert.Equal(WatchMode.Failed, diagnostic.Mode);
                Assert.Equal("AccessDenied", diagnostic.FailureKind);
                Assert.Equal(5, diagnostic.Win32Error);
                Assert.Contains("AccessDenied", traces.Single());
                Assert.Equal(0, manager.ActiveCount);
            }
        }

        [Fact]
        public void MissingUntilNoAncestor_RecordsFailure()
        {
            var calls = 0;
            using (var manager = new RegistryWatchManager(
                (r, h) => { },
                _ => { },
                (root, subKey) =>
                {
                    calls++;
                    throw new RegistryWatchException(
                        RegistryWatchFailureKind.KeyNotFound,
                        subKey,
                        2,
                        "not found");
                }))
            {
                manager.Rebuild(new[] { Plan(@"HKEY_CURRENT_USER\Software\Missing") });

                Assert.Equal(2, calls);
                var diagnostic = Assert.Single(manager.Diagnostics);
                Assert.Equal(WatchMode.Failed, diagnostic.Mode);
                Assert.Equal("KeyNotFound", diagnostic.FailureKind);
                Assert.Contains("no existing ancestor", diagnostic.Reason);
            }
        }

        [Fact]
        public void MismatchedFailureKind_DoesNotTriggerFallback()
        {
            var calls = 0;
            using (var manager = new RegistryWatchManager(
                (r, h) => { },
                _ => { },
                (root, subKey) =>
                {
                    calls++;
                    throw new InvalidOperationException("unexpected native failure");
                }))
            {
                manager.Rebuild(new[] { Plan(@"HKEY_CURRENT_USER\Software\A\B\C") });

                Assert.Equal(1, calls);
                var diagnostic = Assert.Single(manager.Diagnostics);
                Assert.Equal(WatchMode.Failed, diagnostic.Mode);
                Assert.Equal("Other", diagnostic.FailureKind);
            }
        }
    }
}
