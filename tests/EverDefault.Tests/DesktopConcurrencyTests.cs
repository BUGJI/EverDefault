using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using EverDefault.Persistence;
using EverDefault.Service.Hosting;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopConcurrencyTests
    {
        [Fact]
        public async Task OnlyOneClientCanCommitTheSameExpectedSettings()
        {
            using (var temp = new TempDirectory())
            using (var start = new ManualResetEventSlim())
            {
                var path = temp.File("settings.json");
                var storage = new JsonSettingsStore(path);
                var writer = new SettingsWriter(storage);
                var before = storage.Load();
                var tasks = Enumerable.Range(1, 12).Select(i => Task.Run(() =>
                {
                    var next = PipeJson.Deserialize<AppSettings>(PipeJson.Serialize(before));
                    next.LogRetentionDays = 100 + i;
                    start.Wait();
                    try
                    {
                        writer.Save(next, before);
                        return i;
                    }
                    catch (InvalidOperationException ex)
                    {
                        Assert.Equal(SettingsWrite.ConflictMessage, ex.Message);
                        return 0;
                    }
                })).ToArray();

                start.Set();
                var results = await Task.WhenAll(tasks);
                var winner = Assert.Single(results, n => n != 0);
                Assert.Equal(100 + winner, new JsonSettingsStore(path).Load().LogRetentionDays);
            }
        }

        [Fact]
        public void RuntimeCommandsCannotBeUndoneByStaleForm()
        {
            using (var temp = new TempDirectory())
            {
                var store = new JsonSettingsStore(temp.File("settings.json"));
                var writer = new SettingsWriter(store);
                var before = store.Load();
                var after = store.Load();
                var until = DateTime.UtcNow.AddHours(1);
                after.LogRetentionDays = 99;
                writer.SetPause(until);
                writer.SetMonitoring(false);
                Assert.Throws<InvalidOperationException>(() => writer.Save(after, before));
                Assert.False(store.Load().MonitoringEnabled);
                Assert.Equal(until, store.Load().PauseUntilUtc);
                Assert.Equal(before.LogRetentionDays, store.Load().LogRetentionDays);

                var retry = store.Load();
                retry.LogRetentionDays = 99;
                retry.PauseUntilUtc = null;
                retry.ServiceAuthorizedSids.Add("not-a-new-authorization");
                writer.Save(retry, store.Load());
                Assert.Equal(99, store.Load().LogRetentionDays);
                Assert.Empty(store.Load().ServiceAuthorizedSids);
                Assert.Equal(until, store.Load().PauseUntilUtc);
                writer.SetPause(null);
                Assert.Null(store.Load().PauseUntilUtc);
            }
        }

        [Fact]
        public void LegacySettingsSubmissionStillPreservesActivePause()
        {
            using (var temp = new TempDirectory())
            {
                var store = new JsonSettingsStore(temp.File("settings.json"));
                var writer = new SettingsWriter(store);
                var until = DateTime.UtcNow.AddMinutes(10);
                writer.SetPause(until);
                writer.Save(new AppSettings { LogRetentionDays = 12 }, null);
                Assert.Equal(12, store.Load().LogRetentionDays);
                Assert.Equal(until, store.Load().PauseUntilUtc);
            }
        }

        [Fact]
        public async Task InFlightRebuildKeepsPreviousRevisionUntilPublication()
        {
            var catalog = new RuleCatalog();
            var original = catalog.Rebuild(new[] { new NameSpaceRule() });
            catalog.Read(out var originalRevision);
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var rebuild = Task.Run(() => catalog.Rebuild(Delayed(entered, release)));
                try
                {
                    Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
                    var snapshot = catalog.Read(out var during);
                    Assert.Same(original, snapshot);
                    Assert.Equal(originalRevision, during);
                    Assert.Equal(1, snapshot.RuleCount);
                }
                finally { release.Set(); }

                await rebuild;
                var latest = catalog.Read(out var published);
                Assert.NotEqual(originalRevision, published);
                Assert.Equal(2, latest.RuleCount);
                Assert.Equal(1, original.RuleCount);
            }
        }

        private static IEnumerable<RuleBase> Delayed(ManualResetEventSlim entered, ManualResetEventSlim release)
        {
            entered.Set();
            if (!release.Wait(TimeSpan.FromSeconds(15))) throw new TimeoutException();
            yield return new NameSpaceRule();
            yield return new NameSpaceRule();
        }

        [Fact]
        public void FailedRebuildDoesNotPublishAnEmptySnapshot()
        {
            var catalog = new RuleCatalog();
            var original = catalog.Rebuild(new[] { new NameSpaceRule() });
            catalog.Read(out var before);
            Assert.Throws<InvalidOperationException>(() => catalog.Rebuild(Interrupted()));
            Assert.Same(original, catalog.Read(out var after));
            Assert.Equal(before, after);
        }

        private static IEnumerable<RuleBase> Interrupted()
        {
            yield return new NameSpaceRule();
            throw new InvalidOperationException();
        }
    }
}
