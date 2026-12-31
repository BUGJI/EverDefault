using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading;
using EverDefault.Core.Model;
using EverDefault.Service.Modules;

namespace EverDefault.Service.Hosting
{
    /// <summary>
    /// One rebuild's managed notification queue. The callback receives a rule and a
    /// handler, not a target, so all targets of the same pair share the first 500 ms
    /// window. No worker is occupied while the window is open.
    /// </summary>
    internal sealed class WatchDispatch : IDisposable
    {
        private const int WindowMilliseconds = 500;
        private readonly object _sync = new object();
        private readonly Dictionary<Key, Group> _groups = new Dictionary<Key, Group>();
        private readonly Action<RuleBase, IRuleModuleHandler> _changed;
        private readonly Action<string> _trace;
        private readonly Func<int, Action, IDisposable> _schedule;
        private volatile bool _disposed;

        internal WatchDispatch(Action<RuleBase, IRuleModuleHandler> changed, Action<string> trace,
            Func<int, Action, IDisposable> schedule = null)
        {
            _changed = changed;
            _trace = trace;
            _schedule = schedule ?? ScheduleTimer;
        }

        internal Action For(RuleBase rule, IRuleModuleHandler handler)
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
                return group.Signal;
            }
        }

        private Group CreateGroup(Key key)
        {
            var group = new Group();
            group.Signal = () => Signal(key, group);
            return group;
        }

        private static IDisposable ScheduleTimer(int milliseconds, Action fire)
        {
            return new Timer(state => ((Action)state)(), fire, milliseconds, Timeout.Infinite);
        }

        private void Signal(Key key, Group group)
        {
            Window window;
            lock (_sync)
            {
                if (_disposed || group.Pending != null || group.Ready) return;
                window = group.Pending = new Window();
            }
            Schedule(key, group, window);
        }

        // Keep the capturing timer callback off the duplicate-notification path.
        private void Schedule(Key key, Group group, Window window)
        {
            IDisposable timer;
            try
            {
                timer = _schedule(WindowMilliseconds, () => Elapsed(key, group, window));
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
            bool run;
            lock (_sync)
            {
                if (_disposed || group.Pending != window) return;
                group.Pending = null;
                run = !group.Running;
                if (run) group.Running = true;
                else group.Ready = true;
            }

            Release(window.Timer);
            if (!run) return;

            // If the next window expires during a slow callback, deliver it once
            // after that callback returns instead of running this pair in parallel.
            while (!_disposed)
            {
                try { _changed?.Invoke(key.Rule, key.Handler); }
                catch (Exception ex) when (!(ex is OutOfMemoryException)) { Trace("callback", ex); }

                lock (_sync)
                {
                    if (!group.Ready)
                    {
                        group.Running = false;
                        return;
                    }
                    group.Ready = false;
                }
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
                    group.Ready = false;
                }
                _groups.Clear();
            }
            foreach (var timer in timers) Release(timer);
        }

        private sealed class Window
        {
            internal IDisposable Timer;
        }

        private sealed class Group
        {
            internal Action Signal;
            internal Window Pending;
            internal bool Running;
            internal bool Ready;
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
