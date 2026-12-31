using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.App;
using EverDefault.Core.Model;
using Xunit;

namespace EverDefault.Tests
{
    public class NotificationCenterTests
    {
        private DateTime _now = new DateTime(2025, 2, 3, 0, 0, 0, DateTimeKind.Utc);
        private readonly NotificationCenter _center;
        private readonly List<NotificationMessage> _shown = new List<NotificationMessage>();
        private readonly AppSettings _settings = new AppSettings { ShowNotifications = true, NotifyOnFailure = true };

        public NotificationCenterTests()
        {
            _center = new NotificationCenter(() => _now);
            _center.Notify += _shown.Add;
        }

        private static ActivityItem Event(long id, bool failure = false, Guid? rule = null)
        {
            return new ActivityItem
            {
                Id = id, IsFailed = failure, IsBlocked = !failure, RuleId = rule, Detail = id.ToString()
            };
        }

        private void Receive(params ActivityItem[] items) => _center.Process(items, _settings);

        [Fact]
        public void EmptyBaselineDoesNotSwallowFirstAlert()
        {
            Receive();
            Receive(Event(1));
            Assert.Equal("1", Assert.Single(_shown).Text);
        }

        [Fact]
        public void MissingInitialReadDoesNotReplayHistory()
        {
            _center.Process(null, _settings);
            Receive(Event(11), null, Event(9));
            Assert.Empty(_shown);
            Receive(Event(11), Event(12));
            Assert.Equal("12", Assert.Single(_shown).Text);
        }

        [Fact]
        public void NewestFailureWinsRegardlessOfWireOrder()
        {
            Receive();
            Receive(Event(5), Event(3, true), Event(1), Event(4, true), Event(2));
            Assert.Equal("4", Assert.Single(_shown).Text);
            Assert.True(_shown[0].IsFailure);
            _now = _now.AddMinutes(2);
            Receive(Event(5), Event(4, true));
            Assert.Single(_shown);
        }

        [Fact]
        public void MutedEventsAreConsumed()
        {
            Receive();
            _settings.ShowNotifications = false;
            Receive(Event(1));
            _settings.ShowNotifications = true;
            _settings.NotifyOnFailure = false;
            Receive(Event(2, true), Event(1));
            _settings.NotifyOnFailure = true;
            Receive(Event(2, true), Event(1));
            Assert.Empty(_shown);
        }

        [Fact]
        public void CooldownsHaveIndependentBoundaries()
        {
            var rule = Guid.NewGuid();
            Receive();
            Receive(Event(1, false, rule));
            _now = _now.AddSeconds(7);
            Receive(Event(2));
            _now = _now.AddSeconds(1);
            Receive(Event(3, true, rule), Event(4));
            _now = _now.AddSeconds(51);
            Receive(Event(5, false, rule));
            _now = _now.AddSeconds(1);
            Receive(Event(6, true, rule));
            Assert.Equal(new[] { "1", "4", "6" }, _shown.Select(m => m.Text));
        }

        [Fact]
        public void TimeRollbackDoesNotBlockFutureNotifications()
        {
            var rule = Guid.NewGuid();
            Receive();
            Receive(Event(1, false, rule));
            _now = _now.AddDays(-1);
            Receive(Event(2, true, rule));
            Assert.Equal(2, _shown.Count);
        }

        [Fact]
        public void RestartAndClearResetLimitsButDoNotReplayOldEntries()
        {
            Receive(Event(99));
            Receive(Event(100));
            _center.Reset();
            Receive(Event(200));
            Receive(Event(201));
            Receive();
            Receive(Event(1));
            Assert.Equal(new[] { "100", "201", "1" }, _shown.Select(m => m.Text));
        }

        [Fact]
        public void EmptyDetailsHaveUsableBalloonText()
        {
            Receive();
            var entry = Event(1);
            entry.Detail = null;
            Receive(entry);
            Assert.False(string.IsNullOrWhiteSpace(Assert.Single(_shown).Text));
        }
    }
}
