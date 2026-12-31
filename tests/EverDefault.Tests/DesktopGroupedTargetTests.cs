using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.App;
using EverDefault.App.Services;
using EverDefault.Core.Model;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopGroupedTargetTests
    {
        [Fact]
        public void PreviewKeepsTheFirstFiveDistinctExtensionsAcrossRuleBoundaries()
        {
            var first = new DefaultAppRule
            {
                AppName = " Viewer.exe ", AppPath = null,
                Extensions = { " TXT ", ".txt", " .PNG ", null, "doc", "jpg", "JPG" },
                Protocols = { "MAILTO:", "http" }
            };
            var second = new DefaultAppRule
            {
                AppName = "viewer.EXE", AppPath = null,
                Extensions = { ".png", " MP4 ", "bmp", "doc" },
                Protocols = { "https:", null, " http " }
            };

            var item = Assert.Single(ProtectionBuilder.BuildItems(new[] { first, second }));
            Assert.Equal("Viewer", item.Title);
            Assert.Equal("打开 网页链接 和 .txt、.png、.doc、.jpg、.mp4 等 6 项", item.Subtitle);
            Assert.Equal(first.Id, item.PrimaryId);
            Assert.Equal(new RuleBase[] { first, second }, item.Rules);
            Assert.False(item.HasIcon);
            Assert.Equal(" TXT ", first.Extensions[0]);
        }

        [Fact]
        public void FiveDistinctExtensionsNeedNoCountAndNamesAreScopedToTheApplication()
        {
            var files = new List<string> { " c ", ".b", ".A", "d", "e", "a", ".E" };
            var groups = ProtectionBuilder.BuildItems(new[]
            {
                new DefaultAppRule { AppName = "Alpha", Extensions = files, Protocols = null },
                new DefaultAppRule { AppName = "Beta", Extensions = files, Protocols = null }
            });
            Assert.Equal(new[] { "Alpha", "Beta" }, groups.Select(group => group.Title));
            Assert.All(groups, group => Assert.Equal("打开 .c、.b、.a、.d、.e", group.Subtitle));
        }

        [Theory]
        [InlineData(null, "未指定保护范围")]
        [InlineData("  , :, ::", "未指定保护范围")]
        [InlineData("Test:, TEST ,test::", "打开 test 链接")]
        [InlineData("Test:, other ,TEST", "打开 2 个链接类型")]
        [InlineData("Mailto:,custom", "打开 邮件链接")]
        [InlineData("Mailto:,HTTPS:,http", "打开 网页链接")]
        public void ProtocolLabelsRetainTheirPriorityAndFallbacks(string csv, string expected)
        {
            var app = new DefaultAppRule { Extensions = null, Protocols = csv?.Split(',').ToList() };
            Assert.Equal(expected, Assert.Single(ProtectionBuilder.BuildItems(new[] { app })).Subtitle);
        }

        [Fact]
        public void FactoryNormalizesOnePassEnumerablesAndKeepsFirstOccurrenceOrder()
        {
            var files = new[] { null, " Z ", ".z", "a", "", ".B", "b" };
            var links = new[] { " Z: ", "::", "A", " z ", null, "B ::", "b" };
            Assert.Equal(new[] { ".z", ".a", ".b" }, DefaultAppRuleFactory.NormalizeExtensions(files.Select(x => x)));
            Assert.Equal(new[] { "z", "a", "b" }, DefaultAppRuleFactory.NormalizeProtocols(links.Select(x => x)));
            Assert.Empty(DefaultAppRuleFactory.NormalizeExtensions(null));
            Assert.Empty(DefaultAppRuleFactory.NormalizeProtocols(null));
        }

        [Fact]
        public void RuleNamesKeepIndependentTargetKindsAndCaseSensitiveCustomKeys()
        {
            Assert.Equal("url 等 3 项 → Example", RuleNaming.ForDefaultApp(
                new[] { " URL ", null, "url" }, null, " Example ", new[] { "URL", "url", "extra" }));
            Assert.Equal("http: 默认程序", RuleNaming.ForDefaultApp(null, null, null, new[] { "HTTP:", "http:" }));
            Assert.Equal("锁定默认程序 App.File", RuleNaming.ForDefaultApp(null, " App.File "));
            Assert.Equal("默认应用规则", RuleNaming.ForDefaultApp(new[] { null, " " }, null));
            Assert.Equal(@"Entry\Value 等 2 项", RuleNaming.ForCustom(
                new[] { @"Root\Entry", @" Root\Entry ", @"Root\entry" }, " Value "));
            Assert.Equal("自定义注册表规则", RuleNaming.ForCustom(null, null));
        }

        [Fact]
        public void TenThousandUniqueTargetsAndRepeatedAliasesKeepEveryCountAndPosition()
        {
            var keys = Enumerable.Range(0, 10000).Select(i => "f" + i).ToArray();
            var raw = keys.Concat(keys.Reverse().Select(key => " " + key.ToUpperInvariant() + " ")).ToList();
            var files = DefaultAppRuleFactory.NormalizeExtensions(raw);
            var protocols = DefaultAppRuleFactory.NormalizeProtocols(raw);
            Assert.Equal(keys.Select(key => "." + key), files);
            Assert.Equal(keys, protocols);
            var rule = new DefaultAppRule { AppName = "Example", AppPath = null, Extensions = raw, Protocols = raw };
            var item = Assert.Single(ProtectionBuilder.BuildItems(new[] { rule }));
            Assert.Equal("打开 10000 个链接类型 和 .f0、.f1、.f2、.f3、.f4 等 10000 项", item.Subtitle);
            Assert.Equal("f0 等 20000 项 → Example", RuleNaming.Suggest(rule));
        }
    }
}
