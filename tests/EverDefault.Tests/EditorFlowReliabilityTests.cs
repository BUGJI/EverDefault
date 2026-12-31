using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using EverDefault.App;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class EditorFlowReliabilityTests
    {
        private static CustomRegistryRule Draft(string name = "example")
        {
            return new CustomRegistryRule
            {
                Name = name, Enabled = false, Action = RuleAction.LogOnly, OnMismatch = RuleAction.LogOnly
            };
        }

        private static Task<IpcResponse> Snapshot(params RuleBase[] rows)
        {
            var result = new RuleListResult { Rules = new List<RuleBase>(rows) };
            return Task.FromResult(IpcResponse.Ok(RuleCodec.SerializeObject(result)));
        }

        [Fact]
        public void SelectionAfterPromptUsesTheCurrentVisibleRow()
        {
            var selected = new RuleRow(Draft("old"));
            var visible = new List<RuleRow> { new RuleRow(Draft("other")), selected };
            var requested = selected.Rule.Id;
            var latest = Draft("new");
            latest.Id = requested;
            // A poll may replace the list and its ordering during the modal prompt.
            visible.Clear();
            visible.Add(new RuleRow(latest));
            Assert.Same(latest, RuleDraft.FindRow(visible, requested).Rule);
            visible.Clear();
            Assert.Null(RuleDraft.FindRow(visible, requested));
            Assert.Null(RuleDraft.FindRow(visible, null));
        }

        [Fact]
        public void ConfirmedRecreationCannotBeDeletedWithThePreviousDraftToken()
        {
            var original = Draft();
            var draft = RuleClone.Clone(original);
            RuleDraft.SetCreationTime(draft, original, null, original.CreatedUtc);
            Assert.Equal(original.Id, draft.Id);
            Assert.False(RuleDraft.StillCurrent(original, draft, true));
            Assert.NotEqual(RuleChange.Fingerprint(original), RuleChange.Fingerprint(draft));

            var retry = RuleClone.Clone(original);
            RuleDraft.SetCreationTime(retry, original, draft, DateTime.UtcNow);
            Assert.Equal(RuleChange.Fingerprint(draft), RuleChange.Fingerprint(retry));
        }

        [Fact]
        public void ConfirmedTargetMustNotChangeDuringThePrompt()
        {
            var original = Draft();
            var row = new RuleRow(original);
            var replacement = Draft();
            replacement.Id = original.Id;
            replacement.CreatedUtc = original.CreatedUtc;
            replacement.UpdatedUtc = original.UpdatedUtc.AddMinutes(1);
            row.Update(replacement);
            Assert.True(RuleDraft.StillCurrent(original, row.Rule, true));
            replacement.CreatedUtc = original.CreatedUtc.AddSeconds(1);
            Assert.False(RuleDraft.StillCurrent(original, row.Rule, true));
            replacement.CreatedUtc = original.CreatedUtc;
            replacement.Enabled = true;
            Assert.False(RuleDraft.StillCurrent(original, row.Rule, true));
            Assert.False(RuleDraft.StillCurrent(original, null, true));
            Assert.False(RuleDraft.StillCurrent(original, original, false));
            Assert.False(RuleDraft.StillCurrent(null, original, true));
            Assert.True(RuleDraft.StillCurrent(null, null, true));
        }

        [Fact]
        public async Task LostSaveAcknowledgementRecoversTheSameDraftWithoutAnotherId()
        {
            var draft = new NewRuleDraft();
            var first = Draft();
            var reads = 0;
            Func<Task<IpcResponse>> read = () =>
            {
                reads++;
                return Snapshot(Draft("unrelated"), first);
            };
            Assert.Null(await draft.PrepareSaveAsync(first, read));
            Assert.Equal(0, reads);
            var retry = Draft();
            var saved = await draft.PrepareSaveAsync(retry, read);
            Assert.Equal(1, reads);
            Assert.Equal(first.Id, retry.Id);
            Assert.True(RuleDraft.SameContent(saved, retry));
            var changed = Draft("edited again");
            saved = await draft.PrepareSaveAsync(changed, read);
            Assert.Equal(first.Id, changed.Id);
            Assert.False(RuleDraft.SameContent(saved, changed));
        }

        [Fact]
        public async Task MissingRuleCanRetryWithOriginalIdButNewDraftGetsAnother()
        {
            var draft = new NewRuleDraft();
            var first = Draft();
            var retry = Draft();
            var next = Draft();
            Assert.Null(await draft.PrepareSaveAsync(first, () => Snapshot()));
            Assert.Null(await draft.PrepareSaveAsync(retry, () => Snapshot()));
            Assert.Equal(first.Id, retry.Id);
            Assert.Null(await new NewRuleDraft().PrepareSaveAsync(next, () => Snapshot()));
            Assert.NotEqual(first.Id, next.Id);
        }

        [Fact]
        public async Task IncompleteRetrySnapshotCannotBeMistakenForMissingRule()
        {
            var draft = new NewRuleDraft();
            var first = Draft();
            await draft.PrepareSaveAsync(first, () => Snapshot());
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                draft.PrepareSaveAsync(Draft(), () => Task.FromResult(IpcResponse.Fail("offline"))));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                draft.PrepareSaveAsync(Draft(), () => Task.FromResult(IpcResponse.Ok(null))));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                draft.PrepareSaveAsync(Draft(), () => Task.FromResult(IpcResponse.Ok("{}"))));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                draft.PrepareSaveAsync(Draft(), () => Task.FromResult(IpcResponse.Ok("{\"Rules\":null}"))));
            await Assert.ThrowsAsync<InvalidDataException>(() =>
                draft.PrepareSaveAsync(Draft(), () => Task.FromResult(IpcResponse.Ok("{\"Rules\":[null]}"))));
            Assert.Equal(first.Id, (await draft.PrepareSaveAsync(Draft(), () => Snapshot(first))).Id);
        }
    }
}
