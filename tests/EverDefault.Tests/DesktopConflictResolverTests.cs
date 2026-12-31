using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EverDefault.App;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopConflictResolverTests
    {
        private readonly RuleBase _a = new NameSpaceRule { Name = "A" };
        private readonly RuleBase _b = new NameSpaceRule { Name = "B" };

        [Fact]
        public async Task SavingACopyResolvesBothRowsOfThePair()
        {
            var disabled = RuleClone.Clone(_a);
            disabled.Enabled = false;
            var host = new Connection(Pair(), Ok(), Snapshot(new[] { disabled, _b }));
            var dialog = Open(host);

            Assert.Null(await dialog.DisableAsync(dialog.Rows[0]));
            Assert.True(_a.Enabled);
            Assert.True(_b.Enabled);
            Assert.False(host.Saved.Enabled);
            Assert.Equal(_a.Id, host.Saved.Id);
            Assert.Equal(_a.UpdatedUtc, host.Saved.UpdatedUtc);
            Assert.Empty(dialog.Rows);
            Assert.Equal(RuleChangeKind.Save, host.Change.Kind);
            Assert.True(host.Change.RequireConflict);
            var item = Assert.Single(host.Change.Items);
            Assert.Equal(_a.Id, item.Id);
            Assert.False(item.ExpectMissing);
            Assert.Equal(RuleChange.Fingerprint(_a), item.Expected);
            Assert.Equal(new[] { IpcProtocol.CommandGetRules, IpcProtocol.CommandChangeRules,
                IpcProtocol.CommandGetRules }, host.Commands);
        }

        [Fact]
        public async Task RemainingConflictsComeFromTheNewSnapshotOnly()
        {
            var c = new NameSpaceRule { Name = "C" };
            var d = new NameSpaceRule { Name = "D" };
            var host = new Connection(Pair(), Ok(), Snapshot(new[] { _b, c, d }, c, d));
            var dialog = Open(host);
            var old = dialog.Rows[1];

            Assert.Null(await dialog.DisableAsync(dialog.Rows[0]));
            Assert.Equal(new[] { "C", "D" }, dialog.Rows.Select(r => r.Title));
            Assert.False(dialog.CanDisable(old));
            Assert.True(dialog.CanDisable(dialog.Rows[0]));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AChangedRuleOrResolvedConflictIsNotOverwritten(bool renamed)
        {
            var latest = RuleClone.Clone(_a);
            var all = new[] { latest, _b };
            if (renamed) latest.Name = "Updated";
            var host = new Connection(renamed ? Snapshot(all, latest, _b) : Snapshot(all));
            var dialog = Open(host);
            var old = dialog.Rows[0];

            Assert.Contains("未停用", await dialog.DisableAsync(old));
            Assert.Null(host.Saved);
            Assert.Single(host.Commands);
            Assert.False(dialog.CanDisable(old));
            if (renamed) Assert.Equal("Updated", dialog.Rows[0].Title);
            else Assert.Empty(dialog.Rows);
        }

        [Theory]
        [InlineData("rejected")]
        [InlineData("null")]
        [InlineData("timeout")]
        public async Task SaveFailuresDoNotMutateThePublishedSnapshotOrPermitBlindRetries(string failure)
        {
            var reply = failure == "timeout" ? Task.FromException<IpcResponse>(new TimeoutException()) :
                Task.FromResult(failure == "null" ? null : IpcResponse.Fail("rejected"));
            var host = new Connection(Pair(), reply);
            var dialog = Open(host);
            var old = dialog.Rows[0];

            Assert.Contains("未能确认", await dialog.DisableAsync(old));
            Assert.True(_a.Enabled);
            Assert.False(host.Saved.Enabled);
            Assert.Equal(new[] { IpcProtocol.CommandGetRules, IpcProtocol.CommandChangeRules }, host.Commands);
            Assert.False(dialog.CanDisable(old));
            Assert.Empty(dialog.Rows);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("bad-json")]
        [InlineData("{\"Rules\":[]}")]
        [InlineData("{\"ConflictingRuleIds\":[]}")]
        public async Task UnconfirmedRefreshAfterSuccessfulSaveRetiresTheOldList(string payload)
        {
            var host = new Connection(Pair(), Ok(), Ok(payload));
            var dialog = Open(host);
            var remaining = dialog.Rows[1];

            Assert.Contains("无法刷新冲突", await dialog.DisableAsync(dialog.Rows[0]));
            Assert.False(dialog.CanDisable(remaining));
            Assert.Empty(dialog.Rows);
            Assert.True(_b.Enabled);
        }

        [Fact]
        public async Task SecondClickAndClosingDuringPreflightCannotSubmitAnything()
        {
            var read = new TaskCompletionSource<IpcResponse>();
            var host = new Connection(read.Task);
            var dialog = Open(host);
            var first = dialog.DisableAsync(dialog.Rows[0]);
            await dialog.DisableAsync(dialog.Rows[1]);
            dialog.Close();
            read.SetResult(await Pair());

            Assert.Null(await first);
            Assert.Single(host.Commands);
            Assert.Null(host.Saved);
        }

        [Fact]
        public async Task ClosingDuringSaveRefreshesTheOwnerWithoutUpdatingTheClosedDialog()
        {
            var write = new TaskCompletionSource<IpcResponse>();
            var host = new Connection(Pair(), write.Task);
            var dialog = Open(host);
            var pending = dialog.DisableAsync(dialog.Rows[0]);
            await Task.WhenAny(pending, host.Saving.Task);
            Assert.NotNull(host.Saved);
            Assert.False(dialog.CanDisable(dialog.Rows[1]));
            dialog.Close();
            write.SetResult(IpcResponse.Ok());

            Assert.Null(await pending);
            Assert.Equal(1, host.RefreshCount);
            Assert.Equal(2, host.Commands.Count);
            Assert.False(dialog.CanDisable(dialog.Rows[1]));
        }

        private ConflictResolution Open(Connection host) =>
            new ConflictResolution(host, new[] { _a, _b }, new[] { _a.Id, _b.Id });

        private Task<IpcResponse> Pair() => Snapshot(new[] { _a, _b }, _a, _b);

        private static Task<IpcResponse> Ok(string payload = null) => Task.FromResult(IpcResponse.Ok(payload));

        private static Task<IpcResponse> Snapshot(RuleBase[] rules, params RuleBase[] conflicts) =>
            Ok(RuleCodec.SerializeObject(new RuleListResult
            {
                Rules = rules.ToList(),
                ConflictingRuleIds = conflicts.Select(r => r.Id).ToList()
            }));

        private sealed class Connection : IAppConnection
        {
            private readonly Queue<Task<IpcResponse>> _responses;
            internal readonly List<string> Commands = new List<string>();
            internal readonly TaskCompletionSource<bool> Saving = new TaskCompletionSource<bool>();
            internal RuleChange Change;
            internal RuleBase Saved;
            internal int RefreshCount;
            public bool ServiceRunning => true;
            public void Refresh() => RefreshCount++;

            internal Connection(params Task<IpcResponse>[] responses)
            {
                _responses = new Queue<Task<IpcResponse>>(responses);
            }

            public Task<IpcResponse> SendAsync(string command, object payload)
            {
                Commands.Add(command);
                if (command == IpcProtocol.CommandChangeRules)
                {
                    Change = RuleChange.Parse(PipeJson.Serialize(payload));
                    Saved = Change.Items.Single().Value;
                    Saving.TrySetResult(true);
                }
                return _responses.Dequeue();
            }
        }
    }
}
