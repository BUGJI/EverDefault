using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using EverDefault.Service.Hosting;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class ServiceRuleChangeTestsConflictPages
    {
        private static readonly DateTime Started = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private static RuleCatalog Dense(int count, int extra = 0)
        {
            var rows = Enumerable.Range(0, count).Select(i => new CustomRegistryRule
            {
                Name = "Rule " + i.ToString("D4") + new string('x', extra),
                Enabled = true, Mode = RuleMode.Manual, Action = RuleAction.LogOnly,
                ValueName = "Theme", ExpectedData = "different-" + i,
                KeyPatterns = new List<string> { @"HKCU\Software\ED-Synthetic-Only\Example" }
            });
            var catalog = new RuleCatalog();
            catalog.Rebuild(rows);
            return catalog;
        }

        [Fact]
        public void DenseCatalogRoundTripsAllRulesAndAffectedIdsWithoutSendingEveryPair()
        {
            const int count = 490;
            var catalog = Dense(count, 48);
            var snapshot = catalog.Read(out var revision);
            var result = snapshot.RuleList(Started, revision, true);
            Assert.Equal(count * (count - 1) / 2, result.ConflictCount);
            Assert.Equal(ConflictPageQuery.PageSize, result.Conflicts.Count);
            // The names and description alone exceed the frame limit, before escaping.
            Assert.True((long)result.Conflicts[0].Length * result.ConflictCount > PipeFraming.MaxFrameLength);
            Assert.Throws<InvalidOperationException>(() => catalog.ReadConflicts(null, Started));

            var response = IpcResponse.Ok(RuleCodec.SerializeObject(result));
            using (var stream = new MemoryStream())
            {
                PipeFraming.Write(stream, PipeFraming.SerializeResponse(response));
                stream.Position = 0;
                var wire = PipeFraming.Deserialize<IpcResponse>(PipeFraming.Read(stream));
                Assert.True(wire.Success);
                var copy = RuleCodec.DeserializeObject<RuleListResult>(wire.Payload);
                Assert.Equal(result.ConflictCount, copy.ConflictCount);
                Assert.Equal(count, copy.Rules.Count);
                Assert.Equal(count, copy.ConflictingRuleIds.Count);
                Assert.True(new HashSet<Guid>(copy.ConflictingRuleIds).SetEquals(copy.Rules.Select(r => r.Id)));
                Assert.Equal(result.Conflicts, copy.Conflicts);
            }
        }

        [Fact]
        public void PreviewAndPagesPreserveOrderAndRefuseToMixServiceVersions()
        {
            var catalog = Dense(30);
            var snapshot = catalog.Read(out var revision);
            var result = snapshot.RuleList(Started, revision, true);
            var all = catalog.ReadConflicts(null, Started);
            var query = new ConflictPageQuery { StartedUtc = Started, RulesRevision = revision, Limit = 53 };
            var list = result.Conflicts.ToList();
            while (list.Count < result.ConflictCount)
            {
                query.Offset = list.Count;
                var next = catalog.ReadConflicts(query, Started);
                Assert.NotEmpty(next);
                list.AddRange(next);
            }
            Assert.Equal(all, list);
            query.Offset = list.Count;
            Assert.Empty(catalog.ReadConflicts(query, Started));
            query.Offset++;
            Assert.Throws<ArgumentOutOfRangeException>(() => catalog.ReadConflicts(query, Started));
            query.Offset = 0;
            Assert.Throws<InvalidOperationException>(() => catalog.ReadConflicts(query, Started.AddSeconds(1)));
            catalog.Rebuild(snapshot.Rules);
            Assert.Throws<InvalidOperationException>(() => catalog.ReadConflicts(query, Started));
        }

        [Fact]
        public void LegacyRuleListsStillExposeTheTrueMessageCount()
        {
            var catalog = Dense(26);
            var snapshot = catalog.Read(out var revision);
            var legacy = snapshot.RuleList(Started, revision, false);
            Assert.True(legacy.ConflictCount > ConflictPageQuery.PageSize);
            Assert.Equal(legacy.ConflictCount, legacy.Conflicts.Count);
            var wire = PipeJson.Deserialize<RuleListQuery>(PipeJson.Serialize(RuleListQuery.Summary));
            var preview = snapshot.RuleList(Started, revision, wire.PreviewConflicts);
            Assert.Equal(ConflictPageQuery.PageSize, preview.Conflicts.Count);
            Assert.Equal(legacy.ConflictCount, preview.ConflictCount);
            Assert.Equal(legacy.ConflictingRuleIds, preview.ConflictingRuleIds);
        }

        [Fact]
        public void LargeNamesAndInvalidRequestsCannotExpandThePreviewOrPage()
        {
            var catalog = Dense(2, 33000);
            var result = catalog.Read(out var revision).RuleList(Started, revision, true);
            Assert.Equal(1, result.ConflictCount);
            Assert.Empty(result.Conflicts);
            Assert.Equal(2, result.ConflictingRuleIds.Count);
            var query = new ConflictPageQuery { StartedUtc = Started, RulesRevision = revision };
            Assert.Single(catalog.ReadConflicts(query, Started));
            query.Limit++;
            Assert.Throws<ArgumentOutOfRangeException>(() => catalog.ReadConflicts(query, Started));
            query.Limit = 0;
            Assert.Throws<ArgumentOutOfRangeException>(() => catalog.ReadConflicts(query, Started));
            query.Limit = 1;
            query.Offset = -1;
            Assert.Throws<ArgumentOutOfRangeException>(() => catalog.ReadConflicts(query, Started));
        }

        [Fact]
        public void SmallCatalogRetainsTheExistingListAndDoesNotExposeMutableState()
        {
            var catalog = Dense(3);
            var result = catalog.Read(out var revision).RuleList(Started, revision, true);
            Assert.Equal(catalog.ReadConflicts(null, Started), result.Conflicts);
            result.Conflicts.Clear();
            result.Rules.Clear();
            result.ConflictingRuleIds.Clear();
            var same = catalog.Current.RuleList(Started, revision, true);
            Assert.Equal(3, same.Conflicts.Count);
            Assert.Equal(3, same.Rules.Count);
            Assert.Equal(3, same.ConflictingRuleIds.Count);
        }

        [Fact]
        public void OversizeEscapedMultibyteEnvelopeReturnsAnErrorInsteadOfClosingThePipe()
        {
            var original = IpcResponse.Ok(new string('图', 350) + "\"\\\"");
            var bytes = Encoding.UTF8.GetByteCount(PipeFraming.Serialize(original));
            Assert.Equal(PipeFraming.Serialize(original), PipeFraming.SerializeResponse(original, bytes));
            var smaller = PipeFraming.SerializeResponse(original, bytes - 1);
            Assert.True(Encoding.UTF8.GetByteCount(smaller) < bytes);
            Assert.False(PipeFraming.Deserialize<IpcResponse>(smaller).Success);
        }
    }
}
