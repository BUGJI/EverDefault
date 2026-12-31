using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class RuleConflictDetectorTestsIndexed
    {
        private readonly RuleConflictDetector _detector = new RuleConflictDetector();

        private static CustomRegistryRule Custom(string data, params string[] keys) => new CustomRegistryRule
        {
            ValueName = "Theme", ExpectedData = data, Action = RuleAction.LogOnly,
            KeyPatterns = keys.ToList()
        };

        private static DefaultAppRule App(string choice, params string[] extensions) => new DefaultAppRule
        {
            ProgId = choice, Extensions = extensions.ToList()
        };

        [Fact]
        public void DisjointLiteralsWithSameValueNameOnlyReportTheNewOverlap()
        {
            var rows = Enumerable.Range(0, 1600)
                .Select(i => Custom((i % 4).ToString(), @"Example\Row" + i)).ToList();
            Assert.Empty(_detector.Detect(rows));
            var extra = Custom("other", @"example\row12", @"EXAMPLE\ROW12");
            extra.ValueName = "theme";
            rows.Add(extra);
            var conflict = Assert.Single(_detector.Detect(rows));
            Assert.Same(rows[12], conflict.First);
            Assert.Same(extra, conflict.Second);
        }

        [Fact]
        public void MixedPatternsAndRepeatedLiteralsAreComparedOnceInInputOrder()
        {
            var a = Custom("a", @"A\Path", @"B\Path", @"B\Path");
            var b = Custom("b", @"C\*", @"B\Path");
            var c = Custom("A", @"b\PATH", @"a\path");
            var d = Custom("b", @"A\Pa?h");
            var disabled = Custom("d", "*");
            disabled.Enabled = false;
            var rows = new RuleBase[] { a, b, null, c, disabled, d };
            var reports = _detector.Detect(rows);
            Assert.Equal(new[] { "01", "03", "05", "13", "35" }, reports.Select(r =>
                Array.IndexOf(rows, r.First).ToString() + Array.IndexOf(rows, r.Second)));
            Assert.All(reports, r => Assert.Equal("key patterns overlap with different expected states", r.Description));
            Assert.Equal(4, _detector.ConflictingRuleIds(rows).Count);
        }

        [Fact]
        public void LiteralResultsMatchAnExhaustiveScanAcrossChanges()
        {
            var random = new Random(2026);
            var keys = new[] { "Blue", "BLUE", null, "", "Red", "Green", "Yellow" };
            var rows = Enumerable.Range(0, 50).Select(i =>
            {
                var rule = Custom((i % 3).ToString(), keys[random.Next(keys.Length)], keys[random.Next(keys.Length)]);
                rule.ValueName = i % 2 == 0 ? null : "";
                rule.Enabled = i % 7 != 0;
                rule.Name = i.ToString();
                return rule;
            }).ToList();
            for (var pass = 0; pass < 5; pass++)
            {
                var expected = new List<string>();
                for (int i = 0; i < rows.Count; i++)
                    for (int j = i + 1; j < rows.Count; j++)
                    {
                        var a = rows[i];
                        var b = rows[j];
                        if (!a.Enabled || !b.Enabled || a.ExpectedData == b.ExpectedData) continue;
                        if (a.KeyPatterns.Any(k => !string.IsNullOrEmpty(k) &&
                            b.KeyPatterns.Contains(k, StringComparer.OrdinalIgnoreCase)))
                            expected.Add(a.Name + "/" + b.Name);
                    }

                Assert.Equal(expected, _detector.Detect(rows).Select(r => r.First.Name + "/" + r.Second.Name));
                rows.Reverse();
                rows[pass].KeyPatterns.Clear();
                rows[pass + 1].ExpectedData = "changed";
                rows[pass + 2].Enabled = false;
            }
        }

        [Fact]
        public void LargeSharedAppGroupOnlyReportsDisagreeingChoices()
        {
            var rows = Enumerable.Range(0, 5000).Select(i =>
                App(i % 2 == 0 ? " Example " : "example", "png", ".PNG", "jpg", "gif")).ToList();
            Assert.Empty(_detector.Detect(rows));
            rows[0].ProgIdMap[".jpg"] = "Another";
            rows[0].ProgIdMap[".png"] = "Another";
            var reports = _detector.Detect(rows);
            Assert.Equal(rows.Count - 1, reports.Count);
            Assert.Equal(rows.Skip(1), reports.Select(r => r.Second));
            Assert.All(reports, r =>
            {
                Assert.Same(rows[0], r.First);
                Assert.Equal("extensions .png,.jpg map to different ProgIds", r.Description);
            });
        }

        [Fact]
        public void EarlierSharedTargetOrdersReportsEvenWhenItAgrees()
        {
            var a = App("A", "x", "y", "z");
            var b = App("B", "Y");
            var c = App("C", "X", "Z");
            c.ProgIdMap[".x"] = "a";
            var reports = _detector.Detect(new[] { a, b, c });
            Assert.Equal(new RuleBase[] { c, b }, reports.Select(r => r.Second));
            Assert.Equal("extensions .z map to different ProgIds", reports[0].Description);
            Assert.Equal("extensions .y map to different ProgIds", reports[1].Description);
        }

        [Fact]
        public void ExtensionsTakePriorityOverProtocolsAndNeverCompareAcrossKinds()
        {
            var a = App("A", ".txt");
            a.Protocols = new List<string> { "HTTPS:", null, "https", "HTTP", " " };
            a.ProtocolProgId = "First";
            var b = App("B", "txt");
            b.Protocols = new List<string> { "http", "HTTPS", "https:" };
            b.ProtocolProgId = null;
            var c = App("C");
            c.Protocols = new List<string> { ".txt" };
            c.ProtocolProgId = "Other";
            var rows = new[] { a, b, c };
            Assert.Equal("extensions .txt map to different ProgIds",
                Assert.Single(_detector.Detect(rows)).Description);
            b.ProgId = "a";
            Assert.Equal("protocols https,http map to different ProgIds",
                Assert.Single(_detector.Detect(rows)).Description);
            b.ProtocolProgId = " first ";
            Assert.Empty(_detector.Detect(rows));
        }
    }
}
