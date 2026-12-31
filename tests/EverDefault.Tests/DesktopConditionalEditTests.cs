using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EverDefault.App;
using EverDefault.App.Services;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopConditionalEditTests
    {
        [Theory]
        [InlineData(true)]
        [InlineData(false)]
        public async Task BatchPauseAndResumePairOnlyChangedRulesWithDisplayedOriginals(bool pause)
        {
            var oldUntil = new DateTime(2040, 3, 4, 10, 0, 0, DateTimeKind.Utc);
            var newUntil = oldUntil.AddHours(1);
            var originals = new RuleBase[]
            {
                new NameSpaceRule { Name = "active" },
                new NameSpaceRule { Name = "disabled", Enabled = false, PausedUntilUtc = oldUntil },
                new NameSpaceRule { Name = "paused", PausedUntilUtc = oldUntil }
            };
            var changes = pause ? ProtectionCommands.PauseRules(originals, newUntil)
                                : ProtectionCommands.ResumeRules(originals);
            changes.Reverse(); // Pair by ID even when the view is sorted differently.
            var host = new Connection();

            var reply = await ProtectionEdits.SaveAsync(host, changes, originals);
            Assert.True(reply.Success);
            var change = Assert.Single(host.Changes);
            Assert.Equal(RuleChangeKind.Save, change.Kind);
            Assert.False(change.RequireConflict);
            Assert.Equal(2, change.Items.Count);
            Assert.DoesNotContain(change.Items, item => item.Id == originals[pause ? 1 : 0].Id);
            foreach (var item in change.Items)
            {
                var original = originals.Single(r => r.Id == item.Id);
                Assert.False(item.ExpectMissing);
                Assert.Equal(RuleChange.Fingerprint(original), item.Expected);
                Assert.Equal(pause ? newUntil : (DateTime?)null, item.Value.PausedUntilUtc);
            }
            Assert.Null(originals[0].PausedUntilUtc);
            Assert.Equal(oldUntil, originals[2].PausedUntilUtc);
        }

        [Fact]
        public async Task StaleGroupToggleDoesNotRetryOrMutateTheOriginalRows()
        {
            var originals = new RuleBase[] { new NameSpaceRule(), new NameSpaceRule() };
            var changes = RuleClone.CloneAll(originals);
            foreach (var rule in changes) rule.Enabled = false;
            var host = new Connection { Reply = IpcResponse.Fail(RuleChange.ConflictMessage) };
            var result = await ProtectionEdits.SaveAsync(host, changes, originals);

            Assert.False(result.Success);
            var request = Assert.Single(host.Changes);
            Assert.Equal(originals.Select(r => r.Id), request.Items.Select(i => i.Id));
            Assert.All(request.Items, item => Assert.False(item.Value.Enabled));
            Assert.All(originals, rule => Assert.True(rule.Enabled));
        }

        [Fact]
        public async Task MissingOrDuplicateOriginalCannotBecomeAnUnconditionalCreate()
        {
            var host = new Connection();
            var original = new NameSpaceRule();
            var changes = new List<RuleBase> { RuleClone.Clone(original) };
            var missing = await ProtectionEdits.SaveAsync(host, changes, new[] { new NameSpaceRule() });
            var duplicate = await ProtectionEdits.SaveAsync(host, changes, new[] { original, original });
            Assert.False(missing.Success);
            Assert.False(duplicate.Success);
            Assert.Empty(host.Changes);
        }

        [Fact]
        public void GroupDeleteChecksTheWholeSelectionInOnePass()
        {
            var expected = Enumerable.Range(0, 1000).Select(_ => new NameSpaceRule()).ToList();
            var rows = expected.Select(rule => new RuleRow(rule)).Reverse().ToList();
            var visited = 0;
            Assert.True(ProtectionEdits.StillCurrent(expected, rows.Select(row => { visited++; return row; })));
            Assert.Equal(rows.Count, visited);
            Assert.False(ProtectionEdits.StillCurrent(expected, rows.Skip(1)));
            var replacement = RuleClone.Clone(rows[0].Rule);
            replacement.Enabled = false;
            rows[0].Update(replacement);
            Assert.False(ProtectionEdits.StillCurrent(expected, rows));
        }

        private sealed class Connection : IAppConnection
        {
            internal readonly List<RuleChange> Changes = new List<RuleChange>();
            internal IpcResponse Reply = IpcResponse.Ok();
            public bool ServiceRunning => true;
            public void Refresh() { }

            public Task<IpcResponse> SendAsync(string command, object payload)
            {
                Assert.Equal(IpcProtocol.CommandChangeRules, command);
                Changes.Add(RuleChange.Parse(PipeJson.Serialize(payload)));
                return Task.FromResult(Reply);
            }
        }
    }
}
