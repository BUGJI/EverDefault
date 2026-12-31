using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using EverDefault.App;
using EverDefault.App.Services;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Newtonsoft.Json;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class EditorFlowBackupTests
    {
        private static CustomRegistryRule Example()
        {
            return new CustomRegistryRule
            {
                Name = "示例",
                Enabled = false,
                KeyPatterns = new List<string> { @"HKCU\Software\Example" },
                ValueName = "Theme",
                MatchType = ValueMatchType.Exact,
                ExpectedData = "2026-01-02T11:03:02Z",
                OnMismatch = RuleAction.LogOnly,
                Action = RuleAction.LogOnly
            };
        }

        [Fact]
        public void BackupRejectsInvalidUtf8AfterBom()
        {
            using (var temp = new TempDirectory())
            {
                var file = temp.File("broken.json");
                var bytes = new List<byte> { 0xef, 0xbb, 0xbf };
                bytes.AddRange(System.Text.Encoding.UTF8.GetBytes("{\"Rules\":[],\"note\":\""));
                bytes.Add(0xff);
                bytes.AddRange(System.Text.Encoding.UTF8.GetBytes("\"}"));
                File.WriteAllBytes(file, bytes.ToArray());
                Assert.Throws<System.Text.DecoderFallbackException>(() => RuleBackupFile.Read(file));
            }
        }

        [Fact]
        public async Task PauseDoesNotEnableDisabledMonitoring()
        {
            var host = new FakeHost();
            Assert.False((await ProtectionCommands.PauseForAsync(host, 15, false)).Success);
            Assert.Empty(host.Commands);
        }

        [Fact]
        public void PauseAndResumeAreDetachedFromPublishedRules()
        {
            var original = Example();
            original.Enabled = true;
            var until = DateTime.UtcNow.AddHours(1);
            var draft = Assert.Single(ProtectionCommands.PauseRules(new[] { original }, until));
            Assert.Null(original.PausedUntilUtc);
            var resumed = Assert.Single(ProtectionCommands.ResumeRules(new[] { draft }));
            Assert.Null(resumed.PausedUntilUtc);
            Assert.Equal(until, draft.PausedUntilUtc);
        }

        [Fact]
        public void BasicTargetEditPreservesAdvancedOptionsAndNewSelection()
        {
            var previous = new DefaultAppRule
            {
                Name = "手动命名",
                Enabled = false,
                Mode = RuleMode.Schedule,
                Action = RuleAction.LogOnly,
                IntervalSeconds = 900,
                PausedUntilUtc = DateTime.UtcNow.AddDays(1),
                ManageFileAssociation = false,
                ManageOpenWith = false,
                Extensions = new List<string> { ".old" }
            };
            var edited = new DefaultAppRule { Extensions = new List<string> { ".new" } };
            RuleDraft.KeepAdvancedOptions(previous, edited);
            Assert.Equal(previous.Name, edited.Name);
            Assert.Equal(previous.Mode, edited.Mode);
            Assert.Equal(previous.Action, edited.Action);
            Assert.False(edited.Enabled);
            Assert.Equal(900, edited.IntervalSeconds);
            Assert.Equal(previous.PausedUntilUtc, edited.PausedUntilUtc);
            Assert.False(edited.ManageFileAssociation);
            Assert.False(edited.ManageOpenWith);
            Assert.Equal(".new", Assert.Single(edited.Extensions));
        }

        [Fact]
        public void SplittingAdvancedDraftCannotSilentlyApplyEnabledDefaults()
        {
            Assert.Contains("高级配置", RuleDraft.BasicSaveError(false, true, 2));
            Assert.Contains("现有保护", RuleDraft.BasicSaveError(true, false, 2));
            Assert.Null(RuleDraft.BasicSaveError(false, false, 2));
            Assert.Null(RuleDraft.BasicSaveError(true, true, 1));
            Assert.Null(RuleDraft.BasicSaveError(false, true, 1));
        }

        [Fact]
        public void SnapshotDetectsConflictsButIgnoresTimestampNoise()
        {
            var previous = Example();
            var current = Example();
            Assert.False(RuleDraft.SameContent(previous, current));
            current.Id = previous.Id;
            current.UpdatedUtc = previous.UpdatedUtc.AddHours(4);
            Assert.True(RuleDraft.SameContent(previous, current));
            current.PausedUntilUtc = DateTime.UtcNow.AddHours(1);
            Assert.False(RuleDraft.SameContent(previous, current));
            current.PausedUntilUtc = null;
            current.Name = "新名称";
            Assert.False(RuleDraft.SameContent(previous, current));
            Assert.False(RuleDraft.SameContent(previous, null));
        }

        [Fact]
        public void PortableBackupPreservesLiteralStringsAndCreatesFreshIdentity()
        {
            using (var temp = new TempDirectory())
            {
                string path = temp.File("rules.json");
                var rule = Example();
                RuleBackupFile.Write(path, new RuleBase[] { rule }, false);
                var restored = Assert.IsType<CustomRegistryRule>(Assert.Single(RuleBackupFile.Read(path)));
                Assert.Equal(rule.ExpectedData, restored.ExpectedData);
                Assert.Equal(rule.Name, restored.Name);
                Assert.False(restored.Enabled);
                Assert.NotEqual(rule.Id, restored.Id);
                Assert.DoesNotContain("$type", File.ReadAllText(path));
            }
        }

        [Fact]
        public void ExistingDestinationRequiresExplicitReplacementAndLeavesNoTempFiles()
        {
            using (var temp = new TempDirectory())
            {
                string path = temp.File("rules.json");
                File.WriteAllText(path, "original");
                var rules = new RuleBase[] { Example() };
                Assert.Throws<IOException>(() => RuleBackupFile.Write(path, rules, false));
                Assert.Equal("original", File.ReadAllText(path));
                Assert.Single(Directory.GetFiles(temp.Path));
                RuleBackupFile.Write(path, rules, true);
                Assert.Single(RuleBackupFile.Read(path));
                Assert.Single(Directory.GetFiles(temp.Path));
            }
        }

        [Fact]
        public void UnreadableExportCannotReplaceUsableBackup()
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("existing.json");
                RuleBackupFile.Write(path, new RuleBase[] { Example() }, false);
                var previous = File.ReadAllBytes(path);
                var invalid = Example();
                invalid.MinOs = OsFamily.Win11;
                invalid.MaxOs = OsFamily.Win7;
                var error = Assert.Throws<InvalidDataException>(() =>
                    RuleBackupFile.Write(path, new RuleBase[] { Example(), invalid }, true));
                Assert.Contains("第 2 条", error.Message);
                Assert.Equal(previous, File.ReadAllBytes(path));
                Assert.Single(RuleBackupFile.Read(path));

                invalid = Example();
                invalid.Mode = RuleMode.Schedule;
                invalid.IntervalSeconds = 0;
                Assert.Throws<InvalidDataException>(() =>
                    RuleBackupFile.Write(temp.File("new.json"), new RuleBase[] { invalid }, false));
                Assert.Single(Directory.GetFiles(temp.Path));
            }
        }

        [Fact]
        public void OversizeDocumentIsRejectedBeforeParsing()
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("large.json");
                using (var file = File.Create(path)) file.SetLength(RuleBackupFile.MaxBytes + 1);
                Assert.Contains("16 MiB", Assert.Throws<InvalidDataException>(() => RuleBackupFile.Read(path)).Message);
            }
        }

        [Theory]
        [InlineData("{'Version':2,'Rules':[]}")]
        [InlineData("{'Version':1}")]
        [InlineData("{'Rules':[],'rules':[]}")]
        [InlineData("{'$type':'ignored','Rules':[]}")]
        [InlineData("{'Rules':null}")]
        public void RefusesAmbiguousOrUnsupportedDocument(string document)
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("bad.json");
                File.WriteAllText(path, document);
                Assert.Throws<InvalidDataException>(() => RuleBackupFile.Read(path));
            }
        }

        [Theory]
        [InlineData("{'Rules':[],'Rules':[]}")]
        [InlineData("{'Rules':[]} {'Rules':[]}")]
        public void RejectsDuplicateKeysAndMultipleJsonRoots(string document)
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("bad.json");
                File.WriteAllText(path, document);
                Assert.ThrowsAny<JsonException>(() => RuleBackupFile.Read(path));
            }
        }

        [Theory]
        [InlineData("null")]
        [InlineData("{'Kind':'NoSuchModule'}")]
        [InlineData("{'Kind':'CustomRegistry','Action':'999'}")]
        [InlineData("{'Kind':'CustomRegistry','Action':'LogOnly,Delete'}")]
        [InlineData("{'Kind':'CustomRegistry','Enabled':'yes'}")]
        [InlineData("{'Kind':'CustomRegistry','Mode':'unknown'}")]
        [InlineData("{'Kind':'CustomRegistry','Mode':'Schedule','IntervalSeconds':0}")]
        [InlineData("{'Kind':'CustomRegistry','MinOs':'Win11','MaxOs':'Win7'}")]
        [InlineData("{'Kind':'CustomRegistry','OnMismatch':'invalid'}")]
        [InlineData("{'Kind':'CustomRegistry','KeyPatterns':[]}")]
        [InlineData("{'Kind':'CustomRegistry','Priority':0.5}")]
        [InlineData("{'Kind':'NameSpace','RefreshShell':'true'}")]
        [InlineData("{'Kind':'DefaultApp','ProgIdMap':{'.jpg':'one','.JPG':'two'}}")]
        [InlineData("{'Kind':'DefaultApp','ProgIdMap':{'jpg':'one','.jpg':'two'}}")]
        [InlineData("{'Kind':'DefaultApp','ProgIdMap':{'  JPG ':'one','.jpg':'two'}}")]
        public void FailedRowRejectsWholeBatchAndIdentifiesPosition(string row)
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("bad.json");
                File.WriteAllText(path, "{'Rules':[{'Kind':'CustomRegistry','Action':'LogOnly'," +
                    "'KeyPatterns':['HKCU\\\\Software\\\\Example']}," + row + "]}");
                var error = Assert.Throws<InvalidDataException>(() => RuleBackupFile.Read(path));
                Assert.Contains("第 2 条", error.Message);
            }
        }

        [Fact]
        public void PreviewDoesNotAllowMultilineNamesOrSplitSurrogatePairs()
        {
            Assert.Equal("a b c", BackupService.PreviewName("a\nb\u202ec"));
            var prefix = new string('x', 63);
            Assert.Equal(prefix + "…", BackupService.PreviewName(prefix + "\U0001F44D"));
        }

        [Theory]
        [InlineData(true, 0, 0, 0, true)]
        [InlineData(false, 0, 0, 0, false)]
        [InlineData(true, 1, 0, 0, false)]
        [InlineData(true, 0, 1, 0, false)]
        [InlineData(true, 0, 0, 1, false)]
        public void ReportsIncompleteExecution(bool started, int failed, int partial, int skipped, bool complete)
        {
            var result = new RunNowResult { Started = started, Queued = 1 + failed + partial,
                Failed = failed, Partial = partial, Skipped = skipped, Succeeded = 1 };
            Assert.Equal(complete, RuleApply.FullyApplied(result));
            Assert.False(string.IsNullOrWhiteSpace(RuleApply.DescribeResult(result)));
            Assert.False(RuleApply.FullyApplied(null));
        }

        [Fact]
        public void StartedWithMissingCountsIsNotSuccess()
        {
            var result = new RunNowResult { Started = true, Queued = 2, Succeeded = 1, Message = "完成" };
            Assert.False(RuleApply.FullyApplied(result));
            Assert.Contains("不完整", RuleApply.DescribeResult(result));
            result.Succeeded = 0;
            result.Queued = 0;
            Assert.False(RuleApply.FullyApplied(result));
            result.Queued = result.Succeeded = 2;
            Assert.True(RuleApply.FullyApplied(result));
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task FirstRunNeverRetriesAnUnconfirmedBatch(bool timeout)
        {
            var host = new FakeHost { Reply = (command, payload) => timeout
                ? Task.FromException<IpcResponse>(new TimeoutException())
                : Task.FromResult(IpcResponse.Fail("failure")) };
            var save = new FirstRunSave();
            var settings = new AppSettings { RunAtStartup = false };
            var batch = new RuleBase[] { Example() };
            Assert.NotNull(await save.SaveAsync(host, settings, true, batch));
            Assert.NotNull(await save.SaveAsync(host, settings, true, batch));
            Assert.NotNull(await save.SaveAsync(host, settings, true, null));
            Assert.False(settings.OnboardingCompleted);
            Assert.False(settings.RunAtStartup);
            Assert.False(save.Completed);
            Assert.Equal(IpcProtocol.CommandChangeRules, Assert.Single(host.Commands));
        }

        [Fact]
        public async Task FirstRunSettingsRetrySendsNoRulesTwice()
        {
            var settings = new AppSettings { RunAtStartup = false, AdvancedMode = true };
            var host = new FakeHost();
            AppSettings sent = null;
            host.Reply = (command, payload) =>
            {
                if (command == IpcProtocol.CommandChangeRules)
                    return Task.FromResult(IpcResponse.Ok(PipeJson.Serialize(
                        new RunNowResult { Started = true, Queued = 1, Succeeded = 1 })));
                if (command == IpcProtocol.CommandGetSettings)
                    return Task.FromResult(IpcResponse.Ok(PipeJson.Serialize(settings)));
                sent = SettingsWrite.Parse(PipeJson.Serialize(payload), out _);
                return Task.FromResult(IpcResponse.Fail("failure"));
            };
            var save = new FirstRunSave();
            Assert.NotNull(await save.SaveAsync(host, settings, true, new RuleBase[] { Example() }));
            Assert.True(save.RulesSaved);
            Assert.False(settings.OnboardingCompleted);
            Assert.False(settings.RunAtStartup);
            Assert.False(save.Completed);
            Assert.True(sent.OnboardingCompleted && sent.RunAtStartup && sent.AdvancedMode);
            host.Reply = (command, payload) => Task.FromResult(command == IpcProtocol.CommandGetSettings
                ? IpcResponse.Ok(PipeJson.Serialize(settings)) : IpcResponse.Ok());
            Assert.Null(await save.SaveAsync(host, settings, true, null));
            Assert.True(save.Completed);
            Assert.True(settings.OnboardingCompleted && settings.RunAtStartup);
            Assert.Equal(new[] { IpcProtocol.CommandChangeRules,
                IpcProtocol.CommandGetSettings, IpcProtocol.CommandSaveSettings,
                IpcProtocol.CommandGetSettings, IpcProtocol.CommandSaveSettings }, host.Commands);
        }

        [Fact]
        public async Task FirstRunIncompleteExecutionWaitsForExplicitSettingsOnlyAction()
        {
            var host = new FakeHost { Reply = (command, payload) => Task.FromResult(
                command == IpcProtocol.CommandGetSettings ? IpcResponse.Ok(PipeJson.Serialize(new AppSettings()))
                    : IpcResponse.Ok(PipeJson.Serialize(new RunNowResult { Started = true, Failed = 1, Queued = 1 }))) };
            var save = new FirstRunSave();
            var settings = new AppSettings();
            Assert.NotNull(await save.SaveAsync(host, settings, false, new RuleBase[] { Example() }));
            Assert.True(save.RulesSaved);
            Assert.False(save.Completed);
            Assert.Equal(IpcProtocol.CommandChangeRules, Assert.Single(host.Commands));
            Assert.Null(await save.SaveAsync(host, settings, false, null));
            Assert.True(save.Completed);
            Assert.Equal(IpcProtocol.CommandGetSettings, host.Commands[1]);
            Assert.Equal(IpcProtocol.CommandSaveSettings, host.Commands[2]);
        }

        [Fact]
        public async Task FirstRunSkipWaitsForSettingsAndBlocksConcurrentSave()
        {
            var reply = new TaskCompletionSource<IpcResponse>();
            var host = new FakeHost { Reply = (command, payload) => command == IpcProtocol.CommandGetSettings
                ? Task.FromResult(IpcResponse.Ok(PipeJson.Serialize(new AppSettings()))) : reply.Task };
            var save = new FirstRunSave();
            var settings = new AppSettings();
            var pending = save.SaveAsync(host, settings, false, null);
            Assert.NotNull(await save.SaveAsync(host, settings, false, new RuleBase[] { Example() }));
            Assert.False(save.Completed);
            reply.SetResult(IpcResponse.Fail("disconnected"));
            Assert.NotNull(await pending);
            Assert.False(save.Completed);
            Assert.False(settings.OnboardingCompleted);
            Assert.Equal(new[] { IpcProtocol.CommandGetSettings, IpcProtocol.CommandSaveSettings }, host.Commands);
        }

        [Fact]
        public async Task FirstRunConflictRereadsLatestWithoutResubmittingRules()
        {
            var host = new FakeHost();
            var server = new AppSettings();
            var input = new AppSettings();
            var save = new FirstRunSave();
            bool conflict = true;
            host.Reply = (command, payload) =>
            {
                if (command == IpcProtocol.CommandChangeRules)
                    return Task.FromResult(IpcResponse.Ok(PipeJson.Serialize(
                        new RunNowResult { Started = true, Queued = 1, Succeeded = 1 })));
                if (command == IpcProtocol.CommandGetSettings)
                    return Task.FromResult(IpcResponse.Ok(PipeJson.Serialize(server)));
                if (conflict)
                {
                    conflict = false;
                    server.RunAtStartup = false;
                    server.MonitoringEnabled = false;
                    server.Theme = ThemeMode.Dark;
                    server.ServiceAuthorizedSids.Add("current");
                }
                var pending = SettingsWrite.Parse(PipeJson.Serialize(payload), out var expected);
                if (!SettingsWrite.Matches(expected, server))
                    return Task.FromResult(IpcResponse.Fail(SettingsWrite.ConflictMessage));
                server = pending;
                return Task.FromResult(IpcResponse.Ok());
            };
            var error = await save.SaveAsync(host, input, true, new RuleBase[] { Example() });
            Assert.Contains(SettingsWrite.ConflictMessage, error);
            Assert.False(save.Completed);
            Assert.True(save.RulesSaved);
            Assert.Null(save.SavedSettings);
            Assert.False(input.OnboardingCompleted);
            Assert.Null(await save.SaveAsync(host, input, true, null));
            Assert.True(save.Completed);
            Assert.True(server.OnboardingCompleted);
            Assert.False(server.RunAtStartup);
            Assert.False(server.MonitoringEnabled);
            Assert.Equal(ThemeMode.Dark, server.Theme);
            Assert.Equal("current", Assert.Single(server.ServiceAuthorizedSids));
            Assert.True(SettingsWrite.Matches(server, save.SavedSettings));
            Assert.Equal(new[] { IpcProtocol.CommandChangeRules,
                IpcProtocol.CommandGetSettings, IpcProtocol.CommandSaveSettings,
                IpcProtocol.CommandGetSettings, IpcProtocol.CommandSaveSettings }, host.Commands);
        }

        [Fact]
        public async Task FirstRunMalformedReadStopsBeforeSaving()
        {
            var host = new FakeHost { Reply = (command, payload) => Task.FromResult(IpcResponse.Ok("{}")) };
            var save = new FirstRunSave();
            var input = new AppSettings();
            Assert.NotNull(await save.SaveAsync(host, input, false, null));
            Assert.False(save.Completed);
            Assert.False(input.OnboardingCompleted);
            Assert.Equal(IpcProtocol.CommandGetSettings, Assert.Single(host.Commands));
        }

        [Fact]
        public async Task InvalidExecutionReplyDoesNotUndoAcknowledgedSave()
        {
            var host = new FakeHost();
            var result = await RuleApply.SaveAndRunAsync(host, new[] { Example() });
            Assert.True(result.Saved);
            Assert.False(RuleApply.FullyApplied(result.Result));
            Assert.Single(host.Warnings);
            Assert.Equal(IpcProtocol.CommandChangeRules, Assert.Single(host.Commands));
        }

        [Fact]
        public async Task DecliningImmediateExecutionSendsOnlySave()
        {
            var host = new FakeHost();
            var rule = Example();
            rule.OnMismatch = RuleAction.Delete;
            var result = await RuleApply.SaveAndRunAsync(host, new[] { rule });
            Assert.True(result.Saved);
            Assert.True(result.Declined);
            Assert.Equal(IpcProtocol.CommandChangeRules, Assert.Single(host.Commands));
            Assert.Empty(host.Warnings);
        }

        [Fact]
        public async Task DelayedApplyUsesTheSaveReceiptAndSurfacesInterveningChanges()
        {
            var current = Example();
            current.OnMismatch = RuleAction.Delete;
            var updated = RuleClone.Clone(current);
            updated.Name = "updated";
            var receipt = new RuleChangeReceipt { StartedUtc = DateTime.UtcNow, RulesRevision = 42 };
            var calls = new List<RuleChange>();
            var host = new FakeHost { Accept = true };
            host.Reply = (command, payload) =>
            {
                calls.Add(RuleChange.Parse(PipeFraming.Serialize(payload)));
                return Task.FromResult(calls.Count == 1
                    ? IpcResponse.Ok(PipeJson.Serialize(receipt)) : IpcResponse.Fail(RuleChange.ConflictMessage));
            };
            var outcome = await RuleApply.SaveAndRunAsync(host, new[] { updated }, expected: new[] { current });
            Assert.True(outcome.Saved);
            Assert.False(outcome.Declined);
            Assert.Equal(RuleChange.ConflictMessage, outcome.Error);
            Assert.Contains(RuleChange.ConflictMessage, Assert.Single(host.Warnings));
            Assert.Equal(2, calls.Count);
            Assert.All(host.Commands, command => Assert.Equal(IpcProtocol.CommandChangeRules, command));
            Assert.Equal(RuleChangeKind.Save, calls[0].Kind);
            Assert.Equal(RuleChange.Fingerprint(current), Assert.Single(calls[0].Items).Expected);
            Assert.Equal(RuleChangeKind.RunSaved, calls[1].Kind);
            Assert.Equal(current.Id, Assert.Single(calls[1].Items).Id);
            Assert.Equal(receipt.StartedUtc, calls[1].Receipt.StartedUtc);
            Assert.Equal(receipt.RulesRevision, calls[1].Receipt.RulesRevision);
        }

        [Fact]
        public async Task MissingSaveReceiptNeverExecutesEvenIfConfirmed()
        {
            var rule = Example();
            rule.OnMismatch = RuleAction.Delete;
            var host = new FakeHost { Accept = true, Reply = (cmd, body) => Task.FromResult(IpcResponse.Ok("{}")) };
            var result = await RuleApply.SaveAndRunAsync(host, new[] { rule });
            Assert.True(result.Saved);
            Assert.Contains("回执", Assert.Single(host.Warnings));
            Assert.Equal(IpcProtocol.CommandChangeRules, Assert.Single(host.Commands));
        }

        private sealed class FakeHost : IAppHost
        {
            public bool Accept;
            public readonly List<string> Commands = new List<string>();
            public readonly List<string> Warnings = new List<string>();
            public Func<string, object, Task<IpcResponse>> Reply { get; set; }

            public Task<IpcResponse> SendAsync(string command, object payload = null)
            {
                Commands.Add(command);
                if (Reply != null) return Reply(command, payload);
                return Task.FromResult(new IpcResponse { Success = true, Payload = "{" });
            }

            public bool ServiceRunning => true;
            public bool CloseToTray { get; set; }
            public bool Confirm(string message) => false;
            public bool Confirm(string message, string confirmText, bool destructive) => Accept;
            public void ShowWarning(string message) { Warnings.Add(message); }
            public void ShowInfo(string message) { }
            public void Refresh() { }
            public void Navigate(string pageKey) { }
            public void ShowActivity(string filter) { }
            public void ShowActivityForRule(Guid? ruleId) { }
            public void ExportBackup() { }
            public void ImportBackup() { }
            public void ApplyUserSettings(AppSettings settings) { }
            public void ShowOnboarding() { }
        }
    }
}
