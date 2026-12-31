using System;
using System.Collections.Generic;
using EverDefault.Core.Model;
using EverDefault.Core.Storage;
using EverDefault.Registry.Access;
using EverDefault.Registry.Users;
using EverDefault.Service.Hosting;
using EverDefault.Service.Modules;
using Xunit;

namespace EverDefault.Tests
{
    // No real hive, shell registration, service control, native handles or timeouts.
    public sealed class ServiceObservationTests
    {
        private readonly Memory _memory = new Memory();
        private readonly Profiles _profiles = new Profiles();
        private readonly DefaultAppRule _rule = new DefaultAppRule
        {
            Action = RuleAction.LogOnly, Extensions = { ".demo", "DEMO" },
            ProgId = "Demo.Test", ManageFileAssociation = true, ManageOpenWith = true
        };

        private RuleRunOutcome Check(ChangeOrigin origin = ChangeOrigin.Watcher)
        {
            var handler = new DefaultAppHandler(new ModuleContext
            {
                Registry = _memory, Log = _memory, GetUserScope = () => _profiles,
                GetSettings = () => _memory.Settings
            });
            var result = handler.Handle(_rule, origin);
            Assert.Equal(0, _profiles.Opens);
            Assert.Equal(0, _memory.Writes);
            return result;
        }

        [Theory]
        [InlineData(ChangeOrigin.Watcher)]
        [InlineData(ChangeOrigin.Scheduler)]
        [InlineData(ChangeOrigin.Manual)]
        public void MismatchIsLoggedOnceAndNeverRequestsWriteAccess(ChangeOrigin origin)
        {
            Assert.True(Check(origin).Succeeded);
            var row = Assert.Single(_memory.Events);
            Assert.Equal("LogOnly", row.Action);
            Assert.Equal("logged", row.Result);
            Assert.Equal(origin, row.Origin);
            Assert.Equal("Demo.Other", row.OldData);
            Assert.Null(row.NewData);
            Assert.Equal(1, _memory.Reads);
        }

        [Fact]
        public void PerExtensionIdsAndMatchingDeclaredValuesAreRespected()
        {
            _rule.ProgIdMap[".demo"] = "demo.other";
            Assert.True(Check().Succeeded);
            Assert.Empty(_memory.Events);
        }

        [Fact]
        public void AbsentSelectionCanUseExplicitlyEnabledPerUserClass()
        {
            _memory.Missing = true;
            Assert.True(Check().Succeeded);
            Assert.Equal(2, _memory.Reads);
            Assert.Empty(_memory.Events);
            _rule.ManageFileAssociation = false;
            Assert.True(Check().Succeeded);
            Assert.Equal(3, _memory.Reads);
            Assert.Contains("未找到", Assert.Single(_memory.Events).Message);
        }

