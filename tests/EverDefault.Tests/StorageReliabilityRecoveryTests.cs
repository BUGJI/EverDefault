using System;
using System.IO;
using System.Linq;
using System.Text;
using EverDefault.Core.Model;
using EverDefault.Persistence;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class StorageReliabilityRecoveryTests : IDisposable
    {
        private readonly TempDirectory _temp = new TempDirectory();
        private string LogPath => _temp.File("activity.json");
        private string[] Originals => Directory.GetFiles(_temp.Path, "activity.json.recovery-*");

        public void Dispose() => _temp.Dispose();

        [Fact]
        public void TruncatedLegacyArrayRecoversCompleteRowsAndKeepsExactSource()
        {
            var source = Encoding.UTF8.GetBytes(
                "[\r\n{\"Id\":10,\"Message\":\"完整\"},\r\n{\"Id\":11,\"Message\":\"cut");
            File.WriteAllBytes(LogPath, source);
            var log = new JsonChangeLogStore(LogPath);
            Assert.Equal("完整", Assert.Single(log.Query()).Message);
            Assert.Equal(source, File.ReadAllBytes(Assert.Single(Originals)));
            log.Append(new ChangeLogEntry { Message = "next" });
            log.Flush();
            Assert.Equal(new long[] { 10, 11 },
                new JsonChangeLogStore(LogPath).QueryAfter(0, 5).Select(row => row.Id));
        }

        [Fact]
        public void InvalidLegacyStringDoesNotBecomeAnApparentlySuccessfulTranscode()
        {
            var original = Encoding.UTF8.GetBytes("[{\"Id\":1},{\"Id\":2,\"Message\":\"")
                .Concat(new byte[] { 0xff })
                .Concat(Encoding.UTF8.GetBytes("\"}]")).ToArray();
            File.WriteAllBytes(LogPath, original);
            var log = new JsonChangeLogStore(LogPath);
            Assert.Equal(1, Assert.Single(log.Query()).Id);
            Assert.Equal(original, File.ReadAllBytes(Assert.Single(Originals)));
        }

        [Fact]
        public void LegacyArrayFollowedByJsonLinesMigratesBothFormats()
        {
            File.WriteAllText(LogPath, "[{\"Id\":3},null]\n{\"Id\":4}\n{\"Id\":5}", Encoding.Unicode);
            var log = new JsonChangeLogStore(LogPath);
            Assert.Equal(3, log.Count);
            Assert.Equal(new long[] { 3, 4, 5 },
                new JsonChangeLogStore(LogPath).QueryAfter(0, 5).Select(row => row.Id));
            Assert.Empty(Originals);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void BadByteIsIsolatedAndOriginalSurvivesFirstRewrite(bool withBom)
        {
            var original = new UTF8Encoding(withBom).GetPreamble()
                .Concat(Encoding.UTF8.GetBytes("{\"Id\":1}\r\n{\"Id\":2,\"Message\":\""))
                .Concat(new byte[] { 0xff })
                .Concat(Encoding.UTF8.GetBytes("\"}\r\n{\"Id\":3}")).ToArray();
            File.WriteAllBytes(LogPath, original);
            var log = new JsonChangeLogStore(LogPath);
            Assert.Equal(new long[] { 1, 3 }, log.QueryAfter(0, 4).Select(row => row.Id));
            Assert.Empty(Originals);
            log.Trim(1);
            Assert.Equal(original, File.ReadAllBytes(Assert.Single(Originals)));
            Assert.Equal(3, Assert.Single(new JsonChangeLogStore(LogPath).Query()).Id);
            log.Trim(0);
            Assert.Single(Originals);
        }

        [Fact]
        public void FailedRecoveryCanRetryWithoutPublishingOrDeletingAnything()
        {
            const string original = "{\"Id\":1}\n{\"Id\":\n{\"Id\":2}\n";
            File.WriteAllText(LogPath, original);
            var log = new JsonChangeLogStore(LogPath);
            Assert.Equal(2, log.Count);
            using (File.Open(LogPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var error = Record.Exception(() => log.Trim(1));
                Assert.True(error is IOException || error is UnauthorizedAccessException);
            }
            Assert.Equal(2, log.Count);
            Assert.Equal(original, File.ReadAllText(LogPath));
            Assert.Empty(Originals);
            Assert.Empty(Directory.GetFiles(_temp.Path, "*.tmp"));
            log.Trim(1);
            Assert.Equal(original, File.ReadAllText(Assert.Single(Originals)));
            Assert.Equal(2, Assert.Single(log.Query()).Id);
        }

        [Fact]
        public void OverlongUnterminatedRecordDoesNotSwallowFollowingLines()
        {
            using (var writer = new StreamWriter(LogPath))
            {
                writer.Write("{\"Id\":1}\r{\"Id\":2,\"Message\":\"");
                string chunk = new string('x', 8192);
                for (int i = 0; i < 2049; i++) writer.Write(chunk);
                writer.Write("\r\n{\"Id\":3}");
            }
            long length = new FileInfo(LogPath).Length;
            var log = new JsonChangeLogStore(LogPath);
            Assert.Equal(new long[] { 1, 3 }, log.QueryAfter(0, 5).Select(row => row.Id));
            Assert.Equal(length, new FileInfo(LogPath).Length);
            log.Trim(1);
            Assert.Equal(length, new FileInfo(Assert.Single(Originals)).Length);
        }

        [Fact]
        public void LargeOutOfOrderHistoryKeepsNewestIdsAndArchivesBeforeCompaction()
        {
            File.WriteAllLines(LogPath, Enumerable.Range(1, 21000).Reverse().Select(i => "{\"Id\":" + i + "}"));
            var log = new JsonChangeLogStore(LogPath);
            Assert.Equal(10256, log.Count);
            Assert.Equal(21000, log.LastId);
            Assert.Equal(21000, File.ReadLines(LogPath).Count());
            Assert.Empty(Originals);
            log.Append(new ChangeLogEntry { Message = "after replay" });
            log.Flush();
            Assert.Equal(21000, File.ReadLines(Assert.Single(Originals)).Count());
            var reopened = new JsonChangeLogStore(LogPath);
            Assert.Equal(10000, reopened.Count);
            Assert.Equal(21001, reopened.LastId);
        }

        [Fact]
        public void EncodingFailureDoesNotPublishAnEntryOrConsumeAnId()
        {
            var log = new JsonChangeLogStore(LogPath);
            var invalid = new ChangeLogEntry { Message = "invalid \ud800" };
            Assert.Throws<EncoderFallbackException>(() => log.Append(invalid));
            Assert.Equal(0, log.Count);
            Assert.Equal(0, invalid.Id);
            log.Append(new ChangeLogEntry { Message = "ok" });
            log.Flush();
            Assert.Equal(1, Assert.Single(new JsonChangeLogStore(LogPath).Query()).Id);
        }

        [Fact]
        public void EncodingFailureDuringAtomicSaveKeepsTheLastGoodFile()
        {
            var store = new JsonBaselineStore(LogPath);
            var id = Guid.NewGuid();
            store.ReplaceForRule(id, new[] { new BaselineRecord { Data = "good" } });
            Assert.Throws<EncoderFallbackException>(() =>
                store.ReplaceForRule(id, new[] { new BaselineRecord { Data = "invalid \ud800" } }));
            Assert.Equal("good", Assert.Single(new JsonBaselineStore(LogPath).GetForRule(id)).Data);
            Assert.Empty(Directory.GetFiles(_temp.Path, "*.tmp"));
        }

        [Theory]
        [InlineData("{")]
        [InlineData("{\"Id\":\"notes\",\"Message\":\"unrelated\"}")]
        [InlineData("{\"Id\":\"other\",\"Keys\":[]}")]
        public void ListingDeletingOrSavingNeverChangesAnUnrelatedBackupFile(string original)
        {
            var store = new NameSpaceBackupStore(_temp.Path);
            var path = _temp.File("notes.json");
            File.WriteAllText(path, original);
            store.List();
            Assert.Equal(original, File.ReadAllText(path));
            Assert.False(store.Delete("notes"));
            Assert.Throws<IOException>(() => store.Save(new NameSpaceBackup { Id = "notes" }));
            Assert.Equal(original, File.ReadAllText(path));
            Assert.Single(Directory.GetFiles(_temp.Path));
        }

        [Fact]
        public void ExistingMatchingBackupsCanStillBeUpdatedAndDeleted()
        {
            var store = new NameSpaceBackupStore(_temp.Path);
            store.Save(new NameSpaceBackup { Id = "one", Summary = "old" });
            store.Save(new NameSpaceBackup { Id = "one", Summary = "updated" });
            Assert.Equal("updated", store.Load("one").Summary);
            Assert.True(store.Delete("one"));
            Assert.Empty(store.List());
        }
    }
}
