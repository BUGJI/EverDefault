using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Persistence;
using EverDefault.Persistence.Json;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class StorageReliabilityBaselineBatchTests : IDisposable
    {
        private readonly TempDirectory _temp = new TempDirectory();
        private string Path => _temp.File("baselines.json");
        private List<BaselineRecord> DiskRows => JsonFile.ReadStrict<List<BaselineRecord>>(Path);
        public void Dispose() => _temp.Dispose();

        private static BaselineRecord Row(Guid id, string data) =>
            new BaselineRecord { RuleId = id, Data = data };

        [Fact]
        public void NestedBatchPreservesInterleavedRowsAndLastReplacementOrder()
        {
            var a = Guid.NewGuid();
            var b = Guid.NewGuid();
            var c = Guid.NewGuid();
            var d = Guid.NewGuid();
            var e = Guid.NewGuid();
            JsonFile.Write(Path, new[] { Row(a, "a1"), Row(b, "b"), Row(c, "c"), Row(a, "a2"), Row(d, "d") });
            var store = new JsonBaselineStore(Path);
            Assert.Equal("b", Assert.Single(store.GetForRule(b)).Data);

            store.BeginBatch();
            store.ReplaceForRule(b, new[] { Row(b, "b1") });
            store.BeginBatch();
            store.DeleteForRules(new[] { d, d, b });
            Assert.Empty(store.GetForRule(b));
            Assert.Empty(store.GetForRule(d));
            store.ReplaceForRule(e, new[] { Row(e, "e1"), Row(e, "e2") });
            var input = Row(d, "b2");
            store.ReplaceForRule(b, new[] { input });
            input.Data = "changed by caller";
            var copy = Assert.Single(store.GetForRule(b));
            Assert.Equal(b, copy.RuleId);
            Assert.Equal("b2", copy.Data);
            copy.Data = "changed after read";
            store.EndBatch();
            Assert.Equal(new[] { "a1", "b", "c", "a2", "d" }, DiskRows.Select(r => r.Data));
            Assert.Equal(new[] { "a1", "a2" }, store.GetForRule(a).Select(r => r.Data));
            Assert.Equal("b2", Assert.Single(store.GetForRule(b)).Data);

            store.EndBatch();
            Assert.Equal(new[] { "a1", "c", "a2", "e1", "e2", "b2" }, DiskRows.Select(r => r.Data));
            Assert.Equal("b2", Assert.Single(store.GetForRule(b)).Data);
            Assert.Empty(store.GetForRule(d));
        }

        [Fact]
        public void MixedEditsMatchSequentialRemoveAndAppend()
        {
            var ids = Enumerable.Range(0, 17).Select(i => new Guid(i, 0, 0, new byte[8])).ToArray();
            var expected = ids.Select(id => Row(id, "old")).ToList();
            JsonFile.Write(Path, expected);
            var store = new JsonBaselineStore(Path);
            var random = new Random(12345);
            store.BeginBatch();
            for (int i = 0; i < 1000; i++)
            {
                var id = ids[random.Next(ids.Length)];
                expected.RemoveAll(r => r.RuleId == id);
                int count = random.Next(5) - 1;
                if (count < 0) store.DeleteForRule(id);
                else
                {
                    var rows = Enumerable.Range(0, count).Select(j => Row(id, i + "-" + j)).ToArray();
                    store.ReplaceForRule(id, rows);
                    expected.AddRange(rows);
                }
                var check = ids[random.Next(ids.Length)];
                Assert.Equal(expected.Where(r => r.RuleId == check).Select(r => r.Data),
                    store.GetForRule(check).Select(r => r.Data));
            }
            store.EndBatch();
            var actual = DiskRows;
            Assert.Equal(expected.Select(r => r.RuleId), actual.Select(r => r.RuleId));
            Assert.Equal(expected.Select(r => r.Data), actual.Select(r => r.Data));
        }

        [Fact]
        public void DeletingMissingRowsDoesNotPublishButExplicitEmptyReplacementDoes()
        {
            var store = new JsonBaselineStore(Path);
            var id = Guid.NewGuid();
            store.Stage(() => store.DeleteForRule(id), (file, rows) => Assert.Null(rows));
            store.BeginBatch();
            store.DeleteForRule(id);
            store.EndBatch();
            Assert.False(File.Exists(Path));

            store.BeginBatch();
            store.ReplaceForRule(id, Array.Empty<BaselineRecord>());
            store.EndBatch();
            Assert.Empty(DiskRows);
        }

        [Fact]
        public void InvalidRowsPreservePendingChangesAndCancelDiscardsAllNestedEdits()
        {
            var id = Guid.NewGuid();
            var store = new JsonBaselineStore(Path);
            store.ReplaceForRule(id, new[] { Row(id, "original") });
            store.BeginBatch();
            store.ReplaceForRule(id, new[] { Row(id, "first") });
            Assert.Throws<ArgumentException>(() => store.ReplaceForRule(id, new[] { Row(id, "partial"), null }));
            Assert.Equal("first", Assert.Single(store.GetForRule(id)).Data);
            store.BeginBatch();
            store.DeleteForRule(id);
            Assert.Empty(store.GetForRule(id));
            store.CancelBatch();
            store.EndBatch();
            Assert.Equal("original", Assert.Single(store.GetForRule(id)).Data);
            Assert.Equal("original", Assert.Single(DiskRows).Data);
        }

        [Fact]
        public void FailedStageDropsPendingRowsAndRetryPublishesOnlyNewEdits()
        {
            var id = Guid.NewGuid();
            var extra = Guid.NewGuid();
            var store = new JsonBaselineStore(Path);
            store.ReplaceForRule(id, new[] { Row(id, "original") });
            Assert.Single(store.GetForRule(id));
            Assert.Throws<IOException>(() => store.Stage(() =>
            {
                store.DeleteForRule(id);
                store.ReplaceForRule(extra, new[] { Row(extra, "failed") });
            }, (file, rows) =>
            {
                Assert.Equal("failed", Assert.Single(rows).Data);
                throw new IOException("simulated publish failure");
            }));
            Assert.Empty(store.GetForRule(extra));
            Assert.Equal("original", Assert.Single(store.GetForRule(id)).Data);

            store.Stage(() => store.ReplaceForRule(id, new[] { Row(id, "retry") }),
                (file, rows) => JsonFile.Write(file, rows));
            Assert.Equal("retry", Assert.Single(store.GetForRule(id)).Data);
            Assert.Equal("retry", Assert.Single(DiskRows).Data);
        }
    }
}
