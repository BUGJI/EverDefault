using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading;
using EverDefault.Core.Model;

namespace EverDefault.Service.Hosting
{
    /// <summary>One wake-up for the earliest deadline. Callbacks never hold the scheduler lock.</summary>
    public sealed class RuleScheduler : IDisposable
    {
        private readonly object _sync = new object();
        private readonly Action<RuleBase> _onDue;
        private readonly Action<string> _trace;
        private readonly Func<long> _milliseconds;
        private readonly Action<int> _arm;

        private Timer _timer;
        private Plan _plan;
        private long _revision;
        private bool _ticking;
        private bool _disposed;

        public RuleScheduler(Action<RuleBase> onDue, Action<string> trace)
            : this(onDue, trace, CreateClock(), null)
        {
        }

        // Tests inject elapsed milliseconds and record requested delays without starting a timer.
        internal RuleScheduler(Action<RuleBase> onDue, Action<string> trace,
            Func<long> milliseconds, Action<int> arm)
        {
            _onDue = onDue;
            _trace = trace;
            _milliseconds = milliseconds;
            _arm = arm ?? new Action<int>(ArmTimer);
        }

        private static Func<long> CreateClock()
        {
            var clock = Stopwatch.StartNew();
            return () => clock.ElapsedMilliseconds;
        }

        // Unsigned deadlines leave room for an Int32 number of seconds even at Int64.MaxValue.
        private ulong Now => (ulong)Math.Max(0L, _milliseconds());

        public int ScheduledCount
        {
            get { lock (_sync) return _plan?.Count ?? 0; }
        }

        public void Configure(IEnumerable<RuleBase> scheduled)
        {
            long revision;
            lock (_sync)
            {
                if (_disposed) return;
                revision = ++_revision;
            }

            // Enumerating caller code can block or throw. Keep the last good plan live
            // and let a concurrent Stop or newer Configure supersede this request.
            var next = new Plan(scheduled);
            lock (_sync)
            {
                if (revision != _revision) return;
                if (next.Count == 0)
                {
                    StopLocked();
                    return;
                }

                next.Schedule(_plan, Now);
                _plan = next;
                if (!_ticking) ArmNextLocked();
            }
        }

        private void ArmTimer(int delay)
        {
            if (delay == Timeout.Infinite)
            {
                _timer?.Dispose();
                _timer = null;
            }
            else if (_timer == null)
                _timer = new Timer(state => Tick(), null, delay, Timeout.Infinite);
            else
                _timer.Change(delay, Timeout.Infinite);
        }

        private void ArmNextLocked()
        {
            var now = Now;
            var due = _plan.Due;
            // Timer.Change(int, ...) cannot represent the full range of IntervalSeconds.
            // A very long wait wakes in chunks and rechecks the same absolute deadline.
            _arm(due <= now ? 1 : (int)Math.Min((ulong)int.MaxValue, due - now));
        }

        internal void Tick()
        {
            ulong now;
            lock (_sync)
            {
                // Disposing a Timer does not cancel callbacks already queued on the thread pool.
                if (_plan == null || _ticking) return;
                now = Now;
                _ticking = true;
            }

            try
            {
                while (true)
                {
                    RuleBase rule;
                    lock (_sync)
                    {
                        // Only claim one rule. A callback may stop monitoring or publish
                        // a replacement plan before we dispatch the next member of a batch.
                        if (_plan == null || _plan.Due > now) break;
                        rule = _plan.Claim(now);
                    }

                    try { _onDue?.Invoke(rule); }
                    catch (Exception ex)
                    {
                        // A failed callback or trace sink cannot suppress its due siblings.
                        try { _trace?.Invoke("scheduler: " + ex.Message); }
                        catch (Exception) { }
                    }
                }
            }
            finally
            {
                lock (_sync)
                {
                    _ticking = false;
                    if (_plan != null) ArmNextLocked();
                }
            }
        }

        public void Stop()
        {
            lock (_sync) StopLocked();
        }

