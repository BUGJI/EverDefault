using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Threading;
using EverDefault.Core.Model;
using EverDefault.Service.Modules;

namespace EverDefault.Service.Hosting
{
    /// <summary>
    /// One rebuild's managed notification queue. The callback receives a rule and a
    /// handler, not a target, so all targets of the same pair share a bounded quiet
    /// window. No worker is occupied while the window is open.
    /// </summary>
    internal sealed class WatchDispatch : IDisposable
    {
        internal const int InitialDelay = 70;
        internal const int QuietPeriod = 50;
        internal const int MinimumInterval = 160;
        internal const int MaximumWait = 240;
        internal const int FixedDelay = 500;
        internal const int ObservationMilliseconds = 80;
        private static readonly Stopwatch Clock = Stopwatch.StartNew();
        private readonly object _sync = new object();
        private readonly Dictionary<Key, Group> _groups = new Dictionary<Key, Group>();
        private readonly Action<RuleBase, IRuleModuleHandler> _changed;
        private readonly Action<string> _trace;
        private readonly Func<int, Action, IDisposable> _schedule;
        private readonly Func<long> _milliseconds;
        private volatile bool _disposed;

        internal WatchDispatch(Action<RuleBase, IRuleModuleHandler> changed, Action<string> trace,
            Func<int, Action, IDisposable> schedule = null, Func<long> milliseconds = null)
        {
            _changed = changed;
            _trace = trace;
            _schedule = schedule ?? ScheduleTimer;
            _milliseconds = milliseconds ?? (() => Clock.ElapsedMilliseconds);
        }

        internal Action For(RuleBase rule, IRuleModuleHandler handler, string requestedPath = null)
        {
            var key = new Key(rule, handler);
            lock (_sync)
            {
                if (_disposed) throw new ObjectDisposedException(nameof(WatchDispatch));
                Group group;
                if (!_groups.TryGetValue(key, out group))
                {
                    group = CreateGroup(key);
                    _groups.Add(key, group);
                }
                if (requestedPath != null && rule is DefaultAppRule && rule.Action == RuleAction.LogOnly)
                    return () => Signal(key, group, requestedPath);
                return group.Signal;
            }
        }

        private Group CreateGroup(Key key)
        {
            var group = new Group
            {
                // Log-only association checks never request a writable user hive.
                FixedWindow = key.Rule is DefaultAppRule && key.Rule.Action == RuleAction.LogOnly
                    ? ObservationMilliseconds : FixedDelay
            };
            // Only ordinary single-value checks have a measured short settling time.
            // Multi-step shell changes and destructive actions keep the original window.
            if (key.Rule is CustomRegistryRule custom)
            {
                var action = CustomRegistryHandler.EffectiveAction(custom);
                group.Adaptive = action == RuleAction.Restore || action == RuleAction.LogOnly;
            }
            group.Signal = () => Signal(key, group);
            return group;
        }

        private static IDisposable ScheduleTimer(int milliseconds, Action fire)
        {
            return new Timer(state => ((Action)state)(), fire, milliseconds, Timeout.Infinite);
        }

        private void Signal(Key key, Group group, string requestedPath = null)
        {
            if (_disposed) return;
            var now = _milliseconds();
            Window window;
            int delay;
            lock (_sync)
            {
                if (_disposed) return;
                var existing = group.Pending ?? group.Deferred;
                if (existing != null)
                {
                    existing.Include(requestedPath);
                    // Extend only the in-memory deadline. A hot source cannot
                    // create a timer per signal or postpone a group indefinitely.
                    existing.Due = Math.Min(existing.Limit, Math.Max(existing.Due, now + QuietPeriod));
                    return;
                }
                var due = group.Adaptive ? Math.Max(now + InitialDelay, group.NextAllowed) : now + group.FixedWindow;
                window = group.Pending = new Window(due, group.Adaptive ? now + MaximumWait : due);
                window.Include(requestedPath);
                delay = (int)(due - now);
            }
            Schedule(key, group, window, delay);
        }

        // Keep the capturing timer callback off the duplicate-notification path.
        private void Schedule(Key key, Group group, Window window, int delay)
        {
            if (_disposed) return;
            IDisposable timer;
            try
            {
                timer = _schedule(delay, () => Elapsed(key, group, window));
                if (timer == null) throw new InvalidOperationException("No timer was created.");
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                lock (_sync)
                    if (group.Pending == window) group.Pending = null;
                Trace("schedule", ex);
                return;
            }

            // A tick or disposal may have won the race with timer construction.
            lock (_sync)
            {
                if (group.Pending == window)
                {
                    window.Timer = timer;
                    return;
                }
            }
            Release(timer);
        }

