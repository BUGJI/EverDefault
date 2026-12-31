using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Service.Hosting;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class RuleConflictDetectorTestsDense
    {
        private readonly RuleConflictDetector _detector = new RuleConflictDetector();

        private static CustomRegistryRule Custom(int row, string key, string data) =>
            new CustomRegistryRule
            {
                Name = row.ToString(), KeyPatterns = { key }, ValueName = "Theme",
                Action = RuleAction.LogOnly, Mode = RuleMode.Manual, ExpectedData = data
            };

        [Theory]
        [InlineData(1)]
        [InlineData(2)]
        [InlineData(7)]
        [InlineData(490)]
        public void DenseRowsAgreeWithEveryPairAndSkipEqualOutcomes(int choices)
        {
            var rows = Enumerable.Range(0, 490).Select(i =>
                Custom(i, i % 2 == 0 ? "Key" : "KEY", (i % choices).ToString())).ToArray();
            var reports = _detector.Detect(rows, out var ids);
            int k = 0;
            for (int i = 0; i < rows.Length; i++)
            for (int j = i + 1; j < rows.Length; j++)
            {
                if (i % choices == j % choices) continue;
                var r = reports[k++];
                if (r.First != rows[i] || r.Second != rows[j])
                    throw new InvalidOperationException("Incorrect pair at " + (k - 1));
            }
            Assert.Equal(k, reports.Count);
            Assert.Equal(choices == 1 ? 0 : rows.Length, ids.Count);
            Assert.Throws<ArgumentOutOfRangeException>(() => reports[-1]);
            Assert.Throws<ArgumentOutOfRangeException>(() => reports[k]);
        }

        [Fact]
        public void DenseAndExplicitRowsCanInterleaveWithoutChangingOrder()
        {
            var rows = Enumerable.Range(0, 90).Select(i =>
                Custom(i, new[] { @"A\X", @"B\Y", @"C\Z" }[i % 3], (i % 7).ToString())).ToList();
            rows.Add(Custom(90, @"C\*", "extra"));
            rows[13].Enabled = false;
            rows[16].ExpectedData = null;
            rows[19].ExpectedData = "";
            rows[32].Action = RuleAction.Restore;
            rows[33].MatchType = ValueMatchType.Exact;
            rows[44].Id = rows[8].Id;
            var expected = new List<string>();
            var ids = new HashSet<Guid>();
            for (int i = 0; i < rows.Count; i++)
            for (int j = i + 1; j < rows.Count; j++)
            {
                var a = rows[i];
                var b = rows[j];
                if (!a.Enabled || !b.Enabled || (a.ExpectedData == b.ExpectedData &&
                    a.MatchType == b.MatchType && a.Action == b.Action)) continue;
                if (!EverDefault.Core.Util.Wildcard.IsMatch(a.KeyPatterns[0], b.KeyPatterns[0])) continue;
                expected.Add(i + "/" + j);
                ids.Add(a.Id);
                ids.Add(b.Id);
            }
            var actual = _detector.Detect(rows, out var affected);
            Assert.Equal(expected, actual.Select(r => r.First.Name + "/" + r.Second.Name));
            Assert.Equal(ids.ToArray(), affected.ToArray());
            for (int i = actual.Count - 1; i >= 0; i--)
                Assert.Equal(expected[i], actual[i].First.Name + "/" + actual[i].Second.Name);
        }

        [Theory]
        [InlineData("shared")]
        [InlineData("shared*")]
        public void SharedKeyWithOtherTargetsAndLongRunsOfEqualChoices(string key)
        {
            var random = new Random(91);
            for (int pass = 0; pass < 16; pass++)
            {
                var rows = Enumerable.Range(0, 51).Select(i =>
                    Custom(i, key, pass == 0 ? (i == 50 ? "x" : "y") : random.Next(pass + 1).ToString())).ToList();
                rows[12].KeyPatterns.Add("unrelated*");
                rows[19].KeyPatterns.Add("SHARED");
                var expected = rows.SelectMany((a, i) => rows.Skip(i + 1)
                    .Where(b => a.ExpectedData != b.ExpectedData).Select(b => a.Name + "/" + b.Name));
                var actual = _detector.Detect(rows);
                Assert.Equal(expected, actual.Select(r => r.First.Name + "/" + r.Second.Name));
                Assert.Equal(rows.Count, _detector.ConflictingRuleIds(rows).Count);
            }
        }

        [Fact]
        public void AppGroupsRespectChoiceMapsProtocolsAndExplicitTargetOrder()
        {
            var rows = new List<DefaultAppRule>();
            for (int i = 0; i < 24; i++)
            {
                var file = new DefaultAppRule
                {
                    Name = "file" + i, Extensions = { ".PDF", "pdf" }, Protocols = { " " },
                    ProgId = "unused", ProgIdMap = { [".pdf"] = i % 3 == 0 ? " FIRST " : "second" }
                };
                var mixed = new DefaultAppRule
                {
                    Name = "mixed" + i, Extensions = { ".a", ".b" }, ProgId = "App" + i
                };
                var uri = new DefaultAppRule
                {
                    Name = "uri" + i, Protocols = { "HTTP:", "http" },
                    ProtocolProgId = i % 3 == 0 ? null : (i % 2 == 0 ? " Browser" : "BROWSER")
                };
                rows.AddRange(new[] { file, mixed, uri });
            }

            var actual = _detector.Detect(rows);
            int offset = 0;
            for (int group = 0; group < 3; group++)
            for (int i = 0; i < 24; i++)
            for (int j = i + 1; j < 24; j++)
            {
                if (group != 1 && (i % 3 == 0) == (j % 3 == 0)) continue;
                var report = actual[offset++];
                Assert.Same(rows[3 * i + group], report.First);
                Assert.Same(rows[3 * j + group], report.Second);
                Assert.Equal(new[] { "extensions .pdf", "extensions .a,.b", "protocols http" }[group] +
                    " map to different ProgIds", report.Description);
            }
            Assert.Equal(offset, actual.Count);
        }

        [Fact]
        public void PublishedIndexDoesNotExposeOrFollowMutableInputs()
        {
            var rows = Enumerable.Range(0, 24).Select(i => Custom(i, "same", i.ToString())).ToList();
            rows[1].Id = rows[0].Id;
            var snapshot = new RuleCatalog().Rebuild(rows);
            rows[0].Name = "different";
            rows[1].ExpectedData = "0";
            rows.Clear();
            var reports = snapshot.ConflictReports;
            Assert.Equal(276, snapshot.ConflictCount);
            Assert.Equal(23, snapshot.Conflicting.Count);
            Assert.True(snapshot.IsAmbiguous(reports[0].First.Id));
            Assert.Equal("0", reports[0].First.Name);
            Assert.Equal("1", reports[0].Second.Name);
            reports[0].First.Name = "changed";
            reports[0].Description = "changed";
            Assert.StartsWith("0 <-> 1: key patterns", snapshot.ConflictReports[0].ToString());
        }
    }
}
