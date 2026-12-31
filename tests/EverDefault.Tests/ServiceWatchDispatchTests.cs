using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Service.Hosting;
using EverDefault.Service.Modules;
using Xunit;

namespace EverDefault.Tests
{
    // Every deadline is fired by hand. No OS watcher, rule execution or wall-clock waits.
    public sealed class ServiceWatchDispatchTests
    {
        [Fact]
        public void ConcurrentTargetsShareOneFixedWindowAndIgnoreLateTicks()
        {
            var clock = new Clock();
            var calls = 0;
            var rule = Example();
            using (var dispatch = new WatchDispatch((r, h) => calls++, null, clock.Schedule))
            {
                var a = dispatch.For(rule, null);
                var b = dispatch.For(rule, null);
                Assert.Same(a, b);
                Parallel.For(0, 2000, i => { if (i % 2 == 0) a(); else b(); });
                var first = Assert.Single(clock.Tickets);
                Assert.Equal(500, first.Delay);
                Assert.Equal(0, calls);
                first.Fire();
                Assert.Equal(1, first.DisposeCount);
                Assert.Equal(1, calls);

                b();
                first.Fire();
                Assert.Equal(1, calls);
                clock.Tickets[1].Fire();
                Assert.Equal(2, calls);
            }
        }

        [Fact]
        public void DistinctRulesOrHandlersEvenWithEqualValuesNeverShareAWindow()
        {
            var clock = new Clock();
            var a = Example();
            var b = Example();
            b.Id = a.Id;
            var left = new Handler();
            var right = new Handler();
            var rules = new List<RuleBase>();
            var handlers = new List<IRuleModuleHandler>();
            using (var dispatch = new WatchDispatch((r, h) =>
            {
                rules.Add(r);
                handlers.Add(h);
            }, null, clock.Schedule))
            {
                dispatch.For(a, left)();
                dispatch.For(b, left)();
                dispatch.For(a, right)();
                Assert.Equal(3, clock.Tickets.Count);
                foreach (var ticket in clock.Tickets) ticket.Fire();
                Assert.Equal(3, rules.Count);
                Assert.Same(a, rules[0]);
                Assert.Same(b, rules[1]);
                Assert.Same(a, rules[2]);
                Assert.Same(left, handlers[0]);
                Assert.Same(left, handlers[1]);
                Assert.Same(right, handlers[2]);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void TrailingChangeIsDeliveredOnceWithoutOverlappingTheHandler(bool expiresInsideCallback)
        {
            var clock = new Clock();
            Action signal = null;
            int value = 1, depth = 0, maxDepth = 0;
            var seen = new List<int>();
            using (var dispatch = new WatchDispatch((r, h) =>
            {
                maxDepth = Math.Max(maxDepth, ++depth);
                seen.Add(value);
                if (seen.Count == 1)
                {
                    value = 2;
                    signal();
                    if (expiresInsideCallback) clock.Tickets[1].Fire();
                    value = 3;
                    signal();
                }
                --depth;
            }, null, clock.Schedule))
            {
                signal = dispatch.For(Example(), null);
                signal();
                clock.Tickets[0].Fire();
                Assert.Equal(2, clock.Tickets.Count);
                if (!expiresInsideCallback)
                {
                    Assert.Single(seen);
                    clock.Tickets[1].Fire();
                }
                Assert.Equal(new[] { 1, 3 }, seen);
                Assert.Equal(1, maxDepth);
            }
        }

        [Fact]
        public void RebuildInvalidatesBothQueuedCallbacksAndOldSignalDelegates()
        {
            var clock = new Clock();
            var rule = Example();
            var calls = 0;
            var old = new WatchDispatch((r, h) => calls++, null, clock.Schedule);
            var oldSignal = old.For(rule, null);
            oldSignal();
            old.Dispose();
            old.Dispose();
            var expired = Assert.Single(clock.Tickets);
            Assert.Equal(1, expired.DisposeCount);
            using (var current = new WatchDispatch((r, h) => calls++, null, clock.Schedule))
            {
                current.For(rule, null)();
                oldSignal();
                expired.Fire();
                Assert.Equal(0, calls);
                Assert.Equal(2, clock.Tickets.Count);
                clock.Tickets[1].Fire();
                Assert.Equal(1, calls);
            }
        }

        [Fact]
        public void StopDuringCallbackSuppressesReadyFollowup()
        {
            var clock = new Clock();
            var calls = 0;
            WatchDispatch dispatch = null;
            Action signal = null;
            dispatch = new WatchDispatch((r, h) =>
            {
                if (++calls == 1)
                {
                    signal();
                    clock.Tickets[1].Fire();
                    dispatch.Dispose();
                }
            }, null, clock.Schedule);
            signal = dispatch.For(Example(), null);
            signal();
            clock.Tickets[0].Fire();
            Assert.Equal(1, calls);
            Assert.Equal(2, clock.Tickets.Count);
            Assert.All(clock.Tickets, t => Assert.Equal(1, t.DisposeCount));
        }

        [Fact]
        public void SchedulingCallbackAndTraceFailuresCannotPoisonTheGroup()
        {
            var clock = new Clock();
            var attempts = 0;
            var calls = 0;
            var traces = 0;
            using (var dispatch = new WatchDispatch((r, h) =>
            {
                if (++calls == 1) throw new InvalidOperationException("synthetic callback failure");
            }, message =>
            {
                traces++;
                throw new InvalidOperationException("synthetic trace failure");
            }, (delay, fire) =>
            {
                if (++attempts == 1) throw new InvalidOperationException("synthetic schedule failure");
                return clock.Schedule(delay, fire);
            }))
            {
                var signal = dispatch.For(Example(), null);
                signal();
                Assert.Empty(clock.Tickets);
                signal();
                clock.Tickets[0].Fire();
                signal();
                clock.Tickets[1].Fire();
                Assert.Equal(2, calls);
                Assert.Equal(2, traces);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void HandleReturnedAfterItsTickOrDisposalIsReleasedOnce(bool disposeFirst)
        {
            var calls = 0;
            var clock = new Clock();
            WatchDispatch dispatch = null;
            dispatch = new WatchDispatch((r, h) => calls++, null, (delay, fire) =>
            {
                var ticket = clock.Schedule(delay, fire);
                if (disposeFirst) dispatch.Dispose();
                else fire();
                return ticket;
            });
            dispatch.For(Example(), null)();
            dispatch.Dispose();
            var expired = Assert.Single(clock.Tickets);
            expired.Fire();
            Assert.Equal(1, expired.DisposeCount);
            Assert.Equal(disposeFirst ? 0 : 1, calls);
        }

        [Fact]
        public void NullFactoryResultIsAFailureInsteadOfAnInfiniteLoop()
        {
            var attempts = 0;
            using (var manager = new RegistryWatchManager(null, null, (root, path) =>
            {
                if (++attempts > 1) throw new InvalidOperationException("unexpected retry");
                return null;
            }))
            {
                manager.Rebuild(new[]
                {
                    new WatchPlan { Rule = Example(), Target = new WatchRegistration { KeyPath = @"HKEY_CURRENT_USER\Synthetic" } }
                });
                Assert.Equal(1, attempts);
                Assert.Equal(0, manager.ActiveCount);
                Assert.Equal(WatchMode.Failed, Assert.Single(manager.Diagnostics).Mode);
            }
        }

        private static RuleBase Example() => new CustomRegistryRule { Enabled = false };

        private sealed class Clock
        {
            public readonly List<Ticket> Tickets = new List<Ticket>();

            public IDisposable Schedule(int delay, Action fire)
            {
                var ticket = new Ticket { Delay = delay, Fire = fire };
                lock (Tickets) Tickets.Add(ticket);
                return ticket;
            }
        }

        private sealed class Ticket : IDisposable
        {
            public int Delay;
            public Action Fire;
            public int DisposeCount;
            public void Dispose() { Interlocked.Increment(ref DisposeCount); }
        }

        private sealed class Handler : IRuleModuleHandler
        {
            public RuleModule Module => RuleModule.CustomRegistry;
            public IEnumerable<WatchRegistration> GetWatchTargets(RuleBase rule) => throw new NotSupportedException();
            public void CaptureBaseline(RuleBase rule) => throw new NotSupportedException();
            public RuleRunOutcome Handle(RuleBase rule, ChangeOrigin origin) => throw new NotSupportedException();

            // The dispatcher must use identity, not any equality semantics supplied by a handler.
            public override bool Equals(object obj) => obj is Handler;
            public override int GetHashCode() => 1;
        }
    }
}
