using System;
using System.Collections.Generic;
using System.IO;
using EverDefault.Core.Model;
using EverDefault.Core.Storage;
using EverDefault.Registry.Access;
using EverDefault.Service.Modules;
using Xunit;

namespace EverDefault.Tests
{
    // All paths are dictionary keys. These cases never open a hive, a watcher or a service.
    public sealed class ServicePreferenceTests
    {
        private const string Path = @"HKCU\Software\EverDefault.Tests\Synthetic";
        private readonly Memory _memory = new Memory();
        private readonly CustomRegistryHandler _handler;
        private readonly CustomRegistryRule _rule = new CustomRegistryRule
        {
            ValueName = "Theme",
            KeyPatterns = new List<string> { Path },
            MatchType = ValueMatchType.Exact,
            ExpectedKind = "String",
            ExpectedData = "dark",
            Action = RuleAction.Restore
        };

        public ServicePreferenceTests()
        {
            _handler = new CustomRegistryHandler(new ModuleContext
            {
                Registry = _memory, Baselines = _memory, Log = _memory,
                GetSettings = () => _memory.Settings
            });
        }

        private RuleRunOutcome Run() => _handler.Handle(_rule, ChangeOrigin.Watcher);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void ExplicitExpectedValueWinsOverOldBaselineInOnePass(bool deleted)
        {
            _memory.Put(Path, "Theme", "light");
            _handler.CaptureBaseline(_rule);
            if (deleted) _memory.Values.Clear();
            else _memory.Put(Path, "Theme", "changed");
            Assert.True(Run().Succeeded);
            Assert.True(Run().Succeeded);
            Assert.Equal("dark", Assert.Single(_memory.Writes).Data);
            var row = Assert.Single(_memory.Events);
            Assert.Equal("restored", row.Result);
            Assert.Equal("dark", row.NewData);
            Assert.Equal(deleted ? null : "changed", row.OldData);
        }

        [Theory]
        [InlineData("String", 1)]
        [InlineData("dword", 0)]
        [InlineData(" DWord ", 0)]
        [InlineData(null, 0)]
        [InlineData(" ", 0)]
        public void ExactDistinguishesSpecifiedTypesWithoutRepeatedWrites(string expectedKind, int writes)
        {
            _rule.ExpectedKind = expectedKind;
            _rule.ExpectedData = "1";
            _memory.Put(Path, "Theme", "1", "DWord");
            Assert.True(Run().Succeeded);
            Assert.True(Run().Succeeded);
            Assert.Equal(writes, _memory.Writes.Count);
            Assert.Equal(writes, _memory.Events.Count);
            Assert.Equal(writes == 1 ? "String" : "DWord", _memory.ReadValue(Path, "Theme").Kind);
        }

        [Fact]
        public void DeletedValueRetainsCapturedTypeWhenNoTypeWasSpecified()
        {
            _rule.ExpectedKind = null;
            _rule.ExpectedData = "2";
            _memory.Put(Path, "Theme", "1", "DWord");
            _handler.CaptureBaseline(_rule);
            _memory.Values.Clear();
            Assert.True(Run().Succeeded);
            var restored = Assert.Single(_memory.Writes);
            Assert.Equal("DWord", restored.Kind);
            Assert.Equal("2", restored.Data);
        }

        [Theory]
        [InlineData("theme", "THEME")]
        [InlineData(null, "")]
        [InlineData("", "")]
        public void ReadsOneNamedPreferencePerDistinctPath(string requested, string actual)
        {
            _rule.ValueName = requested;
            _rule.KeyPatterns.Add(Path.ToUpperInvariant());
            _rule.KeyPatterns.Add(Path);
            _memory.Put(Path, actual, "dark");
            for (int i = 0; i < 1000; i++) _memory.Put(Path, "Unrelated" + i, "noise");
            _handler.CaptureBaseline(_rule);
            Assert.Equal(1, _memory.Reads);
            Assert.Single(_memory.Baselines);
            Assert.True(Run().Succeeded);
            Assert.Equal(2, _memory.Reads);
            Assert.Empty(_memory.Writes);
            Assert.Empty(_memory.Events);
        }

