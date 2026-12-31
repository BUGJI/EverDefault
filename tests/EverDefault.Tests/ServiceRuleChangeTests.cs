using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Core.Os;
using EverDefault.Core.Storage;
using EverDefault.Ipc;
using EverDefault.Service.Hosting;
using EverDefault.Service.Modules;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class ServiceRuleChangeTests
    {
        private static CustomRegistryRule Rule(string name) => new CustomRegistryRule
        {
            Name = name, Mode = RuleMode.Manual, Action = RuleAction.LogOnly,
            KeyPatterns = new List<string> { @"HKCU\Software\EverDefault.Tests" },
            ValueName = name, ExpectedData = name
        };

        private static RuleBase Rename(RuleBase source, string name)
        {
            var copy = RuleClone.Clone(source);
            copy.Name = name;
            return copy;
        }

        private static void Conflicted(IpcResponse response)
        {
            Assert.False(response.Success);
            Assert.Equal(RuleChange.ConflictMessage, response.Error);
        }

        [Fact]
        public async Task TwoClientsWithSameOriginalOnlyCommitOnce()
        {
            var original = Rule("draft");
            var host = new MemoryHost(original);
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<IpcResponse> Client(string name)
            {
                var request = RuleChange.Save(new[] { Rename(original, name) }, new[] { original });
                await start.Task.ConfigureAwait(false);
                return host.Send(request);
            }

            var first = Client("first");
            var second = Client("second");
            start.SetResult(true);
            var replies = await Task.WhenAll(first, second);
            Assert.Single(replies, response => response.Success);
            Conflicted(Assert.Single(replies, response => !response.Success));
            Assert.Equal(1, host.Writes);
            Assert.Equal(replies[0].Success ? "first" : "second", Assert.Single(host.Rows).Name);
        }

        [Fact]
        public void MissingIsCreateOnlyAndUnrelatedEditsDoNotInvalidateTheDraft()
        {
            var original = Rule("draft");
            var host = new MemoryHost(original);
            var added = Rule("new");
            var create = RuleChange.Save(new[] { added }, Array.Empty<RuleBase>());
            Assert.True(host.Send(create).Success);
            Conflicted(host.Send(create));
            var update = RuleChange.Save(new[] { Rename(original, "changed") }, new[] { original });
            Assert.True(host.Send(update).Success);
            Assert.Equal(2, host.Writes);
            Assert.Equal(2, host.Rows.Count);
        }

        [Fact]
        public void OneStaleTargetRejectsEntireSaveDeleteAndRunSelection()
        {
            var a = Rule("a");
            var b = Rule("b");
            var originals = new[] { a, b };
            var host = new MemoryHost(originals);
            var changed = Rename(b, "changed");
            host.LegacySave(new[] { changed });
            Conflicted(host.Send(RuleChange.Save(new[] { Rename(a, "a2"), Rename(b, "b2") }, originals, run: true)));
            Conflicted(host.Send(RuleChange.Delete(originals)));
            Conflicted(host.Send(RuleChange.RunSelected(originals)));
            Assert.Equal(1, host.Writes);
            Assert.Equal(0, host.Runs);
            Assert.Equal("a", host.Rows.Single(rule => rule.Id == a.Id).Name);
            var latest = new[] { a, changed };
            Assert.True(host.Send(RuleChange.RunSelected(latest)).Success);
            Assert.Equal(1, host.Runs);
            var removed = host.Send(RuleChange.Delete(latest));
            Assert.True(removed.Success);
            Assert.Null(removed.Payload);
            Assert.Empty(host.Rows);
            Conflicted(host.Send(RuleChange.Save(latest, latest)));
        }

        [Fact]
        public void DuplicateStoredIdCannotBeUpdatedDeletedOrRunByGuessingOneDefinition()
        {
            var first = Rule("a");
            var host = new MemoryHost(first, Rename(first, "duplicate"));
            Conflicted(host.Send(RuleChange.Save(new[] { Rename(first, "edit") }, new[] { first })));
            Conflicted(host.Send(RuleChange.Delete(new[] { first })));
            Conflicted(host.Send(RuleChange.RunSelected(new[] { first })));
            Assert.Equal(0, host.Writes);
            Assert.Equal(0, host.Runs);
        }

        [Fact]
        public void ResolutionRequiresTargetToStillBeInConflict()
        {
            var first = Rule("first");
            var other = Rule("other");
            other.ValueName = first.ValueName;
            var disabled = RuleClone.Clone(first);
            disabled.Enabled = false;
            var resolve = RuleChange.Save(new[] { disabled }, new[] { first }, requireConflict: true);
            var host = new MemoryHost(first, other);
            host.LegacyDelete(new[] { other.Id });
            Conflicted(host.Send(resolve));
            Assert.True(Assert.Single(host.Rows).Enabled);
            Assert.True(new MemoryHost(first, other).Send(resolve).Success);
        }

        [Fact]
        public void InvalidLastTargetCannotPersistValidPrefix()
        {
            var bad = Rule("bad");
            bad.KeyPatterns.Clear();
            var host = new MemoryHost();
            var reply = host.Send(RuleChange.Save(new[] { Rule("ok"), bad }, Array.Empty<RuleBase>()));
            Assert.False(reply.Success);
            Assert.Equal(RuleTargetValidator.Validate(bad), reply.Error);
            Assert.Empty(host.Rows);
            Assert.Equal(0, host.Writes);
        }

        [Fact]
        public void ConfirmationRequiresSameStartRevisionAndExistingTargets()
        {
            var a = Rule("a");
            var host = new MemoryHost();
            var response = host.Send(RuleChange.Save(new[] { a }, Array.Empty<RuleBase>()));
            Assert.True(response.Success);
            var receipt = PipeJson.Deserialize<RuleChangeReceipt>(response.Payload);
            Assert.Equal(host.StartedUtc, receipt.StartedUtc);
            var request = RuleChange.RunSaved(new[] { a.Id }, receipt);
            Conflicted(host.Send(RuleChange.RunSaved(new[] { Guid.NewGuid() }, receipt)));
            host.StartedUtc = host.StartedUtc.AddSeconds(1);
            Conflicted(host.Send(request));
            host.StartedUtc = receipt.StartedUtc;
            Assert.True(host.Send(request).Success);
            host.LegacySave(new[] { Rename(a, "replacement") });
            Conflicted(host.Send(request));
            Assert.Equal(1, host.Runs);
        }

        [Fact]
        public void SaveAndRunPassesPublishedSnapshotOutsideReloadLock()
        {
            var original = Rule("a");
            var host = new MemoryHost(original);
            var request = RuleChange.Save(new[] { Rename(original, "saved") }, new[] { original }, run: true);
            var reply = host.Send(request);
            Assert.True(reply.Success);
            Assert.Equal(1, PipeJson.Deserialize<RunNowResult>(reply.Payload).Succeeded);
            Assert.Equal("saved", host.Ran.CopyRule(original.Id).Name);
            Assert.Equal(1, host.Writes);
            Assert.Equal(1, host.Runs);
        }

        [Fact]
        public void RunAllUsesConfirmedCatalogOrderAndCountsDisabledRulesAsSkipped()
        {
            var first = Rule("first");
            var disabled = Rule("disabled");
            disabled.Enabled = false;
            var last = Rule("last");
            var host = new MemoryHost(first, disabled, last);
            var response = host.Send(RuleChange.RunAll(host.Receipt()));
            Assert.True(response.Success);
            var result = PipeJson.Deserialize<RunNowResult>(response.Payload);
            Assert.Equal(2, result.Succeeded);
            Assert.Equal(1, result.Skipped);
            Assert.Equal(new[] { first.Id, last.Id }, host.Executed);
            Assert.Equal(0, host.Writes);
        }

        [Fact]
        public void RunAllRejectsRestartOrAnyRuleAddedAfterConfirmation()
        {
            var host = new MemoryHost(Rule("a"));
            var receipt = host.Receipt();
            var request = RuleChange.RunAll(receipt);
            host.StartedUtc = receipt.StartedUtc.AddSeconds(1);
            Conflicted(host.Send(request));
            host.StartedUtc = receipt.StartedUtc;
            host.LegacySave(new[] { Rule("new") });
            Conflicted(host.Send(request));
            Assert.Null(host.Ran);
            Assert.Empty(host.Executed);
        }

        [Fact]
        public void RunAllDoesNotSwitchCatalogBetweenUnlockAndExecution()
        {
            var host = new MemoryHost(Rule("a"));
            host.BeforeRunAll = () => host.LegacySave(new[] { Rule("new") });
            var response = host.Send(RuleChange.RunAll(host.Receipt()));
            Assert.True(response.Success);
            var result = PipeJson.Deserialize<RunNowResult>(response.Payload);
            Assert.False(result.Started);
            Assert.Equal(1, result.Skipped);
            Assert.Empty(host.Executed);
        }

        [Fact]
        public void FailedRefreshAfterCommitRejectsOldCatalogUntilExplicitReload()
        {
            var original = Rule("a");
            var host = new MemoryHost(original) { FailRefresh = true };
            var saved = Rename(original, "saved");
            Assert.Throws<InvalidOperationException>(() => host.LegacySave(new[] { saved }));
            Assert.Equal("saved", Assert.Single(host.Rows).Name);
            Conflicted(host.Send(RuleChange.Delete(new[] { original })));
            Conflicted(host.Send(RuleChange.RunSelected(new[] { original })));
            Assert.Equal(1, host.Writes);
            Assert.Equal(0, host.Runs);
            host.FailRefresh = false;
            host.Reload();
            Conflicted(host.Send(RuleChange.Delete(new[] { original })));
            Assert.True(host.Send(RuleChange.Delete(new[] { saved })).Success);
        }

        // Model only persistence and the final execution boundary. No OS, registry,
        // service process or filesystem calls are needed to race two serialized clients.
        [Theory]
        [InlineData(IpcProtocol.CommandSaveRule, false, false)]
        [InlineData(IpcProtocol.CommandSaveRules, true, false)]
        [InlineData(IpcProtocol.CommandSaveRuleAndRun, false, true)]
        [InlineData(IpcProtocol.CommandSaveRulesAndRun, true, true)]
        public void LegacySavesOnlyInsertNewRulesAndNeverExecuteAnExistingOne(string command, bool many, bool run)
        {
            var original = Rule("current");
            var created = Rule("created");
            var host = new MemoryHost(original) { StartedUtc = original.CreatedUtc.AddHours(-1) };
            var stale = Rename(original, "stale");
            stale.UpdatedUtc = DateTime.UtcNow; // legacy editors write the current time
            var request = many ? new[] { created, stale } : new[] { stale };
            Assert.Equal(RuleChange.UpgradeMessage, host.Old(command, request).Error);
            Assert.Equal("current", Assert.Single(host.Rows).Name);
            Assert.Equal(0, host.Runs);
            Assert.Equal(0, host.Writes);

            var response = host.Old(command, new[] { created });
            Assert.True(response.Success, response.Error);
            Assert.Equal(2, host.Rows.Count);
            Assert.Equal(1, host.Writes);
            Assert.Equal(run ? 1 : 0, host.Runs);
            if (run) Assert.Equal(1, PipeJson.Deserialize<RunNowResult>(response.Payload).Succeeded);
            else Assert.Null(response.Payload);
            Assert.False(host.Old(command, new[] { created }).Success);
            Assert.Equal(1, host.Writes);
            Assert.Equal(run ? 1 : 0, host.Runs);
        }

        [Fact]
        public void LegacyDraftCannotResurrectADeletedRuleEvenAcrossRestart()
        {
            var before = Rule("deleted");
            before.CreatedUtc = DateTime.UtcNow.AddMinutes(-1);
            var host = new MemoryHost(before) { StartedUtc = before.CreatedUtc.AddHours(-1) };
            Assert.True(host.Send(RuleChange.Delete(new[] { before })).Success);
            Assert.Equal(RuleChange.UpgradeMessage, host.Old(IpcProtocol.CommandSaveRule, new[] { before }).Error);
            Assert.Empty(host.Rows);
            var restarted = new MemoryHost { StartedUtc = before.CreatedUtc.AddSeconds(1) };
            Assert.False(restarted.Old(IpcProtocol.CommandSaveRuleAndRun, new[] { before }).Success);
            Assert.Empty(restarted.Rows);
            Assert.Equal(0, restarted.Runs);
            before.CreatedUtc = restarted.StartedUtc;
            Assert.False(restarted.Old(IpcProtocol.CommandSaveRule, new[] { before }).Success);
            before.CreatedUtc = DateTime.UtcNow.AddHours(1);
            Assert.False(restarted.Old(IpcProtocol.CommandSaveRule, new[] { before }).Success);
        }

        [Fact]
        public async Task OldAndNewClientsRacingToCreateOneIdHaveExactlyOneWinner()
        {
            var first = Rule("legacy");
            var second = Rename(first, "new");
            var host = new MemoryHost { StartedUtc = first.CreatedUtc.AddMinutes(-1) };
            var start = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            async Task<IpcResponse> Client(bool old)
            {
                await start.Task.ConfigureAwait(false);
                return old ? host.Old(IpcProtocol.CommandSaveRule, new[] { first })
                    : host.Send(RuleChange.Save(new[] { second }, null));
            }
            var a = Client(true);
            var b = Client(false);
            start.SetResult(true);
            var answers = await Task.WhenAll(a, b);
            Assert.Single(answers, r => r.Success);
            Assert.Equal(answers[0].Success ? "legacy" : "new", Assert.Single(host.Rows).Name);
            Assert.Equal(1, host.Writes);
        }

        private sealed class MemoryHost : ISettingsStore, IRuleModuleHandler
        {
            private readonly object _gate = new object();
            private readonly RuleCatalog _catalog = new RuleCatalog();
            private readonly RuleChangeWriter _writer;
            internal readonly List<RuleBase> Rows;
            internal DateTime StartedUtc = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            internal RuleCatalogSnapshot Ran;
            internal bool FailRefresh;
            internal int Writes, Runs;
            internal Action BeforeRunAll;
            internal readonly List<Guid> Executed = new List<Guid>();

            internal MemoryHost(params RuleBase[] rules)
            {
                Rows = RuleClone.CloneAll(rules);
                _writer = new RuleChangeWriter(_gate, _catalog, () =>
                {
                    Assert.True(Monitor.IsEntered(_gate));
                    Reload();
                }, () => false);
                Reload();
            }

            internal IpcResponse Send(object request) =>
                _writer.Apply(RuleChange.Parse(PipeJson.Serialize(request)), StartedUtc,
                    LegacySave, LegacyDelete, Run, RunAll);

            internal IpcResponse Old(string command, RuleBase[] rules)
            {
                var single = command == IpcProtocol.CommandSaveRule || command == IpcProtocol.CommandSaveRuleAndRun;
                var wire = single ? PipeJson.Serialize(RuleCodec.Serialize(rules.Single())) :
                    PipeJson.Serialize(rules.Select(RuleCodec.Serialize).ToList());
                return _writer.Apply(RuleChange.ParseLegacySave(command, wire), StartedUtc,
                    LegacySave, LegacyDelete, Run, RunAll);
            }

            internal RuleChangeReceipt Receipt()
            {
                _catalog.Read(out var revision);
                return new RuleChangeReceipt { StartedUtc = StartedUtc, RulesRevision = revision };
            }

            internal void LegacySave(IEnumerable<RuleBase> values) => _writer.Commit(() =>
            {
                Assert.True(Monitor.IsEntered(_gate));
                foreach (var value in values)
                {
                    Rows.RemoveAll(row => row.Id == value.Id);
                    Rows.Add(RuleClone.Clone(value));
                }
                Writes++;
            });

            internal void LegacyDelete(IEnumerable<Guid> ids) => _writer.Commit(() =>
            {
                Assert.True(Monitor.IsEntered(_gate));
                Rows.RemoveAll(row => ids.Contains(row.Id));
                Writes++;
            }, removesRules: true);

            internal void Reload()
            {
                if (FailRefresh) throw new InvalidOperationException("Simulated reload failure.");
                _catalog.Rebuild(Rows);
            }

            private RunNowResult Run(IEnumerable<Guid> ids, RuleCatalogSnapshot snapshot)
            {
                Assert.False(Monitor.IsEntered(_gate));
                Ran = snapshot;
                Runs++;
                var count = ids.Count();
                return new RunNowResult { Started = true, Queued = count, Succeeded = count };
            }

            private RunNowResult RunAll(RuleCatalogSnapshot snapshot)
            {
                Assert.False(Monitor.IsEntered(_gate));
                Ran = snapshot;
                BeforeRunAll?.Invoke();
                var handlers = new Dictionary<RuleModule, IRuleModuleHandler> { { Module, this } };
                return new RuleExecutionService(this, _catalog, handlers,
                    new OsInfo(10, 0, 19045, "Test"), null).RunAllNow(snapshot);
            }

            public AppSettings Load() => new AppSettings();
            public void Save(AppSettings settings) => throw new NotSupportedException();
            public RuleModule Module => RuleModule.CustomRegistry;
            public IEnumerable<WatchRegistration> GetWatchTargets(RuleBase rule) => throw new NotSupportedException();
            public void CaptureBaseline(RuleBase rule) => throw new NotSupportedException();
            public RuleRunOutcome Handle(RuleBase rule, ChangeOrigin origin)
            {
                Executed.Add(rule.Id);
                return RuleRunOutcome.Ok();
            }
        }
    }
}
