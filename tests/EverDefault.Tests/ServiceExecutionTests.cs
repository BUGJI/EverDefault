using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Core.Os;
using EverDefault.Core.Storage;
using EverDefault.Service.Hosting;
using EverDefault.Service.Modules;
using Xunit;

namespace EverDefault.Tests
{
    // Synthetic rules only. No host startup, native watches, registry or IPC.
    public sealed class ServiceExecutionTests
    {
        private sealed class Fake : IRuleModuleHandler, ISettingsStore
        {
            internal readonly AppSettings Settings = new AppSettings { MonitoringEnabled = true };
            internal readonly RuleCatalog Catalog = new RuleCatalog();
            internal readonly List<string> Calls = new List<string>();
            internal Func<RuleBase, RuleRunOutcome> OnRun;
            internal Func<AppSettings> OnLoad;
            internal readonly RuleExecutionService Service;

            internal Fake(params RuleBase[] rules)
            {
                Catalog.Rebuild(rules);
                Service = new RuleExecutionService(this, Catalog,
                    new Dictionary<RuleModule, IRuleModuleHandler> { { Module, this } },
                    new OsInfo(10, 0, 22621, "Example"), null);
            }

            public RuleModule Module => RuleModule.NameSpace;
            public AppSettings Load() => OnLoad == null ? Settings : OnLoad();
            public void Save(AppSettings settings) => throw new NotSupportedException();
            public IEnumerable<WatchRegistration> GetWatchTargets(RuleBase rule) => throw new NotSupportedException();
            public void CaptureBaseline(RuleBase rule) => throw new NotSupportedException();
            public RuleRunOutcome Handle(RuleBase rule, ChangeOrigin origin)
            {
                lock (Calls) Calls.Add(rule.Name);
                return OnRun == null ? RuleRunOutcome.Ok() : OnRun(rule);
            }
        }

        private static NameSpaceRule Example(string name) => new NameSpaceRule
        {
            Name = name, Action = RuleAction.LogOnly, PathPatterns = new List<string> { "Example" }
        };

        [Fact]
        public void BatchCountsOnlyAttemptedRowsWhenMonitoringTurnsOff()
        {
            var f = new Fake(Example("a"), Example("b"), Example("c"));
            f.OnRun = rule =>
            {
                f.Settings.MonitoringEnabled = false;
                return RuleRunOutcome.Ok();
            };
            var result = f.Service.RunAllNow();
            Assert.Equal(new[] { "a" }, f.Calls);
            Assert.Equal(1, result.Succeeded);
            Assert.Equal(1, result.Queued);
            Assert.Equal(2, result.Skipped);
        }

        [Fact]
        public void OldBatchCannotContinueAfterRulesAreReplaced()
        {
            var f = new Fake(Example("first"), Example("removed"));
            f.OnRun = rule =>
            {
                f.Catalog.Rebuild(new[] { Example("replacement") });
                return RuleRunOutcome.Partial("example");
            };
            var result = f.Service.RunAllNow();
            Assert.Equal(new[] { "first" }, f.Calls);
            Assert.Equal(1, result.Partial);
            Assert.Equal(1, result.Queued);
            Assert.Equal(1, result.Skipped);
        }

        [Fact]
        public void ChangedSettingsBeforeFirstHandlerDoNotProduceASuccess()
        {
            var a = Example("one");
            var f = new Fake(a);
            int reads = 0;
            f.OnLoad = () => new AppSettings { MonitoringEnabled = ++reads == 1 };
            var result = f.Service.RunRuleNow(a.Id);
            Assert.Empty(f.Calls);
            Assert.False(result.Started);
            Assert.Equal(0, result.Queued);
            Assert.Equal(0, result.Succeeded);
            Assert.Equal(1, result.Skipped);
        }

