using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EverDefault.Core.Model;
using EverDefault.Service.Hosting;
using Xunit;

namespace EverDefault.Tests
{
    // Synthetic rules have no targets. The clock, timer and dispatch are all in memory.
    public sealed class ServiceSchedulingTests
    {
        private static RuleBase Rule(int seconds)
        {
            return new CustomRegistryRule
            {
                Mode = RuleMode.Schedule, IntervalSeconds = seconds,
                Action = RuleAction.LogOnly, OnMismatch = RuleAction.LogOnly
            };
        }

        private sealed class Fixture : IDisposable
        {
            internal long Now;
            internal int Delay = Timeout.Infinite;
            internal readonly List<RuleBase> Calls = new List<RuleBase>();
            internal readonly RuleScheduler Scheduler;
            internal Action<RuleBase> During;
            internal Action<string> Trace;

            internal Fixture()
            {
                Scheduler = new RuleScheduler(rule =>
                {
                    Calls.Add(rule);
                    During?.Invoke(rule);
                }, message => Trace?.Invoke(message), () => Now, delay => Delay = delay);
            }

            internal void TickAt(long now)
            {
                Now = now;
                Scheduler.Tick();
            }

            public void Dispose() => Scheduler.Dispose();
        }

        [Fact]
        public void MinimumPeriodAndDuplicateIdsKeepFirstPositionAndLastDefinition()
        {
            using (var f = new Fixture())
            {
                var old = Rule(30);
                var replacement = Rule(int.MinValue);
                replacement.Id = old.Id;
                var other = Rule(0);
                f.Scheduler.Configure(new[] { old, null, other, replacement });
                Assert.Equal(2, f.Scheduler.ScheduledCount);
                Assert.Equal(5000, f.Delay);
                f.TickAt(4999);
                Assert.Empty(f.Calls);
                Assert.Equal(1, f.Delay);
                f.TickAt(5000);
                Assert.Equal(new[] { replacement, other }, f.Calls);
                Assert.Equal(5000, f.Delay);
            }
        }

        [Fact]
        public void SparsePlanArmsOnlyItsNextDeadlineAndDoesNotReplayMissedIntervals()
        {
            using (var f = new Fixture())
            {
                var one = Rule(45);
                var many = Enumerable.Range(0, 10000).Select(_ => Rule(3600)).ToList();
                many.Add(one);
                f.Scheduler.Configure(many);
                Assert.Equal(45000, f.Delay);
                f.TickAt(360000);
                Assert.Same(one, Assert.Single(f.Calls));
                Assert.Equal(45000, f.Delay);
                f.Scheduler.Tick();
                Assert.Single(f.Calls);
            }
        }

        [Fact]
        public void SimultaneousDeadlinesRemainInInputOrderAcrossDifferentPeriods()
        {
            using (var f = new Fixture())
            {
                var rules = new[] { Rule(5), Rule(10), Rule(5), Rule(20), Rule(10) };
                f.Scheduler.Configure(rules);
                f.TickAt(5000);
                Assert.Equal(new[] { rules[0], rules[2] }, f.Calls);
                f.Calls.Clear();
                f.TickAt(10000);
                Assert.Equal(new[] { rules[0], rules[1], rules[2], rules[4] }, f.Calls);
                f.TickAt(15000);
                f.Calls.Clear();
                f.TickAt(20000);
                Assert.Equal(rules, f.Calls);
            }
        }

        [Fact]
        public void ReloadKeepsTheDeadlineButDispatchesTheLatestObject()
        {
            using (var f = new Fixture())
            {
                var old = Rule(5);
                var updated = Rule(3);
                updated.Id = old.Id;
                f.Scheduler.Configure(new[] { old });
                f.Now = 4900;
                f.Scheduler.Configure(new[] { updated, Rule(30) });
                Assert.Equal(100, f.Delay);
                f.TickAt(5000);
                Assert.Same(updated, Assert.Single(f.Calls));

                updated.IntervalSeconds = 20;
                f.Now = 5100;
                f.Scheduler.Configure(new[] { updated });
                Assert.Equal(20000, f.Delay);
                f.TickAt(10000);
                Assert.Single(f.Calls);
            }
        }

