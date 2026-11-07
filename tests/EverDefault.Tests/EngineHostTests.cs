using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EverDefault.Core.Model;
using EverDefault.Core.Os;
using EverDefault.Core.Storage;
using EverDefault.Persistence;
using EverDefault.Registry;
using EverDefault.Registry.Access;
using EverDefault.Service.Hosting;
using EverDefault.Service.Modules;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class RuleCatalogTests
    {
        [Fact]
        public void Rebuild_DetectsConflictsAndIds()
        {
            var first = new DefaultAppRule { Extensions = new List<string> { ".pdf" }, ProgId = "A" };
            var second = new DefaultAppRule { Extensions = new List<string> { ".pdf" }, ProgId = "B" };

            var snapshot = new RuleCatalog().Rebuild(new RuleBase[] { first, second });

            Assert.Equal(2, snapshot.Rules.Count);
            Assert.Single(snapshot.ConflictReports);
            Assert.Contains(first.Id, snapshot.Conflicting);
            Assert.Contains(second.Id, snapshot.Conflicting);
        }

        [Fact]
        public void IsRunnable_RejectsDisabledConflictingAndUnsupported()
        {
            var catalog = new RuleCatalog();
            var os = OsInfoDetector.Detect();
            var settings = new AppSettings();
            var handlerModules = new HashSet<RuleModule> { RuleModule.DefaultApp, RuleModule.CustomRegistry };
            Func<RuleModule, bool> hasHandler = module => handlerModules.Contains(module);

            var enabled = new CustomRegistryRule { Name = "ok", ValueName = "V" };
            Assert.True(catalog.IsRunnable(enabled, settings, os, hasHandler));

            var disabled = new CustomRegistryRule { Name = "off", ValueName = "V", Enabled = false };
            Assert.False(catalog.IsRunnable(disabled, settings, os, hasHandler));

            var unsupported = new CustomRegistryRule
            {
                Name = "old",
                ValueName = "V",
                MinOs = OsFamily.Win7,
                MaxOs = OsFamily.Win8
            };
            Assert.False(catalog.IsRunnable(unsupported, settings, os, hasHandler));

            var noHandler = new NameSpaceRule { Name = "ns" };
            Assert.False(catalog.IsRunnable(noHandler, settings, os, hasHandler));
        }
    }

    public sealed class EngineHostSmokeTests
    {
        [Fact]
        public void ConstructsAndDisposesWithTempStores()
        {
            using (var dir = new TempDirectory())
            using (var host = new EngineHost(
                new JsonRuleStore(dir.File("rules.json")),
                new JsonBaselineStore(dir.File("baselines.json")),
                new JsonChangeLogStore(dir.File("changelog.json")),
                new JsonSettingsStore(dir.File("settings.json")),
                new RegistryAccess(),
                OsInfoDetector.Detect()))
            {
                var status = host.GetStatus();

                Assert.True(status.Running);
                Assert.Equal(0, status.RuleCount);
                Assert.Equal(0, status.ActiveWatchers);
                Assert.Empty(host.GetRules().Rules);
            }
        }
    }

    public sealed class RuleExecutionServiceTests
    {
        private sealed class FakeSettingsStore : ISettingsStore
        {
            public AppSettings Value = new AppSettings();

            public AppSettings Load()
            {
                return Value;
            }

            public void Save(AppSettings settings)
            {
                Value = settings;
            }
        }

        private sealed class FakeHandler : IRuleModuleHandler
        {
            private int _current;
            private int _maxConcurrent;

            public FakeHandler(RuleModule module)
            {
                Module = module;
            }

            public RuleModule Module { get; private set; }

            public RuleRunOutcome Outcome = RuleRunOutcome.Ok();

            public Func<RuleBase, RuleRunOutcome> OutcomeSelector;

            public int Calls;

            public int MaxConcurrent
            {
                get { return Volatile.Read(ref _maxConcurrent); }
            }

            public IEnumerable<EverDefault.Core.Engine.WatchRegistration> GetWatchTargets(RuleBase rule)
            {
                yield break;
            }

            public void CaptureBaseline(RuleBase rule)
            {
            }

            public RuleRunOutcome Handle(RuleBase rule, ChangeOrigin origin)
            {
                Interlocked.Increment(ref Calls);
                var current = Interlocked.Increment(ref _current);
                UpdateMax(current);
                Thread.Sleep(50);
                Interlocked.Decrement(ref _current);
                return OutcomeSelector != null ? OutcomeSelector(rule) : Outcome;
            }

            private void UpdateMax(int current)
            {
                while (true)
                {
                    var max = Volatile.Read(ref _maxConcurrent);
                    if (current <= max)
                        return;
                    if (Interlocked.CompareExchange(ref _maxConcurrent, current, max) == max)
                        return;
                }
            }
        }

        private static RuleExecutionService Build(
            FakeSettingsStore settings, FakeHandler handler, out RuleCatalog catalog)
        {
            catalog = new RuleCatalog();
            catalog.Rebuild(new RuleBase[] { new CustomRegistryRule { Name = "r", ValueName = "V" } });

            var handlers = new Dictionary<RuleModule, IRuleModuleHandler>
            {
                { handler.Module, handler }
            };

            return new RuleExecutionService(settings, catalog, handlers, OsInfoDetector.Detect(), message => { });
        }

        [Fact]
        public void RunRule_ReturnsHandlerOutcome()
        {
            var settings = new FakeSettingsStore();
            FakeHandler handler;
            RuleCatalog catalog;
            handler = new FakeHandler(RuleModule.CustomRegistry);
            var service = Build(settings, handler, out catalog);

            var rule = new CustomRegistryRule { Name = "r", ValueName = "V" };
            Assert.True(service.RunRule(rule, handler, ChangeOrigin.Manual).Succeeded);

            handler.Outcome = RuleRunOutcome.Failed("boom");
            Assert.False(service.RunRule(rule, handler, ChangeOrigin.Manual).Succeeded);
        }

        [Fact]
        public void RunRule_HandlerExceptionBecomesFailure()
        {
            var settings = new FakeSettingsStore();
            var handler = new ThrowingHandler();
            var catalog = new RuleCatalog();
            var handlers = new Dictionary<RuleModule, IRuleModuleHandler>
            {
                { RuleModule.CustomRegistry, handler }
            };
            var service = new RuleExecutionService(
                settings, catalog, handlers, OsInfoDetector.Detect(), message => { });

            var outcome = service.RunRule(
                new CustomRegistryRule { Name = "r" }, handler, ChangeOrigin.Manual);

            Assert.False(outcome.Succeeded);
            Assert.Contains("boom", outcome.Error);
        }

        [Fact]
        public void ExecuteManualRun_CountsSuccessAndFailure()
        {
            var settings = new FakeSettingsStore();
            var handler = new FakeHandler(RuleModule.CustomRegistry);
            RuleCatalog catalog;
            var service = Build(settings, handler, out catalog);

            var okRule = new CustomRegistryRule { Name = "ok", ValueName = "V" };
            var failRule = new CustomRegistryRule { Name = "fail", ValueName = "W" };

            catalog.Rebuild(new RuleBase[] { okRule, failRule });

            handler.OutcomeSelector = rule => rule.Name == "fail"
                ? RuleRunOutcome.Failed("boom")
                : RuleRunOutcome.Ok();

            var result = service.ExecuteManualRun(new List<RuleBase> { okRule, failRule }, 2);

            Assert.Equal(1, result.Succeeded);
            Assert.Equal(1, result.Failed);
            Assert.Equal(0, result.Skipped);
        }

        [Fact]
        public async Task RunRule_SerializesTheSameRule()
        {
            var settings = new FakeSettingsStore();
            var handler = new FakeHandler(RuleModule.CustomRegistry);
            RuleCatalog catalog;
            var service = Build(settings, handler, out catalog);
            var rule = new CustomRegistryRule { Name = "r", ValueName = "V" };

            var first = Task.Run(() => service.RunRule(rule, handler, ChangeOrigin.Manual));
            var second = Task.Run(() => service.RunRule(rule, handler, ChangeOrigin.Manual));
            await Task.WhenAll(first, second);

            Assert.Equal(1, handler.MaxConcurrent);
            Assert.Equal(2, handler.Calls);
        }

        [Fact]
        public void RunRule_SkipsWhenGloballyPaused()
        {
            var settings = new FakeSettingsStore();
            settings.Value.PauseUntilUtc = DateTime.UtcNow.AddHours(1);
            var handler = new FakeHandler(RuleModule.CustomRegistry);
            RuleCatalog catalog;
            var service = Build(settings, handler, out catalog);

            var outcome = service.RunRule(
                new CustomRegistryRule { Name = "r" }, handler, ChangeOrigin.Watcher);

            Assert.True(outcome.Succeeded);
            Assert.Equal(0, handler.Calls);
        }

        private sealed class ThrowingHandler : IRuleModuleHandler
        {
            public RuleModule Module
            {
                get { return RuleModule.CustomRegistry; }
            }

            public IEnumerable<EverDefault.Core.Engine.WatchRegistration> GetWatchTargets(RuleBase rule)
            {
                yield break;
            }

            public void CaptureBaseline(RuleBase rule)
            {
            }

            public RuleRunOutcome Handle(RuleBase rule, ChangeOrigin origin)
            {
                throw new InvalidOperationException("boom");
            }
        }
    }
}