        [Fact]
        public void FailureToReadSettingsDoesNotFalselyCountRemainingRows()
        {
            var f = new Fake(Example("one"), Example("two"), Example("three"));
            int reads = 0;
            f.OnLoad = () => ++reads == 3 ? throw new InvalidOperationException("mock") : f.Settings;
            var result = f.Service.RunAllNow();
            Assert.Equal(result.Queued, result.Failed + result.Partial + result.Succeeded);
            Assert.Equal(3, result.Queued + result.Skipped);
            Assert.Equal(f.Calls.Count, result.Succeeded);
            Assert.True(result.Failed + result.Skipped > 0);
            Assert.Equal(3, f.Service.RunAllNow().Succeeded);
        }

        [Fact]
        public void SelectionPreservesFirstMatchAndRequestOrderWithoutLeakingMutableState()
        {
            var a = Example("a");
            var b = Example("b");
            var duplicate = Example("other");
            duplicate.Id = a.Id;
            var disabled = Example("disabled");
            disabled.Enabled = false;
            var f = new Fake(a, b, disabled, duplicate);
            f.OnRun = rule =>
            {
                rule.Name = "changed";
                ((NameSpaceRule)rule).PathPatterns.Clear();
                return RuleRunOutcome.Ok();
            };
            var result = f.Service.RunRulesNow(new[] { b.Id, b.Id, Guid.NewGuid(), a.Id, disabled.Id });
            Assert.Equal(2, result.Queued);
            Assert.Equal(2, result.Skipped);
            Assert.Equal(1, f.Service.RunRuleNow(a.Id).Succeeded);
            Assert.Equal(new[] { "b", "a", "a" }, f.Calls);
            Assert.Equal("a", f.Catalog.Current.Rules[0].Name);
            Assert.All(f.Catalog.Current.Rules.Cast<NameSpaceRule>(), rule => Assert.Single(rule.PathPatterns));
        }

        [Theory]
        [InlineData("pause")]
        [InlineData("stop")]
        [InlineData("reload")]
        [InlineData("off")]
        public async Task RecheckAfterWaitingForTheSameRule(string change)
        {
            var a = Example("one");
            var f = new Fake(a);
            f.Service.PublishAutomaticPlan(f.Catalog.Current, new[] { a });
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                f.OnRun = rule =>
                {
                    entered.Set();
                    if (!release.Wait(TimeSpan.FromSeconds(10))) throw new TimeoutException();
                    return RuleRunOutcome.Ok();
                };
                var first = Task.Run(() => f.Service.RunRuleNow(a.Id));
                var ready = entered.Wait(TimeSpan.FromSeconds(5));
                var queued = Task.Run(() => f.Service.RunAutomatic(a, f, ChangeOrigin.Watcher));
                var waiting = SpinWait.SpinUntil(() => f.Service.Participants(a.Id) == 2, 5000);
                if (change == "pause") f.Settings.PauseUntilUtc = DateTime.UtcNow.AddMinutes(5);
                if (change == "off") f.Settings.MonitoringEnabled = false;
                if (change == "stop") f.Service.StopAutomatic();
                if (change == "reload") f.Catalog.Rebuild(Array.Empty<RuleBase>());
                release.Set();
                var result = await first;
                await queued;
                Assert.True(ready && waiting);
                Assert.Equal(1, result.Succeeded);
                Assert.Equal(0, f.Service.Participants(a.Id));
                Assert.Single(f.Calls);
            }
        }

        [Fact]
        public void OldPlanAndStaleSaveCannotRunAReplacementWithTheSameId()
        {
            var a = Example("old");
            var f = new Fake(a);
            var original = f.Catalog.Current;
            f.Service.PublishAutomaticPlan(original, new[] { a });
            var b = Example("new");
            b.Id = a.Id;
            var updated = f.Catalog.Rebuild(new[] { b });
            f.Service.PublishAutomaticPlan(updated, new[] { b });
            f.Service.RunAutomatic(a, f, ChangeOrigin.Scheduler);
            var stale = f.Service.RunRulesNow(new[] { a.Id }, original);
            Assert.False(stale.Started);
            Assert.Equal(1, stale.Skipped);
            f.Service.RunAutomatic(b, f, ChangeOrigin.Scheduler);
            Assert.Equal(new[] { "new" }, f.Calls);
        }

