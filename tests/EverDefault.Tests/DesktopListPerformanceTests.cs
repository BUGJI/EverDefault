using System;
using System.Collections.Generic;
using System.Collections.Specialized;
using System.Globalization;
using System.Linq;
using EverDefault.App;
using EverDefault.Core.Model;
using Xunit;

namespace EverDefault.Tests
{
    // No windows, shell integration or IPC. Assert the amount of observable work,
    // not elapsed time: the tests should be deterministic on a slow CI worker.
    public sealed class DesktopListPerformanceTests
    {
        private static readonly DateTime Now = new DateTime(2031, 6, 12, 12, 0, 0, DateTimeKind.Utc);

        [Fact]
        public void TenThousandRowsPublishOneResetAndEquivalentResultsPublishNothing()
        {
            var rows = Enumerable.Range(0, 10000).Select(i => new RuleRow(
                new CustomRegistryRule { Name = "rule " + i })).ToList();
            var view = new DesktopRows<RuleRow>();
            var notifications = new List<NotifyCollectionChangedAction>();
            view.CollectionChanged += (sender, args) => notifications.Add(args.Action);

            Assert.True(view.ReplaceWith(rows));
            Assert.Equal(NotifyCollectionChangedAction.Reset, Assert.Single(notifications));
            Assert.False(view.ReplaceWith(rows));
            Assert.False(view.ReplaceWith(rows.ToList()));
            Assert.Single(notifications);
            Assert.Same(rows[9999], view[9999]);
            Assert.True(view.ReplaceWith(new List<RuleRow>()));
            Assert.Equal(2, notifications.Count);
            Assert.Empty(view);
        }

        [Fact]
        public void NewSnapshotReplacesTheRowWithoutMutatingThePublishedDraftBase()
        {
            var previous = Rule("old", true);
            var current = Rule("new", false);
            current.Rule.Id = previous.Rule.Id;
            var view = new DesktopRows<RuleRow>();
            var search = new RuleListSearch();
            var published = new List<RuleRow> { previous };
            var updated = new List<RuleRow> { current };

            view.ReplaceWith(search.Filter(published, "old", "all"));
            var editingId = Assert.Single(view).Rule.Id;
            view.ReplaceWith(search.Filter(updated, "old", "all"));
            Assert.Empty(view);
            view.ReplaceWith(search.Filter(updated, "", "disabled"));
            Assert.Same(current, Assert.Single(view, row => row.Rule.Id == editingId));
            Assert.True(previous.IsEnabled);
            Assert.Equal("old", previous.Name);
        }

        [Fact]
        public void NarrowingReusesTextMatchesAndStatusChangesNeverRepeatTheTextSearch()
        {
            var source = new List<string> { "alpha", "alpine", "beta", "gamma" };
            var search = new CountingSearch();
            var initial = search.Filter(source, " al ", "all");
            Assert.Equal(4, search.Checks);
            Assert.Same(initial, search.Filter(source, "AL", "all"));
            Assert.Single(search.Filter(source, "al", "first"));
            Assert.Equal(4, search.Checks);
            Assert.Equal("alpine", Assert.Single(search.Filter(source, "alpi", "all")));
            Assert.Equal(6, search.Checks);
            Assert.Equal(4, search.Filter(source, "a", "all").Count);
            Assert.Equal(10, search.Checks);
            Assert.Same(source, search.Filter(source, "", "all"));
        }

        [Theory]
        [InlineData("all")]
        [InlineData("enabled")]
        [InlineData("disabled")]
        public void IndexedRuleSearchAgreesWithOriginalScanForEachField(string tag)
        {
            var first = Rule("Theme", true);
            first.Rule.Id = Guid.Parse("190d3f93-1441-4970-a5b0-a1896acd7d77");
            var rows = new List<RuleRow>
            {
                first, Rule("中文", false),
                new RuleRow(new NameSpaceRule { MatchPattern = "menu-icon" }),
                new RuleRow(new DefaultAppRule { AppName = "Viewer", Extensions = new List<string> { ".png" } })
            };
            var search = new RuleListSearch();
            foreach (var query in new[] { " ", "th", "THEME", "中文", "Dark", "PreferenceName", "Sample",
                "  190D3F93-14  ", "监控", "停用", "menu-icon", ".png", "nothing", "no", "" })
            {
                var text = query.Trim();
                var expected = rows.Where(row =>
                    (tag == "all" || (tag == "enabled") == row.Rule.Enabled) &&
                    (text.Length == 0 || SearchText.Matches(row.Name, text) ||
                    SearchText.Matches(row.Target, text) || SearchText.Matches(row.Summary, text) ||
                    SearchText.Matches((row.Rule as CustomRegistryRule)?.ValueName, text) ||
                    SearchText.Matches(row.Rule.Id.ToString("D"), text)));
                Assert.Equal(expected.ToArray(), search.Filter(rows, query, tag).ToArray());
            }
        }

