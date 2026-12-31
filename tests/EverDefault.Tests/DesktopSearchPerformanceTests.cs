using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.App;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopSearchPerformanceTests
    {
        private static readonly Guid RuleId = Guid.Parse("abcde012-3456-47ab-baaa-00000000fdef");

        [Fact]
        public void AppendingTextKeepsCandidatesOutsideTheVisibleLimit()
        {
            var commands = Enumerable.Range(0, 1500)
                .Select(i => new PaletteCommand { Title = "图片 " + i }).ToList();
            var last = new PaletteCommand { Title = "图片预览" };
            commands.Add(last);
            var search = new PaletteSearch(commands);
            int total;
            Assert.DoesNotContain(last, search.Find("图片", 60, out total));
            Assert.Equal(commands.Count, total);
            Assert.Same(last, Assert.Single(search.Find("图片预览", 60, out total)));
            Assert.Equal(1, total);
            Assert.Empty(search.Find("图片预览器", 60, out total));
            Assert.Equal(0, total);
            Assert.Equal(commands.Take(60), search.Find("图片", 60, out total));
            Assert.Equal(commands.Count, total);
        }

        [Fact]
        public void RefinementPreservesRankingAndOriginalOrderAcrossFields()
        {
            var commands = new List<PaletteCommand>
            {
                new PaletteCommand { Title = "list", Subtitle = "PDF reader" },
                new PaletteCommand { Title = "Readers PDF", Subtitle = "reader" },
                new PaletteCommand { Title = "PDF", Subtitle = "reader" },
                new PaletteCommand { Title = "Open PDF reader" },
                new PaletteCommand { Title = "PDF reader settings" },
                new PaletteCommand { Title = "PDF reader" }
            };
            var search = new PaletteSearch(commands);
            int total;
            search.Find("p", 2, out total);
            search.Find("pd", 2, out total);
            search.Find("pdf ", 2, out total);
            search.Find("pdf re", 2, out total);
            var matches = search.Find("pdf reader", 6, out total);
            Assert.Equal(6, total);
            Assert.Equal(new[] { 5, 4, 3, 0, 1, 2 }, matches.Select(item => commands.IndexOf(item)));
            Assert.Equal(commands.Take(2), search.Find("", 2, out total));
            Assert.Equal(commands.Count, total);
            Assert.Empty(search.Find("reader", 0, out total));
            Assert.Equal(6, total);
            Assert.Same(commands[4], Assert.Single(search.Find("reader settings", 60, out total)));
        }

        [Fact]
        public void IncrementalActivitySearchRestartsForBroaderFiltersAndReplacementSnapshots()
        {
            var rows = new List<ActivityItem>
            {
                new ActivityItem { Title = "reader", RuleName = "PDF", IsFailed = true },
                new ActivityItem { Title = "READER", RawDetail = "example.pdf", IsBlocked = true },
                new ActivityItem { Title = "editor", RuleName = "PDF" },
                null
            };
            var search = new ActivitySearch();
            Assert.Equal(3, search.Filter(rows, "all", "").Count);
            var export = search.Filter(rows, "all", "read");
            Assert.Same(export, search.Filter(rows, "all", " read  "));
            Assert.Same(rows[0], Assert.Single(search.Filter(rows, "failed", "reader pdf")));
            Assert.Same(rows[1], Assert.Single(search.Filter(rows, "blocked", "reader pdf")));
            Assert.Equal(2, search.Filter(rows, "all", "reader pdf").Count);
            Assert.Equal(3, search.Filter(rows, "all", "pdf").Count);
            Assert.Empty(search.Filter(rows, "all", "pdf never"));
            var replacement = new List<ActivityItem> { new ActivityItem { Title = "pdf never" } };
            Assert.Same(replacement[0], Assert.Single(search.Filter(replacement, "all", "pdf never")));
            Assert.Equal(new[] { rows[0], rows[1] }, export);
        }

        [Fact]
        public void GuidSearchStillAcceptsPartialTokensAndMixedCase()
        {
            var row = new ActivityItem { RuleId = RuleId };
            var id = RuleId.ToString("D").ToUpperInvariant();
            for (int start = 0; start < id.Length; start++)
                for (int size = 1; size <= id.Length - start; size++)
                    Assert.True(DesktopPageTools.Matches(row, "all", new[] { id.Substring(start, size) }));
            Assert.False(DesktopPageTools.Matches(row, "all", new[] { "无匹配项" }));
            Assert.False(DesktopPageTools.Matches(row, "all", new[] { id + "0" }));
            row.Detail = "备注包含不可用的文件";
            Assert.True(DesktopPageTools.Matches(row, "all", new[] { "不可用", "fDeF" }));
        }

        [Fact]
        public void BurstGroupingMatchesStableFullKeyGroupingAndOnlyPublishesFinalCounts()
        {
            var minute = new DateTime(2025, 1, 1, 12, 0, 0, DateTimeKind.Utc);
            var rows = Enumerable.Range(0, 500).Select(i => new ActivityItem
            {
                Id = 500 - i, RuleId = i % 6 == 0 ? (Guid?)null : RuleId,
                Utc = minute.AddSeconds(i % 77), Title = i % 3 == 0 ? null : "事件",
                Detail = i % 5 == 0 ? "a|b" : "", RawDetail = i % 4 == 0 ? null : "",
                IsFailed = i % 9 == 0, IsBlocked = i % 7 == 0, IsLogged = i % 8 == 0
            }).ToList();
            var expected = rows.GroupBy(r => new
            {
                r.RuleId, Minute = r.Utc.Ticks / TimeSpan.TicksPerMinute, r.Title,
                r.Detail, r.RawDetail, r.FilterKey, r.IsLogged
            }).ToList();
            var actual = DesktopPageTools.GroupRows(rows);
            Assert.Equal(expected.Select(group => group.First()), actual);
            Assert.Equal(expected.Select(group => group.Count()), actual.Select(row => row.DuplicateCount));
            var repeated = Enumerable.Range(0, 500).Select(i => new ActivityItem
                { Id = i, RuleId = RuleId, Title = "same", Utc = minute }).ToList();
            var notifications = 0;
            repeated[0].PropertyChanged += (sender, e) =>
            {
                if (e.PropertyName == nameof(ActivityItem.DuplicateCount)) notifications++;
            };
            Assert.Equal(500, Assert.Single(DesktopPageTools.GroupRows(repeated)).DuplicateCount);
            Assert.Equal(500, Assert.Single(DesktopPageTools.GroupRows(repeated)).DuplicateCount);
            Assert.Equal(1, notifications);
            Assert.Equal(1, Assert.Single(DesktopPageTools.GroupRows(repeated.Take(1).ToList())).DuplicateCount);
            Assert.Equal(2, notifications);
        }

        [Fact]
        public void TimeSearchCanPromoteANonRepresentativeDuplicate()
        {
            var rows = new List<ActivityItem>
            {
                new ActivityItem { Id = 2, RuleId = RuleId, Time = "12:05:15" },
                new ActivityItem { Id = 1, RuleId = RuleId, Time = "12:05:04" }
            };
            var search = new ActivitySearch();
            var before = DesktopPageTools.GroupRows(search.Filter(rows, "all", "12:05"));
            Assert.Equal(2, Assert.Single(before).DuplicateCount);
            var after = DesktopPageTools.GroupRows(search.Filter(rows, "all", "12:05:04"));
            Assert.Same(rows[1], Assert.Single(after));
            Assert.False(rows[1].HasDuplicates);
        }
    }
}
