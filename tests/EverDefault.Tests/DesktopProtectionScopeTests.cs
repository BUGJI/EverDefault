using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.App;
using EverDefault.Core.Model;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopProtectionScopeTests
    {
        private static DefaultAppRule App(string path, string file) => new DefaultAppRule
        {
            Name = "Rule " + file, AppName = "Reader", AppPath = path, Extensions = { file }
        };

        [Fact]
        public void SameNameInstallationsHaveSeparateActionsAndSearchablePaths()
        {
            var a = App(@"A\Reader.exe", ".doc");
            var b = App(@"B\Reader.exe", ".docx");
            var noPath = App(null, ".pdf");
            var items = ProtectionBuilder.GroupItems(new[] { a, b, noPath });
            Assert.Equal(3, items.Count);
            var item = Assert.Single(new ProtectionListSearch().Filter(items, @"b\reader", "all"));
            Assert.Same(b, item.DirectEditTarget);
            Assert.Equal(b.Id, Assert.Single(item.RuleIds));
            Assert.Contains(b.AppPath, item.DeletePrompt());
            Assert.DoesNotContain(a.AppPath, item.DeletePrompt());
            Assert.Equal("编辑", item.EditLabel);
        }

        [Fact]
        public void AliasesOfOneInstallationKeepEveryEditChoiceAndExplainBulkDelete()
        {
            var first = App(@"A\Reader.exe", ".doc");
            var second = App(@" a\READER.exe ", ".docx");
            second.AppName = " reader ";
            var item = Assert.Single(ProtectionBuilder.GroupItems(new[] { first, second }));
            Assert.Null(item.DirectEditTarget);
            Assert.Equal(new RuleBase[] { first, second }, item.EditChoices().Select(row => row.Rule));
            Assert.Equal(new[] { first.Id, second.Id }, item.RuleIds);
            Assert.Contains("2 条规则", item.ModuleText);
            Assert.Contains("2 条规则", item.DeletePrompt());
            Assert.Contains("2 条规则", item.DeleteLabel);
            Assert.Contains("2 条规则", item.ToggleHint);
            Assert.Contains(".docx", item.DeletePrompt());
            Assert.Equal(" reader ", second.AppName);
        }

        [Fact]
        public void AppNamesCannotCollideWithFallbackIdsAndAnonymousMapsStayIndependent()
        {
            var named = App(null, ".named");
            var identified = new DefaultAppRule { ProgId = "Reader", Extensions = { ".one" } };
            var alias = new DefaultAppRule { ProgId = "READER", Extensions = { ".two" } };
            var anonymous = new DefaultAppRule { Extensions = { ".x" }, ProgIdMap = { [".x"] = "X" } };
            var other = new DefaultAppRule { Extensions = { ".y" }, ProgIdMap = { [".y"] = "Y" } };
            var items = ProtectionBuilder.GroupItems(new[] { named, identified, alias, anonymous, other });
            Assert.Equal(4, items.Count);
            Assert.Equal(new[] { identified.Id, alias.Id }, items.Single(i => i.PrimaryId == identified.Id).RuleIds);
            Assert.Same(named, items.Single(i => i.PrimaryId == named.Id).DirectEditTarget);
            Assert.Same(anonymous, items.Single(i => i.PrimaryId == anonymous.Id).DirectEditTarget);
            Assert.Same(other, items.Single(i => i.PrimaryId == other.Id).DirectEditTarget);
        }

        [Fact]
        public void RecreatedRuleWithSameIdCannotPassGroupDeleteCheck()
        {
            var first = App(null, ".a");
            var second = App(null, ".b");
            var original = new[] { first, second };
            var replaced = RuleClone.Clone(second);
            replaced.CreatedUtc = second.CreatedUtc.AddMinutes(1);
            Assert.False(ProtectionEdits.StillCurrent(original, new[] { new RuleRow(first), new RuleRow(replaced) }));
        }

        [Fact]
        public void DisabledRulesCannotProlongGroupPauseOrHideActiveRules()
        {
            var now = new DateTime(2025, 1, 1, 10, 0, 0, DateTimeKind.Utc);
            var enabled = App(null, ".doc");
            enabled.PausedUntilUtc = now.AddMinutes(5);
            var disabled = App(null, ".pdf");
            disabled.Enabled = false;
            disabled.PausedUntilUtc = now.AddHours(3);
            var item = Assert.Single(ProtectionBuilder.GroupItems(new[] { enabled, disabled }));
            ProtectionBuilder.ApplyStatus(item, now);
            var status = new ProtectionPauseIndex(new List<ProtectionItem> { item }, now);
            Assert.Equal(1, status.Paused);
            Assert.True(status.Refresh(now.AddMinutes(5)));
            Assert.Equal(1, status.Active);
            Assert.False(item.Paused);
            Assert.Contains("1 / 2", item.StatusShort);
            Assert.True(status.Refresh(now));
            Assert.True(item.Paused);
        }
    }
}