        [Fact]
        public void ProtocolReadsDoNotInterpretClassDescriptionsAsApplicationIds()
        {
            _rule.Extensions.Clear();
            _rule.Protocols.AddRange(new[] { "fixture:", "FIXTURE" });
            _rule.ProtocolProgId = "Demo.Protocol";
            _memory.Missing = true;
            Assert.True(Check().Succeeded);
            Assert.Equal(1, _memory.Reads);
            Assert.Contains(@"\UrlAssociations\fixture\", Assert.Single(_memory.Events).KeyPath);
        }

        [Fact]
        public void MissingAndInaccessibleUsersDoNotPreventChecksForAnotherAccount()
        {
            _profiles.Users = new[] { "missing", "denied", "alice", "ALICE" };
            var result = Check();
            Assert.True(result.IsPartial);
            Assert.Equal(3, result.Coverage.Targeted);
            Assert.Equal(1, result.Coverage.Processed);
            Assert.Equal(1, result.Coverage.Failed);
            Assert.Equal(1, result.Coverage.Skipped);
            Assert.Equal(2, _memory.Events.Count);
            Assert.Equal("failed", _memory.Events[0].Result);
            Assert.StartsWith(@"HKEY_USERS\alice\", _memory.Events[1].KeyPath);
        }

        [Theory]
        [InlineData(RuleAction.Delete)]
        [InlineData(RuleAction.WritePolicy)]
        [InlineData((RuleAction)999)]
        public void UnknownActionsCannotFallThroughToRestore(RuleAction action)
        {
            _rule.Action = action;
            Assert.False(Check().Succeeded);
            Assert.Equal(0, _memory.Reads);
        }

        [Fact]
        public void DisabledMonitoringDoesNotReadOrLog()
        {
            _memory.Settings.MonitoringEnabled = false;
            Assert.True(Check().Succeeded);
            Assert.Equal(0, _memory.Reads);
            Assert.Empty(_memory.Events);
        }

        [Theory]
        [InlineData(RuleAction.LogOnly, 80)]
        [InlineData(RuleAction.Restore, 500)]
        public void OnlyReadOnlyAssociationsUseShortObservationWindow(RuleAction action, int expected)
        {
            _rule.Action = action;
            var delays = new List<int>();
            using (var queue = new WatchDispatch((r,h) => { }, null,
                (delay, callback) => { delays.Add(delay); return new System.IO.MemoryStream(); }))
            {
                for (var i = 0; i < 38; i++) queue.For(_rule, null)();
                Assert.Equal(expected, Assert.Single(delays));
            }
        }

        [Fact]
        public void SingleProtocolNotificationDoesNotReportOtherTargetsOrAccounts()
        {
            _profiles.Users = new[] { "alice", "alice2", "denied" };
            _rule.Protocols.AddRange(new[] { "one", "two", "three" });
            _rule.ProtocolProgId = "Demo.Protocol";
            _memory.Missing = true;
            var path = @"HKEY_USERS\alice\Software\Microsoft\Windows\Shell\Associations\UrlAssociations\two";
            var handler = new DefaultAppHandler(new ModuleContext
            {
                Registry = _memory, Log = _memory, GetUserScope = () => _profiles
            }).ForObservation(new HashSet<string>(StringComparer.OrdinalIgnoreCase) { path.ToUpperInvariant() });
            var result = handler.Handle(_rule, ChangeOrigin.Watcher);
            Assert.True(result.Succeeded);
            Assert.Equal(1, result.Coverage.Targeted);
            Assert.Equal(1, _memory.Reads);
            Assert.Equal(path + @"\UserChoice", Assert.Single(_memory.Events).KeyPath);
            Assert.Equal(0, _profiles.Opens);
            Assert.Equal(0, _memory.Writes);
        }

        [Fact]
        public void CoalescedAndOverdueWindowsEachOwnTheirChangedPaths()
        {
            _profiles.Users = new[] { "alice", "bob" };
            _rule.Extensions.Add(".other");
            var handler = new DefaultAppHandler(new ModuleContext
            {
                Registry = _memory, Log = _memory, GetUserScope = () => _profiles
            });
            var ticks = new Queue<Action>();
            long now = 0;
            int passes = 0;
            Action trailing = null;
            using (var dispatch = new WatchDispatch((rule, h) =>
            {
                passes++;
                if (passes == 1)
                {
                    trailing();
                    now += 80;
                    ticks.Dequeue()();
                }
                h.Handle(rule, ChangeOrigin.Watcher);
            }, null, (delay, tick) => { ticks.Enqueue(tick); return new System.IO.MemoryStream(); }, () => now))
            {
                var alice = dispatch.For(_rule, handler, @"HKEY_USERS\alice\Software\Classes\.demo");
                var bob = dispatch.For(_rule, handler, @"HKEY_USERS\bob\Software\Classes\.other");
                trailing = dispatch.For(_rule, handler, @"HKEY_USERS\bob\Software\Classes\.demo");
                alice();
                now = 30;
                ticks.Dequeue()(); // early tick, must retain the first target
                bob();
                alice();
                now = 80;
                ticks.Dequeue()();
            }
            Assert.Equal(2, passes);
            Assert.Equal(3, _memory.Reads);
            Assert.Equal(3, _memory.Events.Count);
            Assert.Contains(@"\alice\", _memory.Events[0].KeyPath);
            Assert.Contains(@"\.other\", _memory.Events[1].KeyPath);
            Assert.Contains(@"\bob\", _memory.Events[2].KeyPath);
            Assert.Contains(@"\.demo\", _memory.Events[2].KeyPath);
            Assert.Equal(0, _memory.Writes);
        }

        private sealed class Profiles : UserScope
        {
            internal int Opens;
            internal string[] Users = { "alice" };
            public override IReadOnlyList<string> Sids => Users;
            public override Microsoft.Win32.RegistryKey OpenHive(string sid, bool writable = false)
            {
                Opens++;
                throw new InvalidOperationException("No hive access");
            }
        }

        private sealed class Memory : IRegistryAccess, IChangeLogStore
        {
            internal int Reads, Writes;
            internal bool Missing;
            internal readonly AppSettings Settings = new AppSettings();
            internal readonly List<ChangeLogEntry> Events = new List<ChangeLogEntry>();
            public bool KeyExists(string path) => !path.EndsWith(@"\missing", StringComparison.Ordinal);
            public RegistryValueData ReadValue(string path, string name)
            {
                Reads++;
                if (path.StartsWith(@"HKEY_USERS\denied\", StringComparison.Ordinal))
                    throw new UnauthorizedAccessException();
                if (Missing && name == "ProgId") return RegistryValueData.Missing(path, name);
                return new RegistryValueData
                {
                    KeyPath = path, Name = name, Exists = true, Kind = "String",
                    Data = name == "" ? "Demo.Test" : "Demo.Other"
                };
            }

            public void WriteValue(string path, string name, string kind, string data) => Writes++;
            public void EnsureKey(string path) => Writes++;
            public void DeleteValue(string path, string name) => Writes++;
            public void DeleteKey(string path, bool recursive) => Writes++;
            public IReadOnlyList<string> EnumerateSubKeys(string path, bool recursive) => throw new NotSupportedException();
            public IReadOnlyList<RegistryValueData> EnumerateValues(string path) => throw new NotSupportedException();
            public event Action<ChangeLogEntry> Appended { add { } remove { } }
            public long LastId => Events.Count;
            public void Append(ChangeLogEntry entry) => Events.Add(entry);
            public IReadOnlyList<ChangeLogEntry> Query(int max, Guid? ruleId) => throw new NotSupportedException();
            public IReadOnlyList<ChangeLogEntry> QueryAfter(long afterId, int max) => throw new NotSupportedException();
            public int Maintenance(DateTime cutoffUtc, int maxKeep) => throw new NotSupportedException();
            public void Clear() => throw new NotSupportedException();
            public void Flush() { }
        }
    }
}
