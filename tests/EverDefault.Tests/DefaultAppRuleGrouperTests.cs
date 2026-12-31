using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DefaultAppRuleGrouperTests
    {
        [Fact]
        public void Upgrade_MergesPerExtensionRulesIntoOneGroup()
        {
            var rules = new List<RuleBase>
            {
                new DefaultAppRule
                {
                    AppName = "VLC",
                    Extensions = new List<string> { ".mp4" },
                    ProgId = "VLC.mp4"
                },
                new DefaultAppRule
                {
                    AppName = "VLC",
                    Extensions = new List<string> { ".mkv" },
                    ProgId = "VLC.mkv"
                }
            };

            var changed = DefaultAppRuleGrouper.Upgrade(rules);

            Assert.True(changed);
            Assert.Single(rules);
            var merged = Assert.IsType<DefaultAppRule>(rules[0]);
            Assert.Null(merged.ProgId);
            Assert.Equal("VLC.mp4", merged.ProgIdMap[".mp4"]);
            Assert.Equal("VLC.mkv", merged.ProgIdMap[".mkv"]);
            Assert.Contains(".mp4", merged.Extensions);
            Assert.Contains(".mkv", merged.Extensions);
            Assert.Contains("→", merged.Name);
        }

        [Fact]
        public void Upgrade_IsIdempotent()
        {
            var rules = new List<RuleBase>
            {
                new DefaultAppRule
                {
                    AppName = "VLC",
                    Extensions = new List<string> { ".mp4" },
                    ProgId = "VLC.mp4"
                },
                new DefaultAppRule
                {
                    AppName = "VLC",
                    Extensions = new List<string> { ".mkv" },
                    ProgId = "VLC.mkv"
                }
            };

            Assert.True(DefaultAppRuleGrouper.Upgrade(rules));
            Assert.False(DefaultAppRuleGrouper.Upgrade(rules));
        }

        [Fact]
        public void Upgrade_SkipsAlreadyGroupedRules()
        {
            var rules = new List<RuleBase>
            {
                new DefaultAppRule
                {
                    AppName = "VLC",
                    Extensions = new List<string> { ".mp4" },
                    ProgIdMap = new Dictionary<string, string> { { ".mp4", "VLC.mp4" } }
                }
            };

            Assert.False(DefaultAppRuleGrouper.Upgrade(rules));
        }

        [Fact]
        public void Upgrade_NullListReturnsFalse()
        {
            Assert.False(DefaultAppRuleGrouper.Upgrade(null));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Upgrade_PreservesSixRulesWith35ExtensionsAndThreeProtocols(bool protocolFirst)
        {
            // A shared ProgId and no map are normal on a modern multi-extension rule.
            var browser = FileRule("Browser", "html");
            var protocols = ProtocolRule();
            var rules = new List<RuleBase> { browser };
            var fileGroups = new[]
            {
                "jpg jpeg png gif bmp tiff tif webp avif",
                "mp4 mkv avi mov wmv m4v webm flv mpg",
                "mp3 wav flac ogg aac m4a wma opus",
                "zip rar 7z tar gz bz2 xz iso"
            };
            foreach (var group in fileGroups)
            {
                rules.Add(new DefaultAppRule
                {
                    AppName = "Viewer" + rules.Count,
                    ProgId = "Viewer.Files" + rules.Count,
                    Extensions = group.Split(' ').Select(ext => "." + ext).ToList()
                });
            }
            rules.Insert(protocolFirst ? 0 : rules.Count, protocols);
            var original = rules.ToArray();

            Assert.False(DefaultAppRuleGrouper.Upgrade(rules));
            Assert.Equal(original, rules);
            Assert.Equal(6, rules.Count);
            Assert.Equal(35, rules.Cast<DefaultAppRule>().Sum(r => r.Extensions.Count));
            Assert.Equal("Browser.html", browser.ProgId);
            Assert.Empty(browser.Protocols);
            Assert.Empty(protocols.Extensions);
            Assert.Equal(new[] { "http", "https", "mailto" }, protocols.Protocols);
            Assert.Equal("Browser.URL", protocols.ProtocolProgId);
        }

        [Fact]
        public void Upgrade_MergesOnlyLegacyFilesWithoutConsumingOtherRows()
        {
            var first = FileRule("Browser", "html");
            var protocols = ProtocolRule();
            var shared = FileRule("Browser", "svg");
            shared.Extensions.Add(".svgz");
            var mixed = FileRule("Browser", "pdf");
            mixed.Protocols.Add("reader");
            mixed.ProtocolProgId = "Reader.URL";
            var second = FileRule("browser", "htm");
            second.Extensions[0] = " HTM ";
            var rules = new List<RuleBase> { first, protocols, shared, mixed, second };

            Assert.True(DefaultAppRuleGrouper.Upgrade(rules));
            Assert.Equal(new RuleBase[] { first, protocols, shared, mixed }, rules);
            Assert.Equal(new[] { ".html", ".htm" }, first.Extensions);
            Assert.Equal("Browser.html", first.ProgIdMap[".html"]);
            Assert.Equal("browser.htm", first.ProgIdMap[".htm"]);
            Assert.Equal(new[] { "http", "https", "mailto" }, protocols.Protocols);
            Assert.Equal(new[] { ".svg", ".svgz" }, shared.Extensions);
            Assert.Equal("reader", Assert.Single(mixed.Protocols));
            Assert.False(DefaultAppRuleGrouper.Upgrade(rules));
        }

        [Fact]
        public void Upgrade_DoesNotReplaceDifferentSettingsWithThoseOfTheFirstRule()
        {
            AssertKeptSeparate(r => r.Enabled = false);
            AssertKeptSeparate(r => r.PausedUntilUtc = new DateTime(2040, 1, 1, 0, 0, 0, DateTimeKind.Utc));
            AssertKeptSeparate(r => r.Mode = RuleMode.Manual);
            AssertKeptSeparate(r => r.IntervalSeconds = 120);
            AssertKeptSeparate(r => r.Action = RuleAction.LogOnly);
            AssertKeptSeparate(r => r.Priority = 1);
            AssertKeptSeparate(r => r.MinOs = OsFamily.Win10);
            AssertKeptSeparate(r => r.MaxOs = OsFamily.Win10);
            AssertKeptSeparate(r => r.ManageOpenWith = false);
            AssertKeptSeparate(r => r.ManageFileAssociation = false);
            AssertKeptSeparate(r => r.AppPath = "Different.exe");
        }

        [Fact]
        public void Upgrade_DoesNotDropIncompleteRowsOrOverlappingTargets()
        {
            AssertKeptSeparate(r => r.ProgId = " ");
            AssertKeptSeparate(r => r.Extensions = null);
            AssertKeptSeparate(r => r.Extensions.Clear());
            AssertKeptSeparate(r => r.Extensions[0] = " ");
            AssertKeptSeparate(r => r.Extensions[0] = ".");
            AssertKeptSeparate(r => r.Extensions[0] = " HTML ");
            AssertKeptSeparate(r => r.Protocols.Add("http"));
            AssertKeptSeparate(r => r.ProtocolProgId = "Browser.URL");
        }

        [Fact]
        public void Upgrade_LeavesOverlapsWithAnotherGroupAloneWhileMergingUnrelatedFiles()
        {
            var first = FileRule("Browser", "html");
            var second = FileRule("Browser", "htm");
            var other = FileRule("Viewer", "html");
            other.Extensions[0] = " HTML ";
            other.ProgIdMap[".html"] = other.ProgId;
            other.ProgId = null;
            var audio = FileRule("Player", "wav");
            var rules = new Collection<RuleBase> { first, audio, second, FileRule("Player", "mp3"), other };

            Assert.True(DefaultAppRuleGrouper.Upgrade(rules));
            Assert.Equal(new RuleBase[] { first, audio, second, other }, rules);
            Assert.Equal("Browser.html", first.ProgId);
            Assert.Equal("Browser.htm", second.ProgId);
            Assert.Equal("Viewer.html", other.ProgIdMap[".html"]);
            Assert.Equal(new[] { ".wav", ".mp3" }, audio.Extensions);
            Assert.False(DefaultAppRuleGrouper.Upgrade(rules));
        }

        [Fact]
        public void Upgrade_DoesNotPartiallyRewriteReadOnlyLists()
        {
            var first = FileRule("Browser", "html");
            var rules = new List<RuleBase> { first, FileRule("Browser", "htm") }.AsReadOnly();
            Assert.False(DefaultAppRuleGrouper.Upgrade(rules));
            Assert.Equal("Browser.html", first.ProgId);
            Assert.Empty(first.ProgIdMap);
        }

        private static void AssertKeptSeparate(Action<DefaultAppRule> configure)
        {
            var first = FileRule("Browser", "html");
            var second = FileRule("Browser", "htm");
            configure(second);
            var rules = new List<RuleBase> { first, second };
            var updated = first.UpdatedUtc;

            Assert.False(DefaultAppRuleGrouper.Upgrade(rules));
            Assert.Equal(new RuleBase[] { first, second }, rules);
            Assert.Equal(updated, first.UpdatedUtc);
            Assert.Equal("Browser.html", first.ProgId);
            Assert.Empty(first.ProgIdMap);
        }

        private static DefaultAppRule FileRule(string app, string ext)
        {
            return new DefaultAppRule
            {
                AppName = app,
                Extensions = new List<string> { "." + ext },
                ProgId = app + "." + ext
            };
        }

        private static DefaultAppRule ProtocolRule()
        {
            return new DefaultAppRule
            {
                AppName = "Browser",
                Protocols = new List<string> { "http", "https", "mailto" },
                ProtocolProgId = "Browser.URL"
            };
        }
    }
}