        [Fact]
        public void ConflictMessagesAndIndexedReadsKeepTheSnapshotPrivate()
        {
            var a = new CustomRegistryRule { Name = "first", KeyPatterns = { "Example" }, ExpectedData = "a" };
            var b = new CustomRegistryRule { Name = "other", KeyPatterns = { "Example" }, ExpectedData = "b" };
            var source = new RuleCatalog().Rebuild(new[] { a, b });
            var expected = Assert.Single(source.ConflictReports).ToString();
            source.CopyRules().Clear();
            source.CopyRule(a.Id).Name = "changed";
            source.ConflictMessages().Clear();
            Assert.Equal(2, source.RuleCount);
            Assert.Equal(expected, Assert.Single(source.ConflictMessages()));
            Assert.Equal("first", source.CopyRule(a.Id).Name);
            Assert.Null(source.CopyRule(Guid.NewGuid()));
        }

        [Fact]
        public void DisabledMonitoringReportsRequestedUniqueCountWithoutStartingHandlers()
        {
            var a = Example("one");
            var b = Example("two");
            var f = new Fake(a, b);
            f.Settings.MonitoringEnabled = false;
            Assert.Equal(1, f.Service.RunRuleNow(a.Id).Skipped);
            Assert.Equal(2, f.Service.RunAllNow().Skipped);
            Assert.Equal(2, f.Service.RunRulesNow(new[] { a.Id, b.Id, a.Id }).Skipped);
            Assert.Empty(f.Calls);
        }

        [Fact]
        public void FailingTraceDoesNotReplacePartialResultsOrHoldTheGate()
        {
            var a = Example("one");
            var f = new Fake(a) { OnRun = r => RuleRunOutcome.Partial("partial") };
            var service = new RuleExecutionService(f, f.Catalog,
                new Dictionary<RuleModule, IRuleModuleHandler> { { f.Module, f } },
                new OsInfo(), message => throw new InvalidOperationException("trace"));
            Assert.Equal(1, service.RunRuleNow(a.Id).Partial);
            Assert.Equal(0, service.Participants(a.Id));
            Assert.Equal(1, service.RunRuleNow(a.Id).Partial);
        }

        [Fact]
        public void WindowForTwelveTargetsFeedsOneCheckAndObservesPauseBeforeTheNextWindow()
        {
            var a = Example("one");
            var f = new Fake(a);
            f.Service.PublishAutomaticPlan(f.Catalog.Current, new[] { a });
            var timers = new List<Action>();
            long now = 0;
            using (var dispatch = new WatchDispatch(
                (row, handler) => f.Service.RunAutomatic(row, handler, ChangeOrigin.Watcher),
                null, (delay, tick) =>
                {
                    Assert.Equal(WatchDispatch.FixedDelay, delay);
                    var due = now + delay;
                    timers.Add(() => { now = due; tick(); });
                    return new System.IO.MemoryStream();
                }, () => now))
            {
                var signals = Enumerable.Range(0, 12).Select(i => dispatch.For(a, f)).ToList();
                for (int i = 0; i < 80; i++)
                    foreach (var signal in signals) signal();
                Assert.Empty(f.Calls);
                Assert.Single(timers)();
                Assert.Single(f.Calls);
                signals[0]();
                f.Settings.PauseUntilUtc = DateTime.UtcNow.AddMinutes(5);
                timers[1]();
                Assert.Single(f.Calls);
            }
        }

        [Fact]
        public void AutomaticPauseAndExplicitManualRunStayDistinct()
        {
            var a = Example("paused");
            a.PausedUntilUtc = DateTime.UtcNow.AddHours(2);
            var f = new Fake(a);
            f.Settings.PauseUntilUtc = DateTime.UtcNow.AddHours(1);
            f.Service.RunRule(a, f, ChangeOrigin.Watcher);
            f.Settings.PauseUntilUtc = null;
            f.Service.RunRule(a, f, ChangeOrigin.Scheduler);
            Assert.Empty(f.Calls);
            Assert.Equal(1, f.Service.RunRuleNow(a.Id).Succeeded);
            Assert.Single(f.Calls);
        }
    }
}
