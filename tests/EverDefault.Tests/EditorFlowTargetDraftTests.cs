using System;
using EverDefault.App;
using EverDefault.Core.Model;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class EditorFlowTargetDraftTests
    {
        private static MappingRow Row(string extension, string progId) =>
            new MappingRow { Extension = extension, ProgId = progId };

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("  ")]
        public void OneUnsupportedFormatPreventsReplacingTheEntireRule(string missing)
        {
            var files = new[] { ".doc", ".docx" };
            var preview = new[] { Row(".doc", missing), Row(".docx", "Example.X") };
            Assert.Contains(".doc", AppTargetDraft.RetargetError(files, preview));
            preview[0].ProgId = "Example.Doc";
            Assert.Null(AppTargetDraft.RetargetError(files, preview));
        }

        [Fact]
        public void PreviewMustMatchAllOriginalTargets()
        {
            var files = new[] { ".pdf", ".txt" };
            var pdf = Row(".PDF", "Example.Pdf");
            Assert.NotNull(AppTargetDraft.RetargetError(files, new[] { pdf }));
            Assert.NotNull(AppTargetDraft.RetargetError(files, new[] { pdf, pdf }));
            Assert.NotNull(AppTargetDraft.RetargetError(files, new[] { pdf, Row(".log", "Other") }));
            Assert.Null(AppTargetDraft.RetargetError(files, new[] { pdf, Row(".txt", "Example.Text") }));
        }

        [Theory]
        [InlineData("http")]
        [InlineData("https")]
        [InlineData("mailto")]
        [InlineData("custom")]
        public void SavedProtocolHandlerCannotBeRebuiltFromCurrentDefaults(string protocol)
        {
            var rule = new DefaultAppRule { Protocols = { protocol }, ProtocolProgId = "Saved.Handler" };
            Assert.True(AppTargetDraft.NeedsAdvanced(rule));
            rule.Protocols.Add("custom-extra");
            rule.Extensions.Add(".pdf");
            Assert.True(AppTargetDraft.NeedsAdvanced(rule));
            Assert.Null(AppTargetDraft.UnchangedFiles(rule, new[] { ".pdf" }));
            Assert.Equal(new[] { protocol, "custom-extra" }, rule.Protocols);
            Assert.Equal("Saved.Handler", rule.ProtocolProgId);
        }

        [Fact]
        public void UneditedFilesRoundTripWithOriginalOrderAndSharedAndSpecificHandlers()
        {
            var rule = new DefaultAppRule
            {
                Extensions = { " TXT ", ".pdf" },
                ProgId = "Example.Text", ProgIdMap = { [".pdf"] = "Example.Pdf" },
                Name = "Custom label", Enabled = false, Action = RuleAction.LogOnly,
                ManageFileAssociation = false
            };
            Assert.False(AppTargetDraft.NeedsAdvanced(rule));
            var draft = AppTargetDraft.UnchangedFiles(rule, new[] { ".pdf", ".txt" });
            Assert.NotSame(rule, draft);
            Assert.Equal(rule.Id, draft.Id);
            Assert.Equal(rule.Name, draft.Name);
            Assert.Equal(rule.Action, draft.Action);
            Assert.False(draft.Enabled);
            Assert.False(draft.ManageFileAssociation);
            Assert.Equal(new[] { " TXT ", ".pdf" }, draft.Extensions);
            Assert.Equal("Example.Text", draft.ProgId);
            Assert.Equal("Example.Pdf", draft.ProgIdMap[".pdf"]);
            draft.ProgIdMap.Clear();
            Assert.Single(rule.ProgIdMap);
            Assert.Null(AppTargetDraft.UnchangedFiles(rule, new[] { ".pdf" }));
        }

        [Fact]
        public void SelectionRequiresAllRequestedTargetsAndNoNewOnes()
        {
            var files = new[] { new DefaultAppRule { Extensions = { ".pdf" } } };
            Assert.True(AppTargetDraft.CoversSelection(files, new[] { ".PDF" }, Array.Empty<string>()));
            Assert.False(AppTargetDraft.CoversSelection(files, new[] { ".pdf", ".txt" }, Array.Empty<string>()));
            Assert.False(AppTargetDraft.CoversSelection(files, new[] { ".pdf" }, new[] { "http" }));
            files[0].Protocols.AddRange(new[] { "http", "https" });
            Assert.False(AppTargetDraft.CoversSelection(files, new[] { ".pdf" }, new[] { "http" }));
        }

        [Fact]
        public void AppNameAloneCannotTransferMappingsOrAcceptLateScanResults()
        {
            var a = new AppInfo { DisplayName = "Example", ExePath = "A/Example.exe" };
            var b = new AppInfo { DisplayName = "Example", ExePath = "B/Example.exe" };
            var apps = new[] { a, b };
            Assert.Null(AppTargetDraft.Selection(apps, null, "Example"));
            Assert.Null(AppTargetDraft.Selection(apps, a, "Other"));
            Assert.Null(AppTargetDraft.Selection(apps, a, ""));
            Assert.Same(b, AppTargetDraft.Selection(apps, b, "Example"));
            Assert.False(AppTargetDraft.ScanMatches(a, 3, b, 3));
            Assert.False(AppTargetDraft.ScanMatches(a, 3, a, 5));
            Assert.True(AppTargetDraft.ScanMatches(a, 3, new AppInfo { ExePath = "a/example.exe" }, 3));
            Assert.False(AppTargetDraft.SameApp(new AppInfo(), new AppInfo()));
        }
    }
}