        [Fact]
        public void MissingValueOrStaleHistoryDoesNotCreateAnyPreference()
        {
            _memory.Put(Path, "Other", "keep");
            _handler.CaptureBaseline(_rule);
            Assert.Empty(_memory.Baselines);
            _memory.Baselines.Add(new BaselineRecord
            {
                RuleId = _rule.Id, KeyPath = Path, ValueName = "Other", Exists = true, Data = "stale"
            });
            _memory.Baselines.Add(new BaselineRecord
            {
                RuleId = _rule.Id, KeyPath = Path + @"\Old", ValueName = "Theme", Exists = true, Data = "stale"
            });
            _memory.Baselines.Add(new BaselineRecord
            {
                RuleId = Guid.NewGuid(), KeyPath = Path, ValueName = "Theme", Exists = true, Data = "other"
            });
            _memory.Baselines.Add(new BaselineRecord
            {
                RuleId = _rule.Id, KeyPath = Path, ValueName = "Theme", Exists = false
            });
            Assert.True(Run().Succeeded);
            Assert.Empty(_memory.Writes);
            Assert.Empty(_memory.Events);
            Assert.Equal("keep", Assert.Single(_memory.Values.Values).Data);
        }

        [Fact]
        public void OverlappingPathsAndWildcardOnlyRestoreMatchingCapturedChildren()
        {
            const string one = Path + @"\Profile1", two = Path + @"\Profile2";
            _rule.KeyPatterns = new List<string> { Path + @"\Profile?", one };
            _rule.MatchType = ValueMatchType.AnyChange;
            _memory.Children.AddRange(new[] { one, two, Path + @"\Other" });
            _memory.Put(one, "Theme", "a");
            _memory.Put(two, "Theme", "b");
            _handler.CaptureBaseline(_rule);
            Assert.Equal(2, _memory.Reads);
            _memory.Baselines.Add(new BaselineRecord
            {
                RuleId = _rule.Id, KeyPath = Path + @"\Other", ValueName = "Theme", Exists = true
            });
            _memory.Values.Clear();
            _memory.Put(one, "Theme", "a");
            _memory.Children.Remove(two);
            Assert.True(Run().Succeeded);
            Assert.Equal(4, _memory.Reads);
            var target = Assert.Single(_memory.Writes);
            Assert.Equal(two, target.KeyPath);
            Assert.Equal("b", target.Data);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void RegexUsesMatchingCapturedValueInsteadOfWritingTheExpression(bool deleted)
        {
            _rule.MatchType = ValueMatchType.Regex;
            _rule.ExpectedData = "^dark-[0-9]+$";
            _memory.Put(Path, "Theme", "dark-42");
            _handler.CaptureBaseline(_rule);
            if (deleted) _memory.Values.Clear();
            else _memory.Put(Path, "Theme", "changed");
            Assert.True(Run().Succeeded);
            Assert.True(Run().Succeeded);
            Assert.Equal("dark-42", Assert.Single(_memory.Writes).Data);
            Assert.Equal("restored", Assert.Single(_memory.Events).Result);
        }

        [Theory]
        [InlineData(false, "^dark$")]
        [InlineData(true, "^dark$")]
        [InlineData(false, "[")]
        public void UnusableExpressionNeverGeneratesANewChange(bool deleted, string pattern)
        {
            _rule.MatchType = ValueMatchType.Regex;
            _rule.ExpectedData = pattern;
            _memory.Put(Path, "Theme", "light");
            _handler.CaptureBaseline(_rule);
            if (deleted) _memory.Values.Clear();
            Assert.False(Run().Succeeded);
            Assert.Empty(_memory.Writes);
            Assert.Equal("failed", Assert.Single(_memory.Events).Result);
        }

        [Fact]
        public void MatchingRegexLiteralRemainsUsable()
        {
            _rule.MatchType = ValueMatchType.Regex;
            _memory.Put(Path, "Theme", "light");
            Assert.True(Run().Succeeded);
            Assert.True(Run().Succeeded);
            Assert.Equal("dark", Assert.Single(_memory.Writes).Data);
        }

        [Theory]
        [InlineData("light", "dark")]
        [InlineData("dark-42", "dark-42")]
        public void DeletedPreferenceIsRestoredOnceToTextContainingTheRequiredPart(string old, string restored)
        {
            _rule.MatchType = ValueMatchType.Contains;
            _memory.Put(Path, "Theme", old);
            _handler.CaptureBaseline(_rule);
            _memory.Values.Clear();
            Assert.True(Run().Succeeded);
            Assert.True(Run().Succeeded);
            Assert.Equal(restored, Assert.Single(_memory.Writes).Data);
        }

        [Theory]
        [InlineData(ValueMatchType.Exact, "DWord", "001")]
        [InlineData(ValueMatchType.Contains, "DWord", "001")]
        [InlineData(ValueMatchType.Exact, "999", "1")]
        [InlineData(ValueMatchType.Exact, "Unknown", "1")]
        [InlineData(ValueMatchType.Exact, "QWord", "+1")]
        [InlineData(ValueMatchType.Exact, "Binary", "QQ== ")]
        [InlineData(ValueMatchType.Exact, "Binary", "invalid")]
        [InlineData(ValueMatchType.Exact, "UnknownType", "dark")]
        [InlineData(ValueMatchType.Regex, "DWord", "001")]
        public void NonRoundTrippableTextCannotTriggerRepeatedWrites(
            ValueMatchType mode, string kind, string text)
        {
            _rule.MatchType = mode;
            _rule.ExpectedKind = kind;
            _rule.ExpectedData = text;
            _memory.Put(Path, "Theme", "1", "DWord");
            Assert.False(Run().Succeeded);
            Assert.Empty(_memory.Writes);
            Assert.Equal("failed", Assert.Single(_memory.Events).Result);
        }

        [Fact]
        public void MonitoringOffAndLogOnlyDoNotRestore()
        {
            _memory.Put(Path, "Theme", "changed");
            _memory.Settings.MonitoringEnabled = false;
            Assert.True(Run().Succeeded);
            Assert.Empty(_memory.Events);
            _memory.Settings.MonitoringEnabled = true;
            _rule.OnMismatch = RuleAction.LogOnly;
            Assert.True(Run().Succeeded);
            Assert.Equal("logged", Assert.Single(_memory.Events).Result);
            Assert.Empty(_memory.Writes);
        }

        [Fact]
        public void FailedWriteCanBeRetriedOnAnotherSignal()
        {
            _memory.Put(Path, "Theme", "changed");
            _memory.FailWrite = true;
            Assert.False(Run().Succeeded);
            Assert.Equal("failed", Assert.Single(_memory.Events).Result);
            Assert.Empty(_memory.Writes);
            _memory.FailWrite = false;
            Assert.True(Run().Succeeded);
            Assert.Equal("dark", Assert.Single(_memory.Writes).Data);
        }

        private sealed class Memory : IRegistryAccess, IBaselineStore, IChangeLogStore
        {
            internal readonly Dictionary<string, RegistryValueData> Values =
                new Dictionary<string, RegistryValueData>(StringComparer.OrdinalIgnoreCase);
            internal readonly List<string> Children = new List<string>();
            internal readonly List<RegistryValueData> Writes = new List<RegistryValueData>();
            internal readonly List<ChangeLogEntry> Events = new List<ChangeLogEntry>();
            internal readonly List<BaselineRecord> Baselines = new List<BaselineRecord>();
            internal readonly AppSettings Settings = new AppSettings { MonitoringEnabled = true };
            internal int Reads;
            internal bool FailWrite;

            internal RegistryValueData Put(string path, string name, string data, string kind = "String")
            {
                return Values[path + "\0" + name] = new RegistryValueData
                {
                    KeyPath = path, Name = name, Exists = true, Kind = kind, Data = data
                };
            }

            public RegistryValueData ReadValue(string path, string name)
            {
                Reads++;
                return Values.TryGetValue(path + "\0" + name, out var row)
                    ? row : RegistryValueData.Missing(path, name);
            }

            public void WriteValue(string path, string name, string kind, string data)
            {
                if (FailWrite) throw new IOException("synthetic failure");
                Writes.Add(Put(path, name, data, kind));
            }

            public IReadOnlyList<string> EnumerateSubKeys(string path, bool recursive) => Children;
            public IReadOnlyList<RegistryValueData> EnumerateValues(string path) =>
                throw new InvalidOperationException("A single-value rule must not read every value.");
            public bool KeyExists(string path) => throw new NotSupportedException();
            public void EnsureKey(string path) => throw new NotSupportedException();
            public void DeleteValue(string path, string name) => throw new NotSupportedException();
            public void DeleteKey(string path, bool recursive) => throw new NotSupportedException();

            public IReadOnlyList<BaselineRecord> GetForRule(Guid id) => Baselines;
            public void ReplaceForRule(Guid id, IEnumerable<BaselineRecord> records)
            {
                Baselines.Clear();
                Baselines.AddRange(records);
            }
            public void DeleteForRules(IEnumerable<Guid> ids) => throw new NotSupportedException();
            public void BeginBatch() => throw new NotSupportedException();
            public void EndBatch() => throw new NotSupportedException();

            public event Action<ChangeLogEntry> Appended;
            public long LastId => Events.Count;
            public void Append(ChangeLogEntry entry)
            {
                Events.Add(entry);
                Appended?.Invoke(entry);
            }
            public IReadOnlyList<ChangeLogEntry> Query(int max, Guid? ruleId) => throw new NotSupportedException();
            public IReadOnlyList<ChangeLogEntry> QueryAfter(long afterId, int max) => throw new NotSupportedException();
            public int Maintenance(DateTime cutoffUtc, int maxKeep) => throw new NotSupportedException();
            public void Clear() => Events.Clear();
            public void Flush() { }
        }
    }
}
