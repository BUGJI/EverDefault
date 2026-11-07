using System;
using System.Collections.Generic;
using System.Threading;
using EverDefault.Core.Model;

namespace EverDefault.Service.Hosting
{
    /// <summary>
    /// Drives <see cref="RuleMode.Schedule"/> rules. Ticks are reentrancy-guarded and the
    /// callback is invoked outside the internal lock so rule execution never blocks status
    /// queries.
    /// </summary>
    public sealed class RuleScheduler : IDisposable
    {
        private readonly object _sync = new object();
        private readonly Dictionary<Guid, DateTime> _nextDue = new Dictionary<Guid, DateTime>();
        private readonly Dictionary<Guid, RuleBase> _rules = new Dictionary<Guid, RuleBase>();
        private readonly Action<RuleBase> _onDue;
        private readonly Action<string> _trace;

        private Timer _timer;
        private int _ticking;

        public RuleScheduler(Action<RuleBase> onDue, Action<string> trace)
        {
            _onDue = onDue;
            _trace = trace;
        }

        public int ScheduledCount
        {
            get
            {
                lock (_sync)
                    return _rules.Count;
            }
        }

        public void Configure(IEnumerable<RuleBase> scheduled)
        {
            lock (_sync)
            {
                _rules.Clear();
                _nextDue.Clear();

                var now = DateTime.UtcNow;
                foreach (var rule in scheduled ?? new List<RuleBase>())
                {
                    if (rule == null)
                        continue;

                    _rules[rule.Id] = rule;
                    _nextDue[rule.Id] = now.AddSeconds(Math.Max(5, rule.IntervalSeconds));
                }

                SetTimerLocked(_rules.Count > 0);
            }
        }

        public void Stop()
        {
            lock (_sync)
                SetTimerLocked(false);
        }

        private void SetTimerLocked(bool enabled)
        {
            if (enabled)
            {
                if (_timer == null)
                    _timer = new Timer(OnTick, null, 1000, 1000);
            }
            else if (_timer != null)
            {
                _timer.Dispose();
                _timer = null;
            }
        }

        private void OnTick(object state)
        {
            if (Interlocked.Exchange(ref _ticking, 1) != 0)
                return; // previous tick is still running

            try
            {
                var due = new List<RuleBase>();
                lock (_sync)
                {
                    var now = DateTime.UtcNow;
                    var dueIds = new List<Guid>();
                    foreach (var pair in _nextDue)
                    {
                        if (pair.Value <= now)
                            dueIds.Add(pair.Key);
                    }

                    foreach (var id in dueIds)
                    {
                        RuleBase rule;
                        if (!_rules.TryGetValue(id, out rule))
                            continue;

                        due.Add(rule);
                        _nextDue[id] = now.AddSeconds(Math.Max(5, rule.IntervalSeconds));
                    }
                }

                var handler = _onDue;
                if (handler == null)
                    return;

                foreach (var rule in due)
                    handler(rule);
            }
            catch (Exception ex)
            {
                var trace = _trace;
                if (trace != null)
                    trace("scheduler: " + ex.Message);
            }
            finally
            {
                Interlocked.Exchange(ref _ticking, 0);
            }
        }

        public void Dispose()
        {
            lock (_sync)
                SetTimerLocked(false);
        }
    }
}