        [Fact]
        public void UnchangedPollsLeaveRowsAndFormattedStatusTextUntouched()
        {
            var groups = Enumerable.Range(0, 5000).Select(i =>
                Group(true, Now.AddMinutes(i + 1))).ToList();
            var status = new ProtectionPauseIndex(groups, Now);
            var lastText = groups[0].StatusText;
            int notifications = 0;
            foreach (var item in groups) item.PropertyChanged += (s, e) => notifications++;

            for (int i = 0; i < 59; i++)
                Assert.False(status.Refresh(Now.AddSeconds(i)));
            Assert.Equal(0, notifications);
            Assert.Same(lastText, groups[0].StatusText);
            Assert.Equal(5000, status.Paused);

            Assert.True(status.Refresh(Now.AddMinutes(1)));
            Assert.Equal(4999, status.Paused);
            Assert.Equal(1, status.Active);
            Assert.Equal("保护中", groups[0].StatusShort);
            Assert.True(groups[1].Paused);
            Assert.False(status.Refresh(Now.AddMinutes(1)));
        }

        [Fact]
        public void GroupedPauseUsesLatestDeadlineAndHandlesClockRollback()
        {
            var group = Group(true, Now.AddMinutes(1), Now.AddHours(3));
            var disabled = Group(false, Now.AddHours(6));
            var items = new List<ProtectionItem> { group, disabled, Group(true, null) };
            var status = new ProtectionPauseIndex(items, Now);
            var initial = group.StatusShort;
            Assert.Equal(1, status.Disabled);
            Assert.Equal(1, status.Paused);
            Assert.Equal(1, status.Active);
            Assert.False(status.Refresh(Now.AddHours(1)));
            Assert.Equal(initial, group.StatusShort);
            Assert.True(status.Refresh(Now.AddHours(3)));
            Assert.Equal(2, status.Active);
            Assert.Equal(0, status.Paused);
            Assert.True(status.Refresh(Now));
            Assert.Equal(initial, group.StatusShort);
            Assert.Contains(Now.AddHours(3).ToLocalTime().ToString("HH:mm"), group.StatusText);
            Assert.False(disabled.Paused);
        }

        [Fact]
        public void LocalTimeFormattingChangesRefreshLabelsWithoutChangingMembership()
        {
            var original = CultureInfo.CurrentCulture;
            try
            {
                var culture = (CultureInfo)CultureInfo.InvariantCulture.Clone();
                CultureInfo.CurrentCulture = culture;
                var group = Group(true, Now.AddHours(1));
                var status = new ProtectionPauseIndex(new List<ProtectionItem> { group }, Now);
                culture.DateTimeFormat.TimeSeparator = "·";
                Assert.False(status.Refresh(Now));
                Assert.Contains("·", group.StatusShort);
                Assert.Equal(1, status.Paused);
            }
            finally
            {
                CultureInfo.CurrentCulture = original;
            }
        }

        [Fact]
        public void ExpiryRefiltersThePausedChipWithoutDiscardingTheTextQuery()
        {
            var first = Group(true, Now.AddSeconds(1));
            var second = Group(true, Now.AddMinutes(1));
            second.Title = "other";
            var items = new List<ProtectionItem> { first, second };
            var status = new ProtectionPauseIndex(items, Now);
            var search = new ProtectionListSearch();
            Assert.Same(first, Assert.Single(search.Filter(items, "sample", "paused")));
            var expired = status.Refresh(Now.AddSeconds(1));
            Assert.Empty(search.Filter(items, "sample", "paused", expired));
            Assert.Same(first, Assert.Single(search.Filter(items, "sample", "active")));
            Assert.Same(second, Assert.Single(search.Filter(items, "自定义", "paused")));
            Assert.Equal(2, search.Filter(items, "Subtitle", "all").Count);
        }

        private static RuleRow Rule(string name, bool enabled)
        {
            return new RuleRow(new CustomRegistryRule
            {
                Name = name,
                KeyPatterns = new List<string> { @"HKCU\Software\Sample" },
                Enabled = enabled,
                ValueName = "PreferenceName",
                ExpectedData = "Dark"
            });
        }

        private static ProtectionItem Group(bool enabled, DateTime? until, DateTime? second = null)
        {
            var group = new ProtectionItem { Title = "sample", Subtitle = "subtitle", ModuleText = "自定义" };
            group.Rules.Add(new CustomRegistryRule { Enabled = enabled, PausedUntilUtc = until });
            if (second.HasValue)
                group.Rules.Add(new CustomRegistryRule { Enabled = enabled, PausedUntilUtc = second });
            ProtectionBuilder.ApplyStatus(group, Now);
            return group;
        }

        private sealed class CountingSearch : DesktopSearch<string>
        {
            internal int Checks { get; private set; }

            protected override bool MatchesText(string row, string query)
            {
                Checks++;
                return SearchText.Matches(row, query);
            }

            protected override bool MatchesStatus(string row, string tag) => row == "alpha";
        }
    }
}