        [Fact]
        public async Task ReconfigureDuringDispatchKeepsUnclaimedWorkAndCancelsRemovedRules()
        {
            using (var f = new Fixture())
            using (var entered = new ManualResetEventSlim())
            using (var release = new ManualResetEventSlim())
            {
                var first = Rule(5);
                var removed = Rule(5);
                var retained = Rule(5);
                var updated = Rule(5);
                updated.Id = retained.Id;
                var added = Rule(5);
                bool timedOut = false;
                f.During = rule =>
                {
                    if (!ReferenceEquals(rule, first)) return;
                    entered.Set();
                    timedOut = !release.Wait(TimeSpan.FromSeconds(10));
                };
                f.Scheduler.Configure(new[] { first, removed, retained });
                var worker = Task.Run(() => f.TickAt(5000));
                try
                {
                    Assert.True(entered.Wait(TimeSpan.FromSeconds(10)));
                    Assert.Equal(3, f.Scheduler.ScheduledCount);
                    f.Scheduler.Tick(); // An overlapping tick must not claim the next rule.
                    f.Scheduler.Configure(new[] { first, updated, added });
                }
                finally { release.Set(); }
                await worker;
                Assert.False(timedOut);
                Assert.Equal(new[] { first, updated }, f.Calls);
                f.Calls.Clear();
                f.During = null;
                f.TickAt(10000);
                Assert.Equal(new[] { first, updated, added }, f.Calls);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void StopCancelsUnclaimedCallbacksAndOnlyStopCanRestart(bool dispose)
        {
            using (var f = new Fixture())
            {
                f.Scheduler.Configure(new[] { Rule(5), Rule(5), Rule(5) });
                f.During = rule =>
                {
                    if (dispose) f.Scheduler.Dispose();
                    else f.Scheduler.Stop();
                };
                f.TickAt(5000);
                Assert.Single(f.Calls);
                Assert.Equal(0, f.Scheduler.ScheduledCount);
                Assert.Equal(Timeout.Infinite, f.Delay);
                f.During = null;
                f.Scheduler.Configure(new[] { Rule(10) });
                f.TickAt(5001); // stale wake-up from the previous timer
                Assert.Single(f.Calls);
                f.TickAt(15000);
                Assert.Equal(dispose ? 1 : 2, f.Calls.Count);
                f.Scheduler.Configure(null);
                Assert.Equal(Timeout.Infinite, f.Delay);
            }
        }

        [Fact]
        public void FailedDispatchAndTraceCannotSkipAnotherRuleOrBreakFutureCycles()
        {
            using (var f = new Fixture())
            {
                var first = Rule(5);
                var second = Rule(5);
                var messages = new List<string>();
                f.During = rule =>
                {
                    if (ReferenceEquals(rule, first)) throw new InvalidOperationException("synthetic error");
                };
                f.Trace = message =>
                {
                    messages.Add(message);
                    throw new InvalidOperationException("trace unavailable");
                };
                f.Scheduler.Configure(new[] { first, second });
                f.TickAt(5000);
                f.TickAt(10000);
                Assert.Equal(new[] { first, second, first, second }, f.Calls);
                Assert.Equal(2, messages.Count);
                Assert.All(messages, text => Assert.Contains("synthetic error", text));
            }
        }

        [Fact]
        public void ThrowingEnumerationDoesNotDestroyTheLastGoodPlan()
        {
            using (var f = new Fixture())
            {
                var original = Rule(5);
                f.Scheduler.Configure(new[] { original });
                Assert.Throws<InvalidOperationException>(() => f.Scheduler.Configure(BrokenInput()));
                f.TickAt(5000);
                Assert.Same(original, Assert.Single(f.Calls));
            }
        }

        private static IEnumerable<RuleBase> BrokenInput()
        {
            yield return Rule(60);
            throw new InvalidOperationException("incomplete rule source");
        }

        [Fact]
        public void StopDuringEnumerationSupersedesTheInFlightConfiguration()
        {
            using (var f = new Fixture())
            {
                f.Scheduler.Configure(new[] { Rule(5) });
                f.Scheduler.Configure(StopWhileReading(f.Scheduler));
                Assert.Equal(Timeout.Infinite, f.Delay);
                Assert.Equal(0, f.Scheduler.ScheduledCount);
                f.TickAt(5000);
                Assert.Empty(f.Calls);
            }
        }

        private static IEnumerable<RuleBase> StopWhileReading(RuleScheduler scheduler)
        {
            yield return Rule(5);
            scheduler.Stop();
            yield return Rule(5);
        }

        [Fact]
        public void VeryLongIntervalsArmInSafeChunksWithoutTriggeringEarly()
        {
            using (var f = new Fixture())
            {
                var rule = Rule(int.MaxValue);
                f.Scheduler.Configure(new[] { rule });
                Assert.Equal(int.MaxValue, f.Delay);
                f.TickAt(int.MaxValue);
                Assert.Empty(f.Calls);
                Assert.Equal(int.MaxValue, f.Delay);
                f.TickAt((long)int.MaxValue * 1000 - 1);
                Assert.Empty(f.Calls);
                Assert.Equal(1, f.Delay);
                f.TickAt((long)int.MaxValue * 1000);
                Assert.Same(rule, Assert.Single(f.Calls));
            }
        }

        [Fact]
        public void ClockNearSignedLimitCannotWrapADeadlineIntoThePast()
        {
            using (var f = new Fixture())
            {
                f.Now = long.MaxValue - 4999;
                f.Scheduler.Configure(new[] { Rule(5) });
                Assert.Equal(5000, f.Delay);
                f.TickAt(long.MaxValue);
                Assert.Empty(f.Calls);
                Assert.Equal(1, f.Delay);
            }
        }

        [Fact]
        public void MixedDeadlinesAgreeWithAStableReferenceScan()
        {
            using (var f = new Fixture())
            {
                var random = new Random(127);
                var rules = Enumerable.Range(0, 500).Select(i => Rule(random.Next(1, 65))).ToArray();
                var periods = rules.Select(rule => Math.Max(5, rule.IntervalSeconds) * 1000L).ToArray();
                var due = periods.ToArray();
                f.Scheduler.Configure(rules);
                for (int tick = 0; tick < 80; tick++)
                {
                    var now = f.Now + random.Next(1, 9500);
                    var expected = Enumerable.Range(0, rules.Length)
                        .Where(index => due[index] <= now).OrderBy(index => due[index]).ToArray();
                    f.Calls.Clear();
                    f.TickAt(now);
                    Assert.Equal(expected.Select(index => rules[index]), f.Calls);
                    foreach (int index in expected) due[index] = now + periods[index];
                    Assert.Equal((int)(due.Min() - now), f.Delay);
                }
            }
        }
    }
}
