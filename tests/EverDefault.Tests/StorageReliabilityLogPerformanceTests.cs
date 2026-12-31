using System;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using EverDefault.Core.Model;
using EverDefault.Persistence;
using Xunit;

namespace EverDefault.Tests
{
    // Keep the expansion-boundary fixture separate from other large-file tests.
    [CollectionDefinition("Log boundaries", DisableParallelization = true)]
    public sealed class LogBoundaryCollection { }

    [Collection("Log boundaries")]
    public sealed class StorageReliabilityLogPerformanceTests : IDisposable
    {
        private readonly TempDirectory _temp = new TempDirectory();
        private string LogPath => _temp.File("events.jsonl");
        public void Dispose() => _temp.Dispose();

        [Fact]
        public void CorruptLegacyStringCannotJoinAcrossDecoderChunks()
        {
            var bytes = Encoding.UTF8.GetBytes("[{\"Id\":1},{\"Id\":2,\"Message\":\"prefix")
                .Concat(new byte[] { 0xff })
                .Concat(Encoding.UTF8.GetBytes(new string('x', 8192) + "\"}]")).ToArray();
            File.WriteAllBytes(LogPath, bytes);
            var store = new JsonChangeLogStore(LogPath);
            Assert.Equal(1, Assert.Single(store.Query()).Id);
            var original = Assert.Single(Directory.GetFiles(_temp.Path, "*.recovery-*"));
            Assert.Equal(bytes, File.ReadAllBytes(original));
            Assert.Equal(1, Assert.Single(new JsonChangeLogStore(LogPath).Query()).Id);
        }

        [Fact]
        public void ExpandedLegacyLineCannotMakeTheReplacementUnreadable()
        {
            // The legacy parser accepts raw control characters inside strings.
            // Writing each as a six-character escape crosses the 16 Mi character cap.
            const int length = 16 * 1024 * 1024 / 6;
            using (var writer = new StreamWriter(LogPath))
            {
                writer.Write("{\"Id\":1}\n{\"Id\":2,\"Message\":\"");
                var chunk = new string('\u0001', 4096);
                for (int i = 0; i < length / chunk.Length; i++) writer.Write(chunk);
                writer.Write(chunk.Substring(0, length % chunk.Length));
                writer.Write("\"}\n");
            }
            var before = new FileInfo(LogPath).Length;
            var store = new JsonChangeLogStore(LogPath);
            Assert.Equal(length, Assert.Single(store.Query(1)).Message.Length);
            Assert.Throws<InvalidDataException>(() => store.Trim(1));
            Assert.Equal(before, new FileInfo(LogPath).Length);
            Assert.Equal(2, store.Count);
            Assert.Single(Directory.GetFiles(_temp.Path));
            store.Trim(0);
            Assert.Empty(store.Query());
        }

        [Fact]
        public void IndependentLineReadersRejectExtraRootsAndKeepLaterRecords()
        {
            const string source = "{\"Id\":1}\r\n{\"Id\":2} {\"Id\":9}\n{\"Id\":3,\"Message\":\"ok\"}";
            File.WriteAllText(LogPath, source);
            var store = new JsonChangeLogStore(LogPath);
            Assert.Equal(new long[] { 1, 3 }, store.QueryAfter(0, 9).Select(e => e.Id));
            store.Trim(1);
            Assert.Equal(source, File.ReadAllText(Assert.Single(Directory.GetFiles(_temp.Path, "*.recovery-*"))));
            Assert.Equal("ok", Assert.Single(store.Query()).Message);
        }

        [Fact]
        public void ReusedBuffersHandleExistingTailsEncodingFailureAndShorterLines()
        {
            File.WriteAllText(LogPath, "{\"Id\":1}");
            var store = new JsonChangeLogStore(LogPath);
            var large = new string('测', 2500) + "\r\n\"";
            var row = new ChangeLogEntry { Utc = new DateTime(2025, 4, 3), Message = large };
            try
            {
                store.Append(row);
                Assert.Equal(DateTimeKind.Utc, row.Utc.Kind);
                Assert.Throws<EncoderFallbackException>(() =>
                    store.Append(new ChangeLogEntry { Message = "invalid \ud800" }));
                store.Append(new ChangeLogEntry { Message = "end" });
            }
            finally { store.Flush(); }
            Assert.Equal(3, File.ReadLines(LogPath).Count());
            var reopened = new JsonChangeLogStore(LogPath);
            Assert.Equal(new[] { large, "end" }, reopened.QueryAfter(1, 2).Select(e => e.Message));
            Assert.Equal(3, reopened.LastId);
            Assert.Empty(reopened.QueryAfter(3, 1));
        }

