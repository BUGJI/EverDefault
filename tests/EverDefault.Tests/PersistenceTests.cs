using System;
using System.Collections.Generic;
using System.IO;
using EverDefault.Core.Model;
using EverDefault.Persistence;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class JsonRuleStoreTests
    {
        [Fact]
        public void Upsert_ThenReload_PreservesRuleAndType()
        {
            using (var dir = new TempDirectory())
            {
                var path = dir.File("rules.json");
                var store = new JsonRuleStore(path);
                var rule = new DefaultAppRule
                {
                    Name = "PDF",
                    Extensions = new List<string> { ".pdf" },
                    ProgId = "AcroExch.Document.DC"
                };

                store.Upsert(rule);

                var reloaded = new JsonRuleStore(path);
                var all = reloaded.GetAll();

                Assert.Single(all);
                Assert.Equal(rule.Id, all[0].Id);
                var typed = Assert.IsType<DefaultAppRule>(all[0]);
                Assert.Equal("AcroExch.Document.DC", typed.ProgId);
            }
        }

        [Fact]
        public void DeleteMany_RemovesMatchingRules()
        {
            using (var dir = new TempDirectory())
            {
                var store = new JsonRuleStore(dir.File("rules.json"));
                var first = new CustomRegistryRule { Name = "a", ValueName = "V" };
                var second = new CustomRegistryRule { Name = "b", ValueName = "W" };
                store.UpsertMany(new RuleBase[] { first, second });

                store.DeleteMany(new[] { first.Id });

                var all = store.GetAll();
                Assert.Single(all);
                Assert.Equal(second.Id, all[0].Id);
            }
        }

        [Fact]
        public void ReplaceAll_OverwritesExistingRules()
        {
            using (var dir = new TempDirectory())
            {
                var store = new JsonRuleStore(dir.File("rules.json"));
                store.Upsert(new CustomRegistryRule { Name = "old", ValueName = "V" });

                store.ReplaceAll(new RuleBase[] { new CustomRegistryRule { Name = "new", ValueName = "W" } });

                var all = store.GetAll();
                Assert.Single(all);
                Assert.Equal("new", all[0].Name);
            }
        }

        [Fact]
        public void CorruptFile_IsQuarantinedAndTreatedAsEmpty()
        {
            using (var dir = new TempDirectory())
            {
                var path = dir.File("rules.json");
                File.WriteAllText(path, "{ not valid json");

                var store = new JsonRuleStore(path);

                Assert.Empty(store.GetAll());
                Assert.False(File.Exists(path));
                Assert.Single(Directory.GetFiles(dir.Path, "rules.json.corrupt-*"));
            }
        }

        [Fact]
        public void GetAll_SortsByPriorityThenName()
        {
            using (var dir = new TempDirectory())
            {
                var store = new JsonRuleStore(dir.File("rules.json"));
                store.UpsertMany(new RuleBase[]
                {
                    new CustomRegistryRule { Name = "b", Priority = 5, ValueName = "V" },
                    new CustomRegistryRule { Name = "a", Priority = 1, ValueName = "W" },
                    new CustomRegistryRule { Name = "c", Priority = 1, ValueName = "X" }
                });

                var all = store.GetAll();

                Assert.Equal("a", all[0].Name);
                Assert.Equal("c", all[1].Name);
                Assert.Equal("b", all[2].Name);
            }
        }
    }

    public sealed class JsonSettingsStoreTests
    {
        [Fact]
        public void Load_WhenFileMissing_ReturnsDefaults()
        {
            using (var dir = new TempDirectory())
            {
                var settings = new JsonSettingsStore(dir.File("settings.json")).Load();

                Assert.True(settings.MonitoringEnabled);
                Assert.True(settings.ShowNotifications);
                Assert.Equal(30, settings.LogRetentionDays);
            }
        }

        [Fact]
        public void Load_CorruptFileReturnsDefaultsAndQuarantines()
        {
            using (var dir = new TempDirectory())
            {
                var path = dir.File("settings.json");
                File.WriteAllText(path, "{ not valid json");

                var settings = new JsonSettingsStore(path).Load();

                Assert.True(settings.MonitoringEnabled);
                Assert.False(File.Exists(path));
                Assert.Single(Directory.GetFiles(dir.Path, "settings.json.corrupt-*"));
            }
        }

        [Fact]
        public void Save_ThenReload_PersistsValues()
        {
            using (var dir = new TempDirectory())
            {
                var path = dir.File("settings.json");
                var store = new JsonSettingsStore(path);
                store.Save(new AppSettings
                {
                    MonitoringEnabled = false,
                    ShowNotifications = false,
                    LogRetentionDays = 7
                });

                var reloaded = new JsonSettingsStore(path).Load();

                Assert.False(reloaded.MonitoringEnabled);
                Assert.False(reloaded.ShowNotifications);
                Assert.Equal(7, reloaded.LogRetentionDays);
            }
        }
    }

    public sealed class JsonBaselineStoreTests
    {
        [Fact]
        public void ReplaceForRule_StoresRecordsByRuleId()
        {
            using (var dir = new TempDirectory())
            {
                var store = new JsonBaselineStore(dir.File("baselines.json"));
                var ruleId = Guid.NewGuid();

                store.ReplaceForRule(ruleId, new[]
                {
                    new BaselineRecord { KeyPath = "HKCU\\X", ValueName = "V", Exists = true, Data = "1" }
                });

                var records = store.GetForRule(ruleId);
                Assert.Single(records);
                Assert.Equal("HKCU\\X", records[0].KeyPath);
                Assert.Equal(ruleId, records[0].RuleId);
            }
        }

        [Fact]
        public void BeginBatch_DefersDiskWriteUntilEndBatch()
        {
            using (var dir = new TempDirectory())
            {
                var path = dir.File("baselines.json");
                var store = new JsonBaselineStore(path);
                var ruleId = Guid.NewGuid();

                store.BeginBatch();
                store.ReplaceForRule(ruleId, new[]
                {
                    new BaselineRecord { KeyPath = "HKCU\\X", ValueName = "V" }
                });

                Assert.False(File.Exists(path));

                store.EndBatch();

                Assert.True(File.Exists(path));
                Assert.Single(store.GetForRule(ruleId));
            }
        }
    }

    public sealed class JsonChangeLogStoreTests
    {
        [Fact]
        public void Append_AssignsIncrementingIds()
        {
            using (var dir = new TempDirectory())
            {
                var store = new JsonChangeLogStore(dir.File("changelog.json"));
                store.Append(new ChangeLogEntry { Result = "restored" });
                store.Append(new ChangeLogEntry { Result = "failed" });

                Assert.Equal(2, store.LastId);
                Assert.Equal(2, store.Count);
            }
        }

        [Fact]
        public void Append_RaisesEventWithAssignedId()
        {
            using (var dir = new TempDirectory())
            {
                var store = new JsonChangeLogStore(dir.File("changelog.json"));
                ChangeLogEntry received = null;
                store.Appended += entry => received = entry;

                store.Append(new ChangeLogEntry { Result = "restored" });

                Assert.NotNull(received);
                Assert.Equal(1, received.Id);
            }
        }

        [Fact]
        public void Query_ReturnsNewestFirst()
        {
            using (var dir = new TempDirectory())
            {
                var store = new JsonChangeLogStore(dir.File("changelog.json"));
                store.Append(new ChangeLogEntry { Result = "first" });
                store.Append(new ChangeLogEntry { Result = "second" });

                var latest = store.Query(1);

                Assert.Single(latest);
                Assert.Equal("second", latest[0].Result);
            }
        }

        [Fact]
        public void QueryAfter_ReturnsEntriesNewerThanId()
        {
            using (var dir = new TempDirectory())
            {
                var store = new JsonChangeLogStore(dir.File("changelog.json"));
                store.Append(new ChangeLogEntry { Result = "first" });
                store.Append(new ChangeLogEntry { Result = "second" });

                var after = store.QueryAfter(1, 10);

                Assert.Single(after);
                Assert.Equal(2, after[0].Id);
            }
        }

        [Fact]
        public void Reload_PreservesEntriesAndLastId()
        {
            using (var dir = new TempDirectory())
            {
                var path = dir.File("changelog.json");
                var store = new JsonChangeLogStore(path);
                store.Append(new ChangeLogEntry { Result = "first" });
                store.Append(new ChangeLogEntry { Result = "second" });
                store.Flush();

                var reloaded = new JsonChangeLogStore(path);

                Assert.Equal(2, reloaded.LastId);
                Assert.Equal(2, reloaded.Count);
            }
        }

        [Fact]
        public void Clear_ResetsStateAndFile()
        {
            using (var dir = new TempDirectory())
            {
                var path = dir.File("changelog.json");
                var store = new JsonChangeLogStore(path);
                store.Append(new ChangeLogEntry { Result = "first" });

                store.Clear();

                Assert.Equal(0, store.LastId);
                Assert.Equal(0, store.Count);
                Assert.False(File.Exists(path));
            }
        }

        [Fact]
        public void Maintenance_RemovesOldEntriesAndCapsCount()
        {
            using (var dir = new TempDirectory())
            {
                var store = new JsonChangeLogStore(dir.File("changelog.json"));
                store.Append(new ChangeLogEntry { Utc = DateTime.UtcNow.AddDays(-10), Result = "old" });
                store.Append(new ChangeLogEntry { Utc = DateTime.UtcNow, Result = "new" });

                var removed = store.Maintenance(DateTime.UtcNow.AddDays(-1), 100);

                Assert.Equal(1, removed);
                Assert.Single(store.Query(10));
                Assert.Equal("new", store.Query(10)[0].Result);
            }
        }
    }
}
