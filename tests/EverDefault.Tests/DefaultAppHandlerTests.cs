using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Core.Storage;
using EverDefault.Registry;
using EverDefault.Registry.Users;
using EverDefault.Service.Modules;
using Microsoft.Win32;
using Win32Registry = Microsoft.Win32.Registry;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DefaultAppHandlerTests
    {
        private sealed class FakeLogStore : IChangeLogStore
        {
            public readonly List<ChangeLogEntry> Entries = new List<ChangeLogEntry>();

            public event Action<ChangeLogEntry> Appended;

            public long LastId
            {
                get { return Entries.Count; }
            }

            public void Append(ChangeLogEntry entry)
            {
                Entries.Add(entry);
                var handler = Appended;
                if (handler != null)
                    handler(entry);
            }

            public IReadOnlyList<ChangeLogEntry> Query(int max = 500, Guid? ruleId = null)
            {
                return Entries.Take(max).ToList();
            }

            public IReadOnlyList<ChangeLogEntry> QueryAfter(long afterId, int max)
            {
                return Entries.Skip((int)afterId).Take(max).ToList();
            }

            public int Maintenance(DateTime cutoffUtc, int maxKeep)
            {
                return 0;
            }

            public void Clear()
            {
                Entries.Clear();
            }

            public void Flush()
            {
            }
        }

        private enum HiveBehavior
        {
            Success,
            Skip,
            AccessDenied
        }

        private sealed class FakeUserScope : UserScope
        {
            private readonly List<string> _sids;
            private readonly Dictionary<string, HiveBehavior> _behaviors;
            private readonly string _rootRelative;

            public FakeUserScope(IEnumerable<string> sids, Dictionary<string, HiveBehavior> behaviors, string rootRelative)
            {
                _sids = sids.ToList();
                _behaviors = behaviors;
                _rootRelative = rootRelative;
            }

            public override IReadOnlyList<string> Sids
            {
                get { return _sids; }
            }

            public override RegistryKey OpenHive(string sid, bool writable = false)
            {
                HiveBehavior behavior;
                if (!_behaviors.TryGetValue(sid, out behavior))
                    behavior = HiveBehavior.Skip;

                if (behavior == HiveBehavior.AccessDenied)
                    throw new UnauthorizedAccessException("denied for " + sid);

                if (behavior == HiveBehavior.Skip)
                    return null;

                return Win32Registry.CurrentUser.OpenSubKey(_rootRelative, writable);
            }
        }

        private static string CreateFakeHive()
        {
            var relative = @"Software\EverDefault.Tests\" + Guid.NewGuid().ToString("N");
            var userChoicePath = relative + "\\" + RegistryPaths.FileExts + @"\.pdf\UserChoice";
            using (var key = Win32Registry.CurrentUser.CreateSubKey(userChoicePath))
            {
                key.SetValue("ProgId", "Test.ProgId", RegistryValueKind.String);
                key.SetValue("Hash", "AAAAAAA=", RegistryValueKind.String);
            }

            return relative;
        }

        private static DefaultAppRule BuildRule()
        {
            return new DefaultAppRule
            {
                Name = "PDF",
                Extensions = new List<string> { ".pdf" },
                ProgId = "Test.ProgId",
                ManageOpenWith = false,
                ManageFileAssociation = false
            };
        }

        private static DefaultAppHandler BuildHandler(
            UserScope scope,
            FakeLogStore log,
            List<string> traces = null)
        {
            var ctx = new ModuleContext
            {
                GetUserScope = () => scope,
                Log = log,
                Trace = message => { if (traces != null) traces.Add(message); },
                GetSettings = () => new AppSettings { MonitoringEnabled = true }
            };
            return new DefaultAppHandler(ctx);
        }

        [Fact]
        public void Handle_NoLoadedHives_ReportsZeroCoverageSuccess()
        {
            var log = new FakeLogStore();
            var scope = new FakeUserScope(
                new string[0],
                new Dictionary<string, HiveBehavior>(),
                null);
            var handler = BuildHandler(scope, log);

            var outcome = handler.Handle(BuildRule(), ChangeOrigin.Manual);

            Assert.True(outcome.Succeeded);
            Assert.NotNull(outcome.Coverage);
            Assert.Equal(0, outcome.Coverage.Targeted);
            Assert.Equal(0, outcome.Coverage.Processed);
            Assert.Equal(0, outcome.Coverage.Skipped);
            Assert.Equal(0, outcome.Coverage.Failed);
        }

        [Fact]
        public void Handle_AllTargetedHivesProcessed_ReportsSuccess()
        {
            var rootRelative = CreateFakeHive();
            try
            {
                var log = new FakeLogStore();
                var scope = new FakeUserScope(
                    new[] { "S-1-5-21-1-1-1-1001", "S-1-5-21-1-1-1-1002" },
                    new Dictionary<string, HiveBehavior>
                    {
                        { "S-1-5-21-1-1-1-1001", HiveBehavior.Success },
                        { "S-1-5-21-1-1-1-1002", HiveBehavior.Success }
                    },
                    rootRelative);

                var outcome = BuildHandler(scope, log).Handle(BuildRule(), ChangeOrigin.Manual);

                Assert.True(outcome.Succeeded);
                Assert.Equal(2, outcome.Coverage.Targeted);
                Assert.Equal(2, outcome.Coverage.Processed);
                Assert.Equal(0, outcome.Coverage.Skipped);
                Assert.Equal(0, outcome.Coverage.Failed);
                Assert.Empty(outcome.Coverage.Issues);
            }
            finally
            {
                try { Win32Registry.CurrentUser.DeleteSubKeyTree(rootRelative, false); } catch { }
            }
        }

        [Fact]
        public void Handle_MixedSuccessAndSkipped_ReportsPartialWithSidAndReason()
        {
            var rootRelative = CreateFakeHive();
            try
            {
                const string okSid = "S-1-5-21-1-1-1-2001";
                const string skippedSid = "S-1-5-21-1-1-1-2002";
                var log = new FakeLogStore();
                var traces = new List<string>();
                var scope = new FakeUserScope(
                    new[] { okSid, skippedSid },
                    new Dictionary<string, HiveBehavior>
                    {
                        { okSid, HiveBehavior.Success },
                        { skippedSid, HiveBehavior.Skip }
                    },
                    rootRelative);

                var outcome = BuildHandler(scope, log, traces).Handle(BuildRule(), ChangeOrigin.Manual);

                Assert.False(outcome.Succeeded);
                Assert.True(outcome.IsPartial);
                Assert.Equal(1, outcome.Coverage.Processed);
                Assert.Equal(1, outcome.Coverage.Skipped);
                Assert.Equal(0, outcome.Coverage.Failed);
                var issue = Assert.Single(outcome.Coverage.Issues);
                Assert.Equal(skippedSid, issue.Sid);
                Assert.Equal("hive-not-loaded", issue.Reason);
                Assert.Contains(skippedSid, outcome.Error);
                Assert.Contains(log.Entries, e => e.Message != null
                    && e.Message.Contains(skippedSid)
                    && e.Message.Contains("not loaded"));
                Assert.Contains(traces, t => t.Contains(skippedSid));
            }
            finally
            {
                try { Win32Registry.CurrentUser.DeleteSubKeyTree(rootRelative, false); } catch { }
            }
        }

        [Fact]
        public void Handle_AccessFailure_ReportsFailedCoverageWithSid()
        {
            var rootRelative = CreateFakeHive();
            try
            {
                const string okSid = "S-1-5-21-1-1-1-3001";
                const string deniedSid = "S-1-5-21-1-1-1-3002";
                var log = new FakeLogStore();
                var scope = new FakeUserScope(
                    new[] { okSid, deniedSid },
                    new Dictionary<string, HiveBehavior>
                    {
                        { okSid, HiveBehavior.Success },
                        { deniedSid, HiveBehavior.AccessDenied }
                    },
                    rootRelative);

                var outcome = BuildHandler(scope, log).Handle(BuildRule(), ChangeOrigin.Manual);

                Assert.False(outcome.Succeeded);
                Assert.False(outcome.IsPartial);
                Assert.Equal(1, outcome.Coverage.Processed);
                Assert.Equal(1, outcome.Coverage.Failed);
                var issue = Assert.Single(outcome.Coverage.Issues);
                Assert.Equal(deniedSid, issue.Sid);
                Assert.Equal("access-failed", issue.Reason);
                Assert.Contains(log.Entries, e => e.Message != null
                    && e.Message.Contains(deniedSid)
                    && e.Message.Contains("could not be opened"));
            }
            finally
            {
                try { Win32Registry.CurrentUser.DeleteSubKeyTree(rootRelative, false); } catch { }
            }
        }
    }
}