        [Fact]
        public void RuleQueriesAndCutoffTrackOutOfOrderTimeTrimAndClear()
        {
            var store = new JsonChangeLogStore(LogPath);
            var key = Guid.NewGuid();
            var now = new DateTime(2026, 2, 3, 0, 0, 0, DateTimeKind.Utc);
            try
            {
                Assert.Empty(store.Query(1, key));
                store.Append(new ChangeLogEntry { RuleId = key, Utc = now });
                store.Append(new ChangeLogEntry { RuleId = key, Utc = now.AddDays(-2) });
                store.Append(new ChangeLogEntry { Utc = now.AddDays(2) });
                store.Append(new ChangeLogEntry { RuleId = key, Utc = now.AddDays(-1) });
                var selected = store.Query(int.MaxValue, key);
                Assert.Equal(new long[] { 4, 2, 1 }, selected.Select(e => e.Id));
                selected[0].Id = 77;
                Assert.Equal(4, Assert.Single(store.Query(1, key)).Id);
                Assert.Equal(1, store.Maintenance(now.AddDays(-1), 0));
                Assert.Equal(new long[] { 4, 1 }, store.Query(5, key).Select(e => e.Id));
                Assert.Equal(0, store.Maintenance(now.AddDays(-1), 3));
                Assert.Equal(1, store.Maintenance(now.AddDays(-1), 2));
                Assert.Equal(4, Assert.Single(store.Query(5, key)).Id);
                store.Trim(1);
                Assert.Equal(4, Assert.Single(store.Query(5, key)).Id);
                store.Clear();
                Assert.Empty(store.Query(5, key));
                store.Append(new ChangeLogEntry { RuleId = key, Utc = now.AddDays(-5) });
                Assert.Equal(1, Assert.Single(store.Query(5, key)).Id);
                Assert.Equal(1, store.Maintenance(now, 10));
                Assert.Empty(store.Query(5, key));
            }
            finally { store.Flush(); }
        }

        [Fact]
        public void RepeatedCompactionKeepsOnlyLiveRowsAndPreservesSnapshotsOnRestart()
        {
            var key = Guid.NewGuid();
            File.WriteAllLines(LogPath, Enumerable.Range(1, 10256)
                .Select(i => "{\"Id\":" + i + ",\"RuleId\":\"" + key + "\"}"));
            var store = new JsonChangeLogStore(LogPath);
            Assert.Equal(10256, store.Query(int.MaxValue, key).Count);
            var item = new ChangeLogEntry { RuleId = key, Message = "kept" };
            try
            {
                store.Append(item);
                Assert.Single(store.Query(1, key)).Message = "changed";
                item.Message = "later";
                for (int i = 0; i < 257; i++) store.Append(item);
            }
            finally { store.Flush(); }
            Assert.Equal(10000, store.Query(int.MaxValue, key).Count);
            var replay = new JsonChangeLogStore(LogPath);
            Assert.Equal(10000, replay.Count);
            Assert.Equal(10514, replay.LastId);
            Assert.Equal(515, Assert.Single(replay.QueryAfter(0, 1)).Id);
            Assert.Equal("kept", Assert.Single(replay.QueryAfter(10256, 1)).Message);
            Assert.Equal("later", Assert.Single(replay.Query(1, key)).Message);
        }

        [Fact]
        public void ConcurrentWritersAndFilteredReadersKeepOneDurableRowPerAppend()
        {
            var store = new JsonChangeLogStore(LogPath);
            var ids = Enumerable.Range(0, 4).Select(i => Guid.NewGuid()).ToArray();
            int notifications = 0;
            store.Appended += row => Interlocked.Increment(ref notifications);
            try
            {
                Parallel.ForEach(ids, id =>
                {
                    for (int i = 0; i < 32; i++)
                    {
                        store.Append(new ChangeLogEntry { RuleId = id, Message = i.ToString() });
                        Assert.Equal(i.ToString(), Assert.Single(store.Query(1, id)).Message);
                    }
                });
            }
            finally { store.Flush(); }
            var replay = new JsonChangeLogStore(LogPath);
            Assert.Equal(128, notifications);
            Assert.Equal(Enumerable.Range(1, 128).Select(i => (long)i), replay.QueryAfter(0, 128).Select(e => e.Id));
            foreach (var id in ids)
                Assert.Equal(Enumerable.Range(0, 32).Reverse().Select(i => i.ToString()),
                    replay.Query(50, id).Select(e => e.Message));
        }
    }
}
