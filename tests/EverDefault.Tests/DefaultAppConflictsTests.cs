using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DefaultAppConflictsTests
    {
        private sealed class ExpectedPair
        {
            public int First;
            public int Second;
            public string Description;
        }

        private sealed class RuleDetails
        {
            public readonly List<string> Extensions = new List<string>();
            public readonly Dictionary<string, string> ExtensionChoices =
                new Dictionary<string, string>(StringComparer.Ordinal);
            public readonly List<string> Protocols = new List<string>();
            public readonly HashSet<string> ProtocolKeys = new HashSet<string>(StringComparer.Ordinal);
            public readonly HashSet<int> TargetOrders = new HashSet<int>();
            public string ProtocolChoice;
        }

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(3)]
        [InlineData(4)]
        [InlineData(5)]
        public void RandomSmallRuleSetsMatchNaivePairScan(int seed)
        {
            var random = new Random(seed * 7919);
            for (int pass = 0; pass < 120; pass++)
                AssertMatchesReference(RandomRules(random, random.Next(2, 9), false));
        }

        [Theory]
        [InlineData(11)]
        [InlineData(12)]
        public void LargeSharedGroupsMatchNaivePairScan(int seed)
        {
            var random = new Random(seed * 104729);
            for (int pass = 0; pass < 12; pass++)
                AssertMatchesReference(RandomRules(random, random.Next(18, 26), true));
        }

        [Fact]
        public void GroupedSharedTargetsAreDeduplicatedAndOrderedLikeExplicitPairs()
        {
            var rows = new List<DefaultAppRule>();
            for (int i = 0; i < 40; i++)
            {
                var rule = new DefaultAppRule
                {
                    Name = i.ToString(),
                    Extensions = new List<string> { ".PDF", "pdf" },
                    ProgId = i % 2 == 0 ? " Viewer " : "other"
                };
                if (i == 17) rule.ProgIdMap[".pdf"] = "  VIEWER ";
                if (i == 23) rule.Enabled = false;
                if (i == 29) rule.Protocols.Add("http");
                if (i == 29) rule.ProtocolProgId = "Browser";
                rows.Add(rule);
            }

            AssertMatchesReference(rows);
        }

        [Fact]
        public void SharedTargetWithSharedProtocolSpellingStillOrdersPairsByOriginalScan()
        {
            var rows = new List<DefaultAppRule>
            {
                new DefaultAppRule { Name = "0", Extensions = new List<string> { ".a" }, ProgId = "A" },
                new DefaultAppRule { Name = "1", Protocols = new List<string> { ".a" }, ProtocolProgId = "P" },
                new DefaultAppRule { Name = "2", Extensions = new List<string> { ".a" }, Protocols = new List<string> { ".a" }, ProgId = "B", ProtocolProgId = "Q" },
                new DefaultAppRule { Name = "3", Extensions = new List<string> { ".b" }, Protocols = new List<string> { ".a", "http" }, ProgId = "C", ProtocolProgId = "P" }
            };

            AssertMatchesReference(rows);
        }

        private static void AssertMatchesReference(IList<DefaultAppRule> rows)
        {
            rows = rows.Where(rule => rule != null && rule.Enabled).ToList();
            var expected = Reference(rows, out var expectedIds);
            var detector = new RuleConflictDetector();
            var actual = detector.Detect(rows, out var affected);

            Assert.Equal(expected.Count, actual.Count);
            for (int i = 0; i < expected.Count; i++)
            {
                Assert.Same(rows[expected[i].First], actual[i].First);
                Assert.Same(rows[expected[i].Second], actual[i].Second);
                Assert.Equal(expected[i].Description, actual[i].Description);
            }
            Assert.Equal(expectedIds.OrderBy(id => id), affected.OrderBy(id => id));
        }

        private static List<ExpectedPair> Reference(IList<DefaultAppRule> rules, out HashSet<Guid> affected)
        {
            var extensionOrders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            var protocolOrders = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rules.Count; i++)
            {
                var rule = rules[i];
                if (rule.Extensions != null)
                {
                    foreach (var raw in rule.Extensions)
                    {
                        var key = DefaultAppRule.NormalizeExtension(raw);
                        if (key == null || extensionOrders.ContainsKey(key)) continue;
                        extensionOrders.Add(key, protocolOrders.TryGetValue(key, out var other)
                            ? other : extensionOrders.Count + protocolOrders.Count);
                    }
                }
                if (rule.Protocols == null) continue;
                foreach (var raw in rule.Protocols)
                {
                    var key = DefaultAppRule.NormalizeProtocol(raw);
                    if (key == null || protocolOrders.ContainsKey(key)) continue;
                    protocolOrders.Add(key, extensionOrders.TryGetValue(key, out var other)
                        ? other : extensionOrders.Count + protocolOrders.Count);
                }
            }

            var details = rules.Select(rule => Describe(rule, extensionOrders, protocolOrders)).ToArray();
            var ordered = new List<Tuple<int, long, ExpectedPair>>();
            for (int i = 0; i < rules.Count; i++)
            {
                for (int j = i + 1; j < rules.Count; j++)
                {
                    var a = details[i];
                    var b = details[j];
                    int order = int.MaxValue;
                    var different = new List<string>();
                    foreach (var extension in a.Extensions)
                    {
                        var targetOrder = extensionOrders[extension];
                        if (b.TargetOrders.Contains(targetOrder))
                            order = Math.Min(order, targetOrder);
                        if (b.ExtensionChoices.TryGetValue(extension, out var other) &&
                            !StringComparer.OrdinalIgnoreCase.Equals(a.ExtensionChoices[extension], other))
                            different.Add(extension);
                    }

                    bool byExtension = different.Count > 0;
                    foreach (var protocol in a.Protocols)
                    {
                        var targetOrder = protocolOrders[protocol];
                        if (b.TargetOrders.Contains(targetOrder))
                            order = Math.Min(order, targetOrder);
                        if (!byExtension && b.ProtocolKeys.Contains(protocol) &&
                            !StringComparer.OrdinalIgnoreCase.Equals(a.ProtocolChoice, b.ProtocolChoice))
                            different.Add(protocol);
                    }

                    if (different.Count == 0) continue;
                    var pair = new ExpectedPair
                    {
                        First = i,
                        Second = j,
                        Description = (byExtension ? "extensions " : "protocols ") +
                            string.Join(",", different) + " map to different ProgIds"
                    };
                    long pairKey = ((long)i << 32) | (uint)j;
                    ordered.Add(Tuple.Create(order, pairKey, pair));
                }
            }

            ordered.Sort((left, right) =>
            {
                int comparison = left.Item1.CompareTo(right.Item1);
                return comparison != 0 ? comparison : left.Item2.CompareTo(right.Item2);
            });
            affected = new HashSet<Guid>();
            var result = new List<ExpectedPair>();
            foreach (var item in ordered)
            {
                result.Add(item.Item3);
                affected.Add(rules[item.Item3.First].Id);
                affected.Add(rules[item.Item3.Second].Id);
            }
            return result;
        }

        private static RuleDetails Describe(DefaultAppRule rule,
            Dictionary<string, int> extensionOrders, Dictionary<string, int> protocolOrders)
        {
            var details = new RuleDetails();
            if (rule.Extensions != null)
            {
                foreach (var raw in rule.Extensions)
                {
                    var key = DefaultAppRule.NormalizeExtension(raw);
                    if (key == null || details.ExtensionChoices.ContainsKey(key)) continue;
                    details.Extensions.Add(key);
                    details.ExtensionChoices.Add(key, rule.ResolveProgId(key) ?? string.Empty);
                    details.TargetOrders.Add(extensionOrders[key]);
                }
            }

            details.ProtocolChoice = rule.ResolveProtocolProgId() ?? string.Empty;
            if (rule.Protocols != null)
            {
                foreach (var raw in rule.Protocols)
                {
                    var key = DefaultAppRule.NormalizeProtocol(raw);
                    if (key == null || !details.ProtocolKeys.Add(key)) continue;
                    details.Protocols.Add(key);
                    details.TargetOrders.Add(protocolOrders[key]);
                }
            }
            return details;
        }

        private static List<DefaultAppRule> RandomRules(Random random, int count, bool dense)
        {
            var rawExtensions = dense
                ? new[] { ".a", "A", " a ", ".b", ".B", ".c", null, " " }
                : new[] { ".a", "A", ".b", "b", ".pdf", ".PDF", ".c", ".d", null, " ", ".a " };
            var protocolNames = dense
                ? new[] { "http", "HTTP:", "https", "mailto", ".a" }
                : new[] { "http", "HTTP:", "https", "https:", "mailto", "MAILTO:", ".a", ".b", null, " ", "sms" };
            var choices = new[] { null, "", " ", "A", "a", "B", " B ", "Viewer" };
            var mapKeys = new[] { ".a", ".b", ".pdf", ".c" };

            var rules = new List<DefaultAppRule>();
            for (int i = 0; i < count; i++)
            {
                var rule = new DefaultAppRule { Name = i.ToString() };
                int extensions = dense ? random.Next(1, 4) : random.Next(0, 5);
                for (int e = 0; e < extensions; e++)
                    rule.Extensions.Add(rawExtensions[random.Next(rawExtensions.Length)]);
                rule.ProgId = choices[random.Next(choices.Length)];

                int protocolCount = dense ? random.Next(0, 3) : random.Next(0, 4);
                for (int p = 0; p < protocolCount; p++)
                    rule.Protocols.Add(protocolNames[random.Next(protocolNames.Length)]);
                rule.ProtocolProgId = choices[random.Next(choices.Length)];

                int mapCount = dense ? random.Next(0, 2) : random.Next(0, 3);
                for (int m = 0; m < mapCount; m++)
                {
                    var key = mapKeys[random.Next(mapKeys.Length)];
                    rule.ProgIdMap[key] = choices[random.Next(choices.Length)];
                }
                rules.Add(rule);
            }
            return rules;
        }
    }
}