        private void Elapsed(Key key, Group group, Window window)
        {
            if (_disposed) return;
            var now = _milliseconds();
            Window next = null;
            int delay = 0;
            bool run = false;
            lock (_sync)
            {
                if (_disposed || group.Pending != window) return;
                group.Pending = null;
                if (now < window.Due)
                {
                    // The timer fired early or a more recent signal moved the deadline.
                    // Give its replacement a new identity so a late second tick is harmless.
                    next = group.Pending = window.Rearm();
                    delay = (int)(window.Due - now);
                }
                else if (group.Running)
                {
                    group.Deferred = window.Rearm();
                }
                else
                {
                    run = group.Running = true;
                    group.NextAllowed = now + MinimumInterval;
                }
            }

            Release(window.Timer);
            if (next != null) Schedule(key, group, next, delay);
            if (!run) return;

            // If the next window expires during a slow callback, deliver it once
            // after that callback returns instead of running this pair in parallel.
            while (!_disposed)
            {
                try
                {
                    // Hand off the completed set, never a mutable group-wide set.
                    // A pause, reload or slow check cannot leak targets into the next window.
                    var handler = key.Handler;
                    if (window.Targets != null && handler is DefaultAppHandler app)
                        handler = app.ForObservation(window.Targets);
                    _changed?.Invoke(key.Rule, handler);
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { Trace("callback", ex); }

                now = _milliseconds();
                lock (_sync)
                {
                    next = group.Deferred;
                    if (next == null)
                    {
                        group.Running = false;
                        return;
                    }
                    group.Deferred = null;
                    if (now >= next.Due)
                    {
                        window = next;
                        group.NextAllowed = now + MinimumInterval;
                        continue;
                    }
                    // Another change arrived after the timer expired but before
                    // the previous handler finished. Honor its remaining quiet time.
                    group.Running = false;
                    group.Pending = next;
                    delay = (int)(next.Due - now);
                }
                Schedule(key, group, next, delay);
                return;
            }
        }

        private void Release(IDisposable timer)
        {
            try { timer?.Dispose(); }
            catch (Exception ex) when (!(ex is OutOfMemoryException)) { Trace("timer disposal", ex); }
        }

        private void Trace(string operation, Exception error)
        {
            if (_disposed || _trace == null) return;
            try { _trace("watch " + operation + ": " + error.Message); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // A failing observer must not disable later notifications.
            }
        }

        public void Dispose()
        {
            var timers = new List<IDisposable>();
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                foreach (var group in _groups.Values)
                {
                    if (group.Pending?.Timer != null) timers.Add(group.Pending.Timer);
                    group.Pending = null;
                    group.Deferred = null;
                }
                _groups.Clear();
            }
            foreach (var timer in timers) Release(timer);
        }

        private sealed class Window
        {
            internal Window(long due, long limit)
            {
                Due = due;
                Limit = limit;
            }

            internal long Due;
            internal readonly long Limit;
            internal IDisposable Timer;
            internal HashSet<string> Targets;

            internal void Include(string path)
            {
                if (path == null) return;
                if (Targets == null) Targets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                Targets.Add(path);
            }

            internal Window Rearm() => new Window(Due, Limit) { Targets = this.Targets };
        }

        private sealed class Group
        {
            internal bool Adaptive;
            internal int FixedWindow;
            internal Action Signal;
            internal Window Pending;
            internal Window Deferred;
            internal bool Running;
            internal long NextAllowed;
        }

        // Separate snapshots of the same ID can have different settings. Neither
        // those nor two distinct handler objects should share an event window.
        private readonly struct Key : IEquatable<Key>
        {
            internal readonly RuleBase Rule;
            internal readonly IRuleModuleHandler Handler;

            internal Key(RuleBase rule, IRuleModuleHandler handler)
            {
                Rule = rule;
                Handler = handler;
            }

            public bool Equals(Key other)
            {
                return ReferenceEquals(Rule, other.Rule) && ReferenceEquals(Handler, other.Handler);
            }

            public override bool Equals(object obj) => obj is Key && Equals((Key)obj);

            public override int GetHashCode()
            {
                unchecked
                {
                    return RuntimeHelpers.GetHashCode(Rule) * 397 ^
                        (Handler == null ? 0 : RuntimeHelpers.GetHashCode(Handler));
                }
            }
        }
    }
}
