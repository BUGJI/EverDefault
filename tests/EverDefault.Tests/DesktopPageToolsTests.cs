using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EverDefault.App;
using Xunit;

namespace EverDefault.Tests
{
    public class DesktopPageToolsTests
    {
        [Theory]
        [InlineData("")]
        [InlineData("0")]
        [InlineData("-3")]
        [InlineData("30.1")]
        [InlineData("2147483647")]
        [InlineData("2147483648")]
        public void InvalidRetentionIsRejected(string text)
        {
            int days;
            Assert.False(DesktopPageTools.TryRetention(text, new DateTime(2025, 1, 1), out days));
        }

        [Fact]
        public void RetentionMustFitUtcCutoff()
        {
            int days;
            DateTime now = DateTime.MinValue.AddDays(100).AddHours(5);
            Assert.True(DesktopPageTools.TryRetention(" 100 ", now, out days));
            Assert.Equal(100, days);
            Assert.False(DesktopPageTools.TryRetention("101", now, out days));
        }

        [Fact]
        public void TermsCanSpanRuleTimeAndDetails()
        {
            var row = new ActivityItem
            {
                RuleId = Guid.NewGuid(), Title = "浏览器", RuleName = "Firefox",
                RawDetail = "config.ini", Time = "11:49:15", IsLogged = true
            };
            var terms = DesktopPageTools.Terms("  FIREFOX \t  浏览器  " +
                "\n.INI  11:49 " + row.RuleId.Value.ToString("D").ToUpperInvariant());
            Assert.Equal(5, terms.Length);
            Assert.True(DesktopPageTools.Matches(row, "logged", terms));
            Assert.False(DesktopPageTools.Matches(row, "blocked", terms));
            Assert.False(DesktopPageTools.Matches(row, "all", DesktopPageTools.Terms("Firefox .pdf")));
            Assert.True(DesktopPageTools.Matches(row, "all", DesktopPageTools.Terms(null)));
        }

        [Fact]
        public void GroupsUseActualMinutesAndResetCounts()
        {
            var minute = new DateTime(2025, 5, 1, 0, 1, 0, DateTimeKind.Utc);
            var a = new ActivityItem { Utc = minute, TimeText = "刚刚", Title = "相同" };
            var b = new ActivityItem { Utc = minute.AddSeconds(23), TimeText = "刚刚", Title = "相同" };
            var c = new ActivityItem { Utc = minute.AddSeconds(-1), TimeText = "刚刚", Title = "相同" };
            var groups = DesktopPageTools.GroupRows(new List<ActivityItem> { a, b, c });
            Assert.Equal(2, groups.Count);
            Assert.Same(a, groups[0]);
            Assert.Same(c, groups[1]);
            Assert.Equal(2, a.DuplicateCount);
            Assert.False(Assert.Single(DesktopPageTools.GroupRows(new List<ActivityItem> { a })).HasDuplicates);
        }

        [Fact]
        public void DistinctFieldsAndOutcomesCannotCollapse()
        {
            var rows = new List<ActivityItem>
            {
                new ActivityItem { Title = "A|B", Detail = "C" },
                new ActivityItem { Title = "A", Detail = "B|C" },
                new ActivityItem { Title = "A", Detail = "B|C", IsFailed = true },
                new ActivityItem { Title = "A", Detail = "B|C", RawDetail = "different" },
                new ActivityItem { Title = "A", Detail = "B|C", RuleId = Guid.NewGuid() }
            };
            Assert.Equal(rows.Count, DesktopPageTools.GroupRows(rows).Count);
        }

        [Fact]
        public void ExactCommandCanWinBeyondSixtyAndTiesRemainStable()
        {
            var commands = Enumerable.Range(0, 80)
                .Select(i => new PaletteCommand { Title = "test " + i }).ToList();
            commands.Add(new PaletteCommand { Title = "Test" });
            int count;
            var matches = DesktopPageTools.FindCommands(commands, "test", 60, out count);
            Assert.Equal(81, count);
            Assert.Equal(60, matches.Count);
            Assert.Same(commands[80], matches[0]);
            Assert.Same(commands[0], matches[1]);
            Assert.Same(commands[58], matches[59]);
        }

        [Fact]
        public void CommandSearchCombinesFields()
        {
            var commands = new List<PaletteCommand>
            {
                new PaletteCommand { Title = "设置" },
                new PaletteCommand { Title = "设置", Subtitle = "主题" },
                new PaletteCommand { Title = "帮助", Subtitle = "主题" }
            };
            int count;
            var matches = DesktopPageTools.FindCommands(commands, "主题  设置", 60, out count);
            Assert.Same(commands[1], Assert.Single(matches));
            Assert.Equal(1, count);
            Assert.Equal(commands.Take(2), DesktopPageTools.FindCommands(commands, "", 2, out count));
            Assert.Equal(3, count);
        }

        [Theory]
        [InlineData("=SUM(1,2)")]
        [InlineData("\t  +3")]
        [InlineData("\r\n-1")]
        [InlineData("@alias")]
        [InlineData("＝123")]
        public void CsvFormulaIsLiteral(string input)
        {
            Assert.Equal("\"'" + input + "\"", DesktopPageTools.CsvCell(input));
        }

        [Fact]
        public void ExportPreservesEveryEntryAndRefusesToReplaceFiles()
        {
            using (var folder = new TempDirectory())
            {
                var path = folder.File("records.csv");
                var date = new DateTime(2025, 5, 1, 14, 3, 2, DateTimeKind.Utc);
                var rows = new List<ActivityItem>
                {
                    new ActivityItem { Id = 21, Title = "含,引号\"和\r\n换行", Utc = date },
                    new ActivityItem { Id = 20, Title = "含,引号\"和\r\n换行", Utc = date }
                };
                Assert.Single(DesktopPageTools.GroupRows(rows));
                DesktopPageTools.Export(path, rows);
                var content = File.ReadAllText(path);
                Assert.Equal(new byte[] { 0xEF, 0xBB, 0xBF }, File.ReadAllBytes(path).Take(3).ToArray());
                Assert.Contains("21,2025-05-01 14:03:02.000", content);
                Assert.Contains("20,2025-05-01 14:03:02.000", content);
                Assert.Contains("\"含,引号\"\"和\r\n换行\"", content);
                Assert.Throws<IOException>(() => DesktopPageTools.Export(path, new List<ActivityItem>()));
                Assert.Equal(content, File.ReadAllText(path));
                Assert.Single(Directory.GetFiles(folder.Path));
            }
        }
    }
}
