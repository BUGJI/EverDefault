using System;
using System.Collections.Generic;
using System.IO;
using EverDefault.Core.Model;
using EverDefault.Core.Storage;
using EverDefault.Persistence;
using EverDefault.Service.Hosting;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class StorageReliabilityPairTests : IDisposable
    {
        private readonly TempDirectory _temp = new TempDirectory();
        private readonly Guid _id = Guid.NewGuid();
        private string Rules => _temp.File("rules.json");
        private string Baselines => _temp.File("baselines.json");
        private string Marker => Rules + ".pending";
        public void Dispose() => _temp.Dispose();

        private NameSpaceRule Rule(string name) => new NameSpaceRule { Name = name, Id = _id };
        private BaselineRecord Row(string text) => new BaselineRecord { RuleId = _id, Data = text };

        private void Seed()
        {
            new JsonRuleStore(Rules).Upsert(Rule("original"));
            new JsonBaselineStore(Baselines).ReplaceForRule(_id, new[] { Row("original") });
        }

        private RuleFilePair Prepare()
        {
            return RuleFilePair.Prepare(Rules, new List<RuleBase> { Rule("next") },
                Baselines, new List<BaselineRecord> { Row("next") });
        }

        private void AssertState(string expected)
        {
            Assert.Equal(expected, new JsonRuleStore(Rules).Get(_id).Name);
            Assert.Equal(expected, Assert.Single(new JsonBaselineStore(Baselines).GetForRule(_id)).Data);
            Assert.False(File.Exists(Marker));
            Assert.Empty(Directory.GetFiles(_temp.Path, "*.next"));
            Assert.Empty(Directory.GetFiles(_temp.Path, "*.prev"));
        }

        [Theory]
        [InlineData(0, "original")]
        [InlineData(1, "original")]
        [InlineData(2, "next")]
        public void ReopenAfterInterruptedPublishRestoresOneConsistentPair(int writes, string expected)
        {
            Seed();
            var before = File.ReadAllBytes(Rules);
            var pair = Prepare();
            if (writes > 0) pair.PublishRules();
            if (writes > 1) pair.PublishBaselines();
            Assert.True(File.Exists(Marker));

            // Abandon the writer without any in-memory compensation. A new reader
            // has only the intent and on-disk files, just as at process startup.
            RuleFilePair.Recover(Rules, Baselines);
            RuleFilePair.Recover(Rules, Baselines);
            AssertState(expected);
            if (writes < 2) Assert.Equal(before, File.ReadAllBytes(Rules));
        }

        [Fact]
        public void FirstEverSaveRestoresAbsentFilesWhenOnlyOneWasPublished()
        {
            Prepare().PublishRules();
            Assert.True(File.Exists(Rules));
            RuleFilePair.Recover(Rules, Baselines);
            Assert.False(File.Exists(Rules));
            Assert.False(File.Exists(Baselines));
            Assert.False(File.Exists(Marker));
        }

        [Fact]
        public void ExternalEditBlocksRollbackAndPreservesRecoveryMaterial()
        {
            Seed();
            Prepare().PublishRules();
            File.WriteAllText(Rules, "external edit");
            Assert.Throws<InvalidDataException>(() => RuleFilePair.Recover(Rules, Baselines));
            Assert.Equal("external edit", File.ReadAllText(Rules));
            Assert.True(File.Exists(Marker));
            Assert.Single(Directory.GetFiles(_temp.Path, "*.prev"));
        }

        [Fact]
        public void CorruptedPreviousImageNeverReplacesNewRules()
        {
            Seed();
            Prepare().PublishRules();
            File.WriteAllText(Assert.Single(Directory.GetFiles(_temp.Path, "*.prev")), "damaged");
            var published = File.ReadAllBytes(Rules);
            Assert.Throws<InvalidDataException>(() => RuleFilePair.Recover(Rules, Baselines));
            Assert.Equal(published, File.ReadAllBytes(Rules));
            Assert.True(File.Exists(Marker));
        }

        [Fact]
        public void PendingWriteBlocksLaterUnrelatedSaveUntilRecovery()
        {
            Seed();
            Prepare();
            var store = new JsonRuleStore(Rules);
            Assert.Throws<IOException>(() => RuleStoreBatch.Commit(store, new JsonBaselineStore(Baselines),
                () => store.Upsert(Rule("ignored")), () => { }));
            RuleFilePair.Recover(Rules, Baselines);
            AssertState("original");
        }

        [Fact]
        public void LegacyBaselineImplementationCanStillCloseABatchAfterFailure()
        {
            Seed();
            var rules = new JsonRuleStore(Rules);
            var baselines = new LegacyBaselineStore();
            Assert.Throws<InvalidOperationException>(() => RuleStoreBatch.Commit(rules, baselines,
                () => rules.Upsert(Rule("next")), () => throw new InvalidOperationException()));
            Assert.Equal(1, baselines.CloseCount);
            AssertState("original");
        }

        private sealed class LegacyBaselineStore : IBaselineStore
        {
            public int CloseCount { get; private set; }
            public void BeginBatch() { }
            public void EndBatch() => CloseCount++;
            public IReadOnlyList<BaselineRecord> GetForRule(Guid id) => Array.Empty<BaselineRecord>();
            public void ReplaceForRule(Guid id, IEnumerable<BaselineRecord> rows) { }
            public void DeleteForRules(IEnumerable<Guid> ids) { }
        }

        [Fact]
        public void InvalidIntentStopsRecoveryBeforeTouchingEitherFile()
        {
            Seed();
            File.WriteAllText(Marker, "{}");
            var rules = File.ReadAllBytes(Rules);
            var baselines = File.ReadAllBytes(Baselines);
            Assert.Throws<InvalidDataException>(() => RuleFilePair.Recover(Rules, Baselines));
            Assert.Equal(rules, File.ReadAllBytes(Rules));
            Assert.Equal(baselines, File.ReadAllBytes(Baselines));
            Assert.True(File.Exists(Marker));
        }

        [Fact]
        public void RealPairCommitPublishesBothCachesAndBothFiles()
        {
            Seed();
            var rules = new JsonRuleStore(Rules);
            var baselines = new JsonBaselineStore(Baselines);
            Assert.Equal("original", Assert.Single(rules.GetAll()).Name);
            Assert.Equal("original", Assert.Single(baselines.GetForRule(_id)).Data);
            RuleStoreBatch.Commit(rules, baselines,
                () => rules.Upsert(Rule("next")),
                () => baselines.ReplaceForRule(_id, new[] { Row("next") }));
            Assert.Equal("next", Assert.Single(rules.GetAll()).Name);
            Assert.Equal("next", Assert.Single(baselines.GetForRule(_id)).Data);
            AssertState("next");
        }

        [Fact]
        public void LockedSecondDestinationRestoresPublishedFirstFile()
        {
            Seed();
            var rules = new JsonRuleStore(Rules);
            var baselines = new JsonBaselineStore(Baselines);
            using (File.Open(Baselines, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                Assert.ThrowsAny<IOException>(() => RuleStoreBatch.Commit(rules, baselines,
                    () => rules.Upsert(Rule("next")),
                    () => baselines.ReplaceForRule(_id, new[] { Row("next") })));
            }
            Assert.Equal("original", rules.Get(_id).Name);
            Assert.Equal("original", Assert.Single(baselines.GetForRule(_id)).Data);
            AssertState("original");
        }
    }
}
