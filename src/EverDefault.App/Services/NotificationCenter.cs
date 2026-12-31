using System;
using System.Collections.Generic;
using EverDefault.Core.Model;

namespace EverDefault.App
{
    public sealed class NotificationMessage
    {
        public string Title { get; set; }

        public string Text { get; set; }

        public Guid? RuleId { get; set; }

        public bool IsFailure { get; set; }
    }

    /// <summary>
    /// Turns new activity entries into at most one balloon every few seconds, so a burst of
    /// registry writes does not flood the tray.
    /// </summary>
    public sealed class NotificationCenter
    {
        private static readonly TimeSpan GlobalGap = TimeSpan.FromSeconds(8);
        private static readonly TimeSpan RuleGap = TimeSpan.FromSeconds(60);

        private readonly Dictionary<Guid, DateTime> _lastByRule = new Dictionary<Guid, DateTime>();
        private readonly Func<DateTime> _utcNow;
        private long _lastSeenId = -1;
        private DateTime? _lastShown;

        public NotificationCenter() : this(() => DateTime.UtcNow) { }

        internal NotificationCenter(Func<DateTime> utcNow)
        {
            _utcNow = utcNow;
        }

        public event Action<NotificationMessage> Notify;

        public void Reset()
        {
            _lastSeenId = -1;
            _lastByRule.Clear();
            _lastShown = null;
        }

        public void Process(IEnumerable<ActivityItem> items, AppSettings settings)
        {
            // A failed read is different from an empty first snapshot.
            if (items == null)
                return;

            var now = _utcNow();
            if (_lastShown.HasValue && now < _lastShown.Value)
            {
                _lastShown = null;
                _lastByRule.Clear();
            }

            var handler = Notify;
            var canShow = _lastSeenId >= 0 && handler != null && settings?.ShowNotifications == true &&
                          (!_lastShown.HasValue || now - _lastShown.Value >= GlobalGap);
            long max = 0;
            ActivityItem best = null;
            foreach (var item in items)
            {
                if (item == null)
                    continue;

                max = Math.Max(max, item.Id);
                if (!canShow || item.Id <= _lastSeenId || (!item.IsBlocked && !item.IsFailed)
                    || (item.IsFailed && !settings.NotifyOnFailure))
                    continue;

                DateTime last;
                if (item.RuleId.HasValue && _lastByRule.TryGetValue(item.RuleId.Value, out last)
                    && now - last < RuleGap)
                    continue;

                // One balloon per batch. Prioritize the newest actionable failure.
                if (best == null || (item.IsFailed && !best.IsFailed)
                    || (item.IsFailed == best.IsFailed && item.Id > best.Id))
                    best = item;
            }

            if (max < _lastSeenId)
                Reset();
            _lastSeenId = max;
            if (best == null)
                return;

            _lastShown = now;
            if (best.RuleId.HasValue)
            {
                if (_lastByRule.Count >= 16)
                {
                    var stale = new List<Guid>();
                    foreach (var pair in _lastByRule)
                        if (now - pair.Value >= RuleGap) stale.Add(pair.Key);
                    foreach (var id in stale)
                        _lastByRule.Remove(id);
                }
                _lastByRule[best.RuleId.Value] = now;
            }

            handler(new NotificationMessage
            {
                Title = best.IsFailed ? "有一次修改没能改回" : "已改回你的设置",
                Text = string.IsNullOrWhiteSpace(best.Detail) ? "请在活动页查看详情。" : best.Detail,
                RuleId = best.RuleId,
                IsFailure = best.IsFailed
            });
        }
    }
}
