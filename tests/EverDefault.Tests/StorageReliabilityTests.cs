using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using EverDefault.Core.Model;
using EverDefault.Persistence;
using Xunit;

namespace EverDefault.Tests
{
    // Every path passed to a store belongs to a private temporary directory.
    public sealed class StorageReliabilityTests : IDisposable
    {
        private readonly TempDirectory _temp = new TempDirectory();
        private string PathName { get { return _temp.File("data.json"); } }

        public void Dispose() { _temp.Dispose(); }

        private void WhenLocked(Action action)
        {
            using (File.Open(PathName, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            {
                var error = Record.Exception(action);
                Assert.True(error is IOException || error is UnauthorizedAccessException,
                    "Expected a file access error, got " + error);
            }
            Assert.Empty(Directory.GetFiles(_temp.Path, "*.tmp"));
        }

        [Fact]
        public void LockedReadCanRetryWithoutCachingDefaults()
        {
            var store = new JsonSettingsStore(PathName);
            File.WriteAllText(PathName, "{\"MonitoringEnabled\":false}");
            WhenLocked(() => store.Load());
            Assert.False(store.Load().MonitoringEnabled);
        }

        [Fact]
        public void BrokenSettingsNeverOverwriteAnEarlierQuarantine()
        {
            foreach (var value in new[] { "null", "  ", "{} {}", "{" })
            {
                File.WriteAllText(PathName, value);
                Assert.True(new JsonSettingsStore(PathName).Load().MonitoringEnabled);
                Assert.False(File.Exists(PathName));
            }
            Assert.Equal(4, Directory.GetFiles(_temp.Path, "data.json.corrupt-*").Length);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void InvalidUtf8IsPreservedForRecovery(bool withBom)
        {
            var bytes = new byte[] { 0x7b, 0x22, 0xff, 0x22, 0x3a, 0x31, 0x7d };
            if (withBom)
                bytes = new UTF8Encoding(true).GetPreamble().Concat(bytes).ToArray();
            File.WriteAllBytes(PathName, bytes);
            new JsonSettingsStore(PathName).Load();
            Assert.Equal(bytes, File.ReadAllBytes(Assert.Single(Directory.GetFiles(_temp.Path, "*.corrupt-*"))));
        }

        [Fact]
        public void ValidBomSettingsKeepTheirContents()
        {
            File.WriteAllText(PathName, "{\"MonitoringEnabled\":false}", new UTF8Encoding(true));
            Assert.False(new JsonSettingsStore(PathName).Load().MonitoringEnabled);
            Assert.True(File.Exists(PathName));
        }

        [Fact]
        public void SettingsCopiesAndFailedSaveCannotMutateLiveSettings()
        {
            var store = new JsonSettingsStore(PathName);
            var source = new AppSettings { AdvancedMode = true, ServiceAuthorizedSids = new List<string> { "test" } };
            store.Save(source);
            source.ServiceAuthorizedSids.Clear();
            var edit = store.Load();
            Assert.Equal("test", Assert.Single(edit.ServiceAuthorizedSids));
            edit.ServiceAuthorizedSids.Add("edit");
            edit.AdvancedMode = false;
            WhenLocked(() => store.Save(edit));
            Assert.True(store.Load().AdvancedMode);
            Assert.Equal("test", Assert.Single(store.Load().ServiceAuthorizedSids));
            Assert.True(new JsonSettingsStore(PathName).Load().AdvancedMode);
        }

        [Fact]
        public void OffsetDatesBecomeUtcBeforeComparisons()
        {
            File.WriteAllText(PathName, "{\"PauseUntilUtc\":\"2031-03-01T06:00:00+08:00\"}");
            var deadline = new JsonSettingsStore(PathName).Load().PauseUntilUtc.Value;
            Assert.Equal(DateTimeKind.Utc, deadline.Kind);
            Assert.Equal(new DateTime(2031, 2, 28, 22, 0, 0, DateTimeKind.Utc), deadline);
            File.WriteAllText(PathName, "{\"Utc\":\"2031-03-01T06:00:00+08:00\"}");
            Assert.Equal(deadline, Assert.Single(new JsonChangeLogStore(PathName).Query()).Utc);
        }

        [Fact]
        public void RuleGraphsAndSortedViewsRemainDetached()
        {
            var rule = new CustomRegistryRule { Name = "b", KeyPatterns = new List<string> { "sample" } };
            var store = new JsonRuleStore(PathName);
            store.ReplaceAll(new RuleBase[] { rule, null });
            rule.KeyPatterns.Clear();
            var first = Assert.IsType<CustomRegistryRule>(Assert.Single(store.GetAll()));
            Assert.Equal("sample", Assert.Single(first.KeyPatterns));
            first.KeyPatterns.Clear();
            var second = Assert.IsType<CustomRegistryRule>(store.Get(rule.Id));
            Assert.Equal("sample", Assert.Single(second.KeyPatterns));
            second.Name = "changed";
            Assert.Equal("b", store.Get(rule.Id).Name);
            store.Upsert(new CustomRegistryRule { Name = "a" });
            Assert.Equal(new[] { "a", "b" }, store.GetAll().Select(r => r.Name));
        }

        [Fact]
        public void NullRuleRowsDoNotPoisonNextMutation()
        {
            File.WriteAllText(PathName, "[null]");
            var store = new JsonRuleStore(PathName);
            Assert.Empty(store.GetAll());
            store.Upsert(new CustomRegistryRule { Name = "valid" });
            Assert.Single(new JsonRuleStore(PathName).GetAll());
        }

        [Fact]
        public void FailedRuleChangesNeverLeakIntoNextSave()
        {
            var store = new JsonRuleStore(PathName);
            var rule = new CustomRegistryRule { Name = "committed" };
            store.Upsert(rule);
            rule.Name = "partial";
            WhenLocked(() => store.Upsert(rule));
            WhenLocked(() => store.Delete(rule.Id));
            Assert.Equal("committed", store.Get(rule.Id).Name);
            store.Upsert(new CustomRegistryRule { Name = "new" });
            Assert.Equal("committed", new JsonRuleStore(PathName).Get(rule.Id).Name);
        }

        [Theory]
        [InlineData("null")]
        [InlineData("[null]")]
        [InlineData("[{")]
        public void InvalidBaselinesCannotBeReplacedAsIfAbsent(string input)
        {
            File.WriteAllText(PathName, input);
            var store = new JsonBaselineStore(PathName);
            Assert.Throws<InvalidDataException>(() => store.ReplaceForRule(Guid.NewGuid(), new BaselineRecord[0]));
            Assert.Equal(input, File.ReadAllText(PathName));
            File.WriteAllText(PathName, "[]");
            Assert.Empty(store.GetForRule(Guid.NewGuid()));
        }

        [Fact]
        public void DetachedBaselineRecordsAndIndexStayConsistent()
        {
            var store = new JsonBaselineStore(PathName);
            var id = Guid.NewGuid();
            var record = new BaselineRecord { Data = "original" };
            store.ReplaceForRule(id, new[] { record });
            Assert.Equal(Guid.Empty, record.RuleId);
            record.Data = "unrelated";
            var result = Assert.Single(store.GetForRule(id));
            Assert.Equal("original", result.Data);
            result.Data = "local";
            Assert.Equal("original", Assert.Single(store.GetForRule(id)).Data);
            store.DeleteForRule(id);
            Assert.Empty(store.GetForRule(id));
        }

        private static IEnumerable<BaselineRecord> BrokenSequence()
        {
            yield return new BaselineRecord { Data = "partial" };
            throw new InvalidOperationException();
        }

        [Fact]
        public void InterruptedEnumerationCannotPartiallyModifyBatch()
        {
            var store = new JsonBaselineStore(PathName);
            var id = Guid.NewGuid();
            store.BeginBatch();
            store.ReplaceForRule(id, new[] { new BaselineRecord { Data = "old" } });
            Assert.Throws<InvalidOperationException>(() => store.ReplaceForRule(id, BrokenSequence()));
            store.EndBatch();
            Assert.Equal("old", Assert.Single(new JsonBaselineStore(PathName).GetForRule(id)).Data);
        }

        [Fact]
        public void FailedBatchCommitRollsBackIndexAndRecords()
        {
            var store = new JsonBaselineStore(PathName);
            var id = Guid.NewGuid();
            store.ReplaceForRule(id, new[] { new BaselineRecord { Data = "old" } });
            store.BeginBatch();
            store.BeginBatch();
            store.DeleteForRule(id);
            store.EndBatch();
            Assert.Empty(store.GetForRule(id));
            Assert.Single(new JsonBaselineStore(PathName).GetForRule(id));
            WhenLocked(store.EndBatch);
            Assert.Equal("old", Assert.Single(store.GetForRule(id)).Data);
            store.DeleteForRule(id);
            Assert.Empty(new JsonBaselineStore(PathName).GetForRule(id));
        }

        [Theory]
        [InlineData("[]", 1)]
        [InlineData("[null, {\"Id\":1}]", 2)]
        [InlineData("{\"Id\":1}", 2)]
        [InlineData("{\"Id\":1}\r\n{\"Id\":", 2)]
        public void NextAppendSurvivesReload(string original, int count)
        {
            File.WriteAllText(PathName, original);
            var log = new JsonChangeLogStore(PathName);
            log.Append(new ChangeLogEntry { Message = "last" });
            log.Flush();
            var replay = new JsonChangeLogStore(PathName);
            Assert.Equal(count, replay.Count);
            Assert.Equal("last", Assert.Single(replay.Query(1)).Message);
        }

        [Fact]
        public void Utf16LogIsMigratedBeforeUtf8Append()
        {
            File.WriteAllText(PathName, "{\"Message\":\"原记录\"}\r\n", Encoding.Unicode);
            var log = new JsonChangeLogStore(PathName);
            log.Append(new ChangeLogEntry { Message = "新记录" });
            log.Flush();
            Assert.Equal(new[] { "原记录", "新记录" },
                new JsonChangeLogStore(PathName).QueryAfter(0, 10).Select(e => e.Message));
        }

        [Fact]
        public void OutOfOrderIdsAndOverflowHaveStablePaging()
        {
            File.WriteAllLines(PathName, new[]
            {
                "{\"Id\":9223372036854775807,\"Message\":\"max\"}",
                "{\"Id\":5,\"Message\":\"a\"}", "{\"Id\":5,\"Message\":\"b\"}"
            });
            var log = new JsonChangeLogStore(PathName);
            log.Append(new ChangeLogEntry { Message = "new" });
            log.Flush();
            var replay = new JsonChangeLogStore(PathName);
            Assert.Equal(4, replay.LastId);
            Assert.Equal(new[] { "a", "b", "max", "new" }, replay.QueryAfter(0, 4).Select(e => e.Message));
            Assert.Equal("max", Assert.Single(replay.QueryAfter(2, 1)).Message);
        }

        [Fact]
        public void ReusedEntriesSubscribersAndQueriesCannotModifyHistory()
        {
            var log = new JsonChangeLogStore(PathName);
            var entry = new ChangeLogEntry { Message = "first" };
            log.Appended += copy => copy.Id = 99;
            log.Append(entry);
            Assert.Equal(1, entry.Id);
            entry.Message = "next";
            log.Append(entry);
            log.Flush();
            Assert.Equal("first", Assert.Single(log.QueryAfter(0, 1)).Message);
            Assert.Single(log.QueryAfter(0, 1)).Id = 100;
            Assert.Single(log.Query(1)).Message = "changed";
            Assert.Equal(new long[] { 1, 2 }, log.QueryAfter(0, 3).Select(e => e.Id));
            Assert.Equal("next", Assert.Single(log.Query(1)).Message);
        }

        [Fact]
        public void FailedLogMutationsDoNotPublishPhantomState()
        {
            var log = new JsonChangeLogStore(PathName);
            log.Append(new ChangeLogEntry { Message = "keep" });
            log.Flush();
            var row = new ChangeLogEntry();
            WhenLocked(() => log.Append(row));
            Assert.Equal(0, row.Id);
            WhenLocked(() => log.Trim(0));
            WhenLocked(() => log.Maintenance(DateTime.UtcNow.AddDays(1), 5));
            WhenLocked(log.Clear);
            Assert.Equal("keep", Assert.Single(log.Query()).Message);
            log.Trim(0);
            Assert.Equal(0, log.LastId);
            Assert.Empty(new JsonChangeLogStore(PathName).Query());
        }

        [Fact]
        public void CompactionPublishesNewestTenThousandInOneCommit()
        {
            File.WriteAllLines(PathName, Enumerable.Range(1, 10256).Select(i => "{\"Id\":" + i + "}"));
            var log = new JsonChangeLogStore(PathName);
            Assert.Equal(10256, log.Count);
            WhenLocked(() => log.Append(new ChangeLogEntry()));
            Assert.Equal(10256, log.LastId);
            log.Append(new ChangeLogEntry());
            log.Flush();
            var replay = new JsonChangeLogStore(PathName);
            Assert.Equal(10000, replay.Count);
            Assert.Equal(10257, replay.LastId);
            Assert.Equal(258, Assert.Single(replay.QueryAfter(0, 1)).Id);
        }

        [Theory]
        [InlineData("../unexpected")]
        [InlineData("bad/id")]
        [InlineData("NUL")]
        public void InvalidBackupIdsNeverWriteFiles(string id)
        {
            var store = new NameSpaceBackupStore(_temp.File("backups"));
            Assert.Throws<ArgumentException>(() => store.Save(new NameSpaceBackup { Id = id }));
            Assert.Empty(Directory.GetFiles(_temp.Path, "*", SearchOption.AllDirectories));
        }

        [Fact]
        public void MismatchedBackupDoesNotAppearOrShadowAnotherRecord()
        {
            var store = new NameSpaceBackupStore(_temp.Path);
            store.Save(new NameSpaceBackup { Id = "one" });
            File.Move(_temp.File("one.json"), _temp.File("two.json"));
            Assert.Null(store.Load("two"));
            Assert.Empty(store.List());
        }

        [Fact]
        public void RetentionIgnoresUnrelatedDamagedAndMismatchedFiles()
        {
            var store = new NameSpaceBackupStore(_temp.Path);
            var unrelated = new Dictionary<string, string>
            {
                { "notes", "{\"Id\":\"notes\",\"Message\":\"keep me\"}" },
                { "broken", "{\"Id\":\"broken\",\"Keys\":[" },
                { "renamed", "{\"Id\":\"original\",\"Keys\":[]}" }
            };
            foreach (var pair in unrelated)
            {
                var path = _temp.File(pair.Key + ".json");
                File.WriteAllText(path, pair.Value);
                // Both older and newer non-backups must be excluded from retention.
                File.SetLastWriteTimeUtc(path, DateTime.UtcNow.AddDays(pair.Key == "renamed" ? 1 : -1));
            }

            for (int i = 0; i < 52; i++)
                store.Save(new NameSpaceBackup { Id = "sample-" + i });

            Assert.Equal(50, Directory.GetFiles(_temp.Path, "sample-*.json").Length);
            foreach (var pair in unrelated)
                Assert.Equal(pair.Value, File.ReadAllText(_temp.File(pair.Key + ".json")));
        }

        [Fact]
        public void RetentionRechecksPreviouslyValidBackupBeforeRemoval()
        {
            var store = new NameSpaceBackupStore(_temp.Path);
            for (int i = 0; i < 51; i++)
                store.Save(new NameSpaceBackup { Id = "sample-" + i });
            var oldest = Directory.GetFiles(_temp.Path, "sample-*.json")
                .OrderBy(File.GetLastWriteTimeUtc)
                .ThenBy(file => file, StringComparer.OrdinalIgnoreCase).First();
            var stamp = File.GetLastWriteTimeUtc(oldest);
            var length = (int)new FileInfo(oldest).Length;
            var replacement = "{}".PadRight(length);
            File.WriteAllText(oldest, replacement, new UTF8Encoding(false));
            File.SetLastWriteTimeUtc(oldest, stamp);

            store.Save(new NameSpaceBackup { Id = "latest" });

            Assert.Equal(replacement, File.ReadAllText(oldest));
            Assert.Equal(50, store.List().Count);
        }

        [Fact]
        public void ClockRollbackDoesNotEvictJustCreatedBackup()
        {
            var store = new NameSpaceBackupStore(_temp.Path);
            for (int i = 0; i < 50; i++)
            {
                string id = "sample-" + i;
                store.Save(new NameSpaceBackup { Id = id });
                File.SetLastWriteTimeUtc(_temp.File(id + ".json"), DateTime.UtcNow.AddHours(1));
            }
            store.Save(new NameSpaceBackup { Id = "latest" });
            Assert.NotNull(store.Load("latest"));
            Assert.Equal(50, store.List().Count);
        }
    }
}
