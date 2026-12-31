using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Core.Util;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class RuleConflictDetectorTestsWildcard
    {
        private static CustomRegistryRule Rule(string data, params string[] keys) => new CustomRegistryRule
        {
            ValueName = "Theme", Action = RuleAction.LogOnly, ExpectedData = data,
            KeyPatterns = keys?.ToList()
        };

        [Theory]
        [InlineData(@"Example\Profile*", @"Example\Printer", false)]
        [InlineData(@"Example\Profile*", @"example\PROFILE", true)]
        [InlineData(@"Example\Profile?\Theme", @"EXAMPLE\Profile12\Theme", false)]
        [InlineData(@"Example\Profile?\Theme", @"EXAMPLE\Profile1\Theme", true)]
        [InlineData(@"Example\*\Theme", @"Example\One\Two\Theme", true)]
        [InlineData(@"Example\*\Theme", @"Example\One\Other", false)]
        [InlineData(@"Example\A?B", @"Example\A\B", true)]
        [InlineData(@"Example\Folder\*", @"Example\Folder", false)]
        [InlineData(@"设置\颜色\*", @"设置\颜色\深色", true)]
        [InlineData("*.txt", "literal.txtx", false)]
        [InlineData("*", "literal", true)]
        public void SinglePatternChecksTheActualLiteralInEitherOrder(string pattern, string literal, bool expected)
        {
            Assert.Equal(expected, Wildcard.IsMatch(literal, pattern));
            var a = Rule("a", pattern);
            var b = Rule("b", literal);
            b.ValueName = "THEME";
            var detector = new RuleConflictDetector();
            Assert.Equal(expected ? 1 : 0, detector.Detect(new[] { a, b }).Count);
            Assert.Equal(expected ? 1 : 0, detector.Detect(new[] { b, a }).Count);
        }

        [Fact]
        public void TwoPatternsKeepConservativePrefixBehaviorButEmptyKeysNeverMatch()
        {
            var detector = new RuleConflictDetector();
            var a = Rule("a", @"Root\ProfileA*");
            var b = Rule("b", @"Root\ProfileB?");
            var empty = Rule("empty", "", null);
            var missing = Rule("none", null);
            var differentName = Rule("other", "*");
            differentName.ValueName = "Language";
            var conflict = Assert.Single(detector.Detect(new[] { a, b, empty, missing, differentName }));
            Assert.Same(a, conflict.First);
            Assert.Same(b, conflict.Second);
            Assert.Empty(detector.Detect(new[] { Rule("a", @"A\Profile\*"), Rule("b", @"B\Profile\?") }));
        }

        [Fact]
        public void SparseRangesReachEarlierAndLaterRowsWithoutRepeatingPairs()
        {
            var rows = Enumerable.Range(0, 4000).Select(i =>
                Rule((i % 2).ToString(), @"Example\配置\P" + i.ToString("D5") + @"\*")).ToList();
            var first = Rule("other", @"EXAMPLE\配置\P03999\A", @"example\配置\P03999\B");
            var last = Rule("other", @"Example\配置\P00000\*\More", @"Example\配置\P00000\X");
            rows.Insert(0, first);
            rows.Add(last);
            var reports = new RuleConflictDetector().Detect(rows);
            Assert.Equal(2, reports.Count);
            Assert.Same(first, reports[0].First);
            Assert.Same(rows[4000], reports[0].Second);
            Assert.Same(rows[1], reports[1].First);
            Assert.Same(last, reports[1].Second);
        }

        [Fact]
        public void MixedTargetsAndValueGroupsMatchAnExhaustiveReferenceAfterReordering()
        {
            var random = new Random(7812);
            var keys = new[]
            {
                null, "", "*", "?", @"A\*", @"A\X?", @"a\X1", @"A\Z", @"AA\*\End",
                @"A\Child\*", @"a\child\X", @"A\Child\X\End", @"A\*\End", @"B\*", @"B\Leaf",
                @"E\Été\*", @"E\été\Leaf", @"E\K\*", "E\\\u212A\\Leaf", @"根\配置\?", @"根\配置\甲"
            };
            var values = new[] { null, "", "Theme", "THEME", "Language" };
            var rows = Enumerable.Range(0, 72).Select(i =>
            {
                var first = keys[random.Next(keys.Length)];
                var row = Rule((i % 3).ToString(), first, keys[random.Next(keys.Length)], first);
                row.Name = i.ToString();
                row.ValueName = values[random.Next(values.Length)];
                row.Enabled = i % 8 != 0;
                if (i % 5 == 0) row.MatchType = ValueMatchType.Exact;
                if (i % 7 == 0) row.KeyPatterns = null;
                return row;
            }).ToList();

            var detector = new RuleConflictDetector();
            for (int pass = 0; pass < 4; pass++)
            {
                Assert.Equal(ReferencePairs(rows), detector.Detect(rows)
                    .Select(report => report.First.Name + "/" + report.Second.Name));
                rows.Reverse();
                rows[pass].Enabled = !rows[pass].Enabled;
                rows[pass + 1].KeyPatterns = new List<string> { @"B\*", @"a\X1", @"A\*" };
            }
        }

        private static IEnumerable<string> ReferencePairs(IEnumerable<CustomRegistryRule> rows)
        {
            foreach (var group in rows.Where(row => row.Enabled)
                .GroupBy(row => row.ValueName ?? string.Empty, StringComparer.OrdinalIgnoreCase))
            {
                var members = group.ToArray();
                for (int i = 0; i < members.Length; i++)
                for (int j = i + 1; j < members.Length; j++)
                {
                    var a = members[i];
                    var b = members[j];
                    if (a.KeyPatterns == null || b.KeyPatterns == null) continue;
                    if (a.ExpectedData == b.ExpectedData && a.MatchType == b.MatchType && a.Action == b.Action)
                        continue;
                    if (a.KeyPatterns.Any(x => b.KeyPatterns.Any(y => Overlaps(x, y))))
                        yield return a.Name + "/" + b.Name;
                }
            }
        }

        private static bool Overlaps(string a, string b)
        {
            if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
            bool left = Wildcard.HasWildcard(a), right = Wildcard.HasWildcard(b);
            if (!left && !right) return string.Equals(a, b, StringComparison.OrdinalIgnoreCase);
            if (!left || !right) return left ? Wildcard.IsMatch(b, a) : Wildcard.IsMatch(a, b);
            var first = Wildcard.StaticPrefix(a);
            var second = Wildcard.StaticPrefix(b);
            return Wildcard.IsMatch(a, b) || Wildcard.IsMatch(b, a)
                || first.StartsWith(second, StringComparison.OrdinalIgnoreCase)
                || second.StartsWith(first, StringComparison.OrdinalIgnoreCase);
        }
    }
}