        private void StopLocked()
        {
            ++_revision;
            _plan = null;
            _arm(Timeout.Infinite);
        }

        public void Dispose()
        {
            lock (_sync)
            {
                if (_disposed) return;
                _disposed = true;
                StopLocked();
            }
        }

        private sealed class Plan
        {
            // Rules with equal periods and deadlines advance together. A heap of
            // batches keeps the next deadline at the root; ties follow input order.
            private sealed class Batch
            {
                internal readonly List<int> Members = new List<int>();
                internal ulong Period;
                internal ulong Due;
                internal ulong Next;
                internal int Cursor;
                internal int First => Members[Cursor];

                internal bool EarlierThan(Batch other)
                {
                    return Due < other.Due || (Due == other.Due && First < other.First);
                }
            }

            private struct Slot
            {
                internal RuleBase Rule;
                internal Batch Batch;
                internal int Offset;
            }

            private readonly Dictionary<Guid, int> _indices;
            private readonly List<Slot> _slots;
            private readonly List<Batch> _heap = new List<Batch>();
            internal int Count => _slots.Count;
            internal ulong Due => _heap[0].Due;

            internal Plan(IEnumerable<RuleBase> rules)
            {
                int size = (rules as ICollection<RuleBase>)?.Count ?? 0;
                _indices = new Dictionary<Guid, int>(size);
                _slots = new List<Slot>(size);
                if (rules == null) return;
                foreach (var rule in rules)
                {
                    if (rule == null) continue;
                    int index;
                    var slot = new Slot { Rule = rule };
                    if (_indices.TryGetValue(rule.Id, out index))
                        _slots[index] = slot; // last definition, first position
                    else
                    {
                        _indices.Add(rule.Id, _slots.Count);
                        _slots.Add(slot);
                    }
                }
            }

            internal void Schedule(Plan previous, ulong now)
            {
                var batches = new Dictionary<(ulong, ulong), Batch>();
                for (int i = 0; i < _slots.Count; i++)
                {
                    var slot = _slots[i];
                    ulong period = (ulong)Math.Max(5, slot.Rule.IntervalSeconds) * 1000UL;
                    ulong due = previous?.Deadline(slot.Rule.Id, period) ?? now + period;
                    Batch batch;
                    if (!batches.TryGetValue((due, period), out batch))
                    {
                        batch = new Batch { Due = due, Period = period };
                        batches.Add((due, period), batch);
                        _heap.Add(batch);
                    }

                    slot.Batch = batch;
                    slot.Offset = batch.Members.Count;
                    batch.Members.Add(i);
                    _slots[i] = slot;
                }
                for (int i = _heap.Count / 2 - 1; i >= 0; i--) SiftDown(i);
            }

            private ulong? Deadline(Guid id, ulong period)
            {
                int index;
                if (!_indices.TryGetValue(id, out index)) return null;
                var slot = _slots[index];
                if (slot.Batch.Period != period) return null;
                // During a reload only already-claimed rows move to the next cycle.
                return slot.Offset < slot.Batch.Cursor ? slot.Batch.Next : slot.Batch.Due;
            }

            internal RuleBase Claim(ulong now)
            {
                var batch = _heap[0];
                var rule = _slots[batch.First].Rule;
                // After a late wake, execute once rather than replaying missed intervals.
                if (batch.Cursor == 0) batch.Next = now + batch.Period;
                if (++batch.Cursor == batch.Members.Count)
                {
                    batch.Due = batch.Next;
                    batch.Cursor = 0;
                }
                if (_heap.Count > 1) SiftDown(0);
                return rule;
            }

            private void SiftDown(int index)
            {
                var batch = _heap[index];
                while (index < _heap.Count / 2)
                {
                    int child = index * 2 + 1;
                    if (child + 1 < _heap.Count && _heap[child + 1].EarlierThan(_heap[child])) child++;
                    if (!_heap[child].EarlierThan(batch)) break;
                    _heap[index] = _heap[child];
                    index = child;
                }
                _heap[index] = batch;
            }
        }
    }
}
