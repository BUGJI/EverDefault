using System.Collections.Generic;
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
    }
}
