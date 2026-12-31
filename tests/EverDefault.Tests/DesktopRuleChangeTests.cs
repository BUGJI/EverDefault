using System;
using System.IO;
using System.Threading.Tasks;
using EverDefault.App;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Newtonsoft.Json;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopRuleChangeTests
    {
        private static RuleChange Decode(RuleChange change) =>
            RuleChange.Parse(PipeFraming.Serialize(change));

        [Fact]
        public void WireRoundtripPreservesEditedAndNewRulesAndDoesNotModifyTheOriginal()
        {
            var old = new DefaultAppRule { Extensions = { ".one" }, Name = "原始" };
            var update = (DefaultAppRule)RuleClone.Clone(old);
            update.Extensions.Add(".two");
            var other = new CustomRegistryRule { Name = "2026-01-01T00:00:00Z" };
            var change = Decode(RuleChange.Save(new RuleBase[] { update, other }, new[] { old }, run: true));
            Assert.Equal(RuleChangeKind.SaveAndRun, change.Kind);
            Assert.False(change.Items[0].ExpectMissing);
            Assert.Equal(RuleChange.Fingerprint(old), change.Items[0].Expected);
            Assert.NotEqual(RuleChange.Fingerprint(update), change.Items[0].Expected);
            Assert.Equal(update.Extensions, Assert.IsType<DefaultAppRule>(change.Items[0].Value).Extensions);
            Assert.Single(old.Extensions);
            Assert.True(change.Items[1].ExpectMissing);
            Assert.Null(change.Items[1].Expected);
            Assert.Equal(other.Name, Assert.IsType<CustomRegistryRule>(change.Items[1].Value).Name);
        }

        [Fact]
        public void OnlyTheStoresAutomaticUpdateTimeCanDriftBetweenEdits()
        {
            var original = new DefaultAppRule { Extensions = { ".doc" } };
            var after = (DefaultAppRule)RuleClone.Clone(original);
            var time = after.UpdatedUtc = original.UpdatedUtc.AddMinutes(1);
            var token = RuleChange.Fingerprint(original);
            Assert.Equal(token, RuleChange.Fingerprint(after));
            Assert.Equal(time, after.UpdatedUtc);
            after.CreatedUtc = original.CreatedUtc.AddSeconds(1);
            Assert.NotEqual(token, RuleChange.Fingerprint(after));
            after.CreatedUtc = original.CreatedUtc;
            after.PausedUntilUtc = time;
            Assert.NotEqual(token, RuleChange.Fingerprint(after));
            after.PausedUntilUtc = null;
            after.Extensions.Add(".docx");
            Assert.NotEqual(token, RuleChange.Fingerprint(after));
        }

        [Fact]
        public void InvalidPreconditionsTargetsAndCommandCombinationsFailBeforeDispatch()
        {
            var rule = new DefaultAppRule();
            var save = RuleChange.Save(new[] { rule }, new[] { rule });
            var item = Assert.Single(save.Items);
            item.Id = Guid.NewGuid();
            Assert.Throws<InvalidDataException>(() => Decode(save));
            item.Id = rule.Id;
            item.ExpectMissing = true;
            Assert.Throws<InvalidDataException>(() => Decode(save));
            item.ExpectMissing = false;
            item.Expected = null;
            Assert.Throws<InvalidDataException>(() => Decode(save));
            item.Expected = RuleChange.Fingerprint(rule);
            save.RequireConflict = true;
            Assert.Throws<InvalidDataException>(() => Decode(save)); // still enabled
            save.RequireConflict = false;
            save.Kind = RuleChangeKind.Delete;
            Assert.Throws<InvalidDataException>(() => Decode(save)); // value on delete
            Assert.Throws<InvalidDataException>(() => Decode(RuleChange.Delete(new[] { rule, rule })));
            Assert.Throws<InvalidDataException>(() => Decode(RuleChange.Delete(Array.Empty<RuleBase>())));
            Assert.Throws<InvalidDataException>(() => Decode(RuleChange.RunAll(null)));
            Assert.Throws<InvalidDataException>(() => Decode(RuleChange.RunSaved(new[] { rule.Id },
                new RuleChangeReceipt { StartedUtc = DateTime.UtcNow })));
            Assert.Throws<InvalidDataException>(() => Decode(RuleChange.RunSaved(Array.Empty<Guid>(),
                new RuleChangeReceipt { StartedUtc = DateTime.UtcNow, RulesRevision = 1 })));
            Assert.ThrowsAny<JsonException>(() => RuleChange.Parse(@"{""Kind"":1,""Kind"":2,""Items"":[]}"));
        }

        [Fact]
        public void LegacyBatchMustContainExplicitAndUniqueIdentities()
        {
            var original = new DefaultAppRule();
            var raw = RuleCodec.Serialize(original);
            var missing = Newtonsoft.Json.Linq.JObject.Parse(raw);
            missing.Remove(nameof(RuleBase.CreatedUtc));
            Assert.Throws<InvalidDataException>(() => RuleChange.ParseLegacySave(
                IpcProtocol.CommandSaveRule, PipeJson.Serialize(missing.ToString())));
            missing = Newtonsoft.Json.Linq.JObject.Parse(raw);
            missing.Remove(nameof(RuleBase.Id));
            Assert.Throws<InvalidDataException>(() => RuleChange.ParseLegacySave(
                IpcProtocol.CommandSaveRule, PipeJson.Serialize(missing.ToString())));
            Assert.Throws<InvalidDataException>(() => RuleChange.ParseLegacySave(
                IpcProtocol.CommandSaveRules, PipeJson.Serialize(new[] { raw, raw })));
            Assert.Throws<InvalidDataException>(() => RuleChange.ParseLegacySave(
                IpcProtocol.CommandRunRule, PipeJson.Serialize(raw)));
        }

        [Fact]
        public void ConditionalCommandUsesExecutionAccess()
        {
            Assert.True(IpcAuthorizationPolicy.IsKnownCommand(IpcProtocol.CommandChangeRules));
            Assert.Equal(IpcCommandAccess.Privileged, IpcAuthorizationPolicy.Classify(IpcProtocol.CommandChangeRules));
        }

        [Theory]
        [InlineData("unknown command: changeRules")]
        [InlineData("access denied")]
        public async Task OldBackendOrPermissionFailureNeverRetriesAnUnconditionalWrite(string error)
        {
            var host = new TestConnection { Error = error };
            var reply = await ConditionalRules.DeleteAsync(host, new[] { new DefaultAppRule() });
            Assert.False(reply.Success);
            Assert.Contains("升级", reply.Error);
            Assert.Equal(1, host.Calls);
            Assert.Equal(IpcProtocol.CommandChangeRules, host.LastCommand);
        }

        [Fact]
        public async Task ClosingDuringPreparationCancelsBeforeSending()
        {
            var host = new TestConnection();
            var reply = await ConditionalRules.SaveAsync(host, new[] { new DefaultAppRule() }, null,
                canSubmit: () => false);
            Assert.False(reply.Success);
            Assert.Equal(0, host.Calls);
        }

        private sealed class TestConnection : IAppConnection
        {
            public bool ServiceRunning => true;
            public int Calls;
            public string Error;
            public string LastCommand;
            public void Refresh() { }

            public Task<IpcResponse> SendAsync(string command, object payload = null)
            {
                Calls++;
                LastCommand = command;
                return Task.FromResult(IpcResponse.Fail(Error));
            }
        }
    }
}
