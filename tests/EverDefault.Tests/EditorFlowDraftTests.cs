using System;
using EverDefault.App;
using EverDefault.Core.Model;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class EditorFlowDraftTests
    {
        [Fact]
        public void MixedTargetsRequireEveryFileMappingAndAnIndependentProtocolHandler()
        {
            var source = new DefaultAppRule
            {
                AppPath = "Example.exe", Priority = 3, MinOs = OsFamily.Win8, MaxOs = OsFamily.Win10,
                PausedUntilUtc = new DateTime(2040, 5, 1, 0, 0, 0, DateTimeKind.Utc),
                ProgIdMap = { { " TXT ", " Example.Text " }, { ".old", "Example.Old" } }
            };
            var draft = new RuleEditorDraft(source)
            {
                Module = RuleModule.DefaultApp, Mode = RuleMode.Schedule, Interval = "30",
                AppName = " Example ", Action = RuleAction.LogOnly, Enabled = false,
                ManageFileAssociation = true, ManageOpenWith = false
            };
            draft.SetTargets(" TXT, .txt ; .pdf ", "HTTP:; https: \r\nHTTP");
            Assert.True(draft.NeedsHandler);
            AssertInvalid(draft, "协议 ProgId");
            draft.ProtocolProgId = " Example.URL ";
            AssertInvalid(draft, ".pdf");
            draft.ProgId = " Example.Shared ";
            Assert.False(draft.NeedsHandler);
            var built = Assert.IsType<DefaultAppRule>(draft.Build(out var error));
            Assert.Null(error);
            Assert.Equal(new[] { ".txt", ".pdf" }, built.Extensions);
            Assert.Equal(new[] { "http", "https" }, built.Protocols);
            Assert.Equal("Example.Text", Assert.Single(built.ProgIdMap).Value);
            Assert.Equal("Example.Shared", built.ProgId);
            Assert.Equal("Example.URL", built.ProtocolProgId);
            Assert.Equal("Example", built.AppName);
            Assert.Equal(source.AppPath, built.AppPath);
            Assert.Equal(source.Id, built.Id);
            Assert.Equal(source.CreatedUtc, built.CreatedUtc);
            Assert.Equal(source.MinOs, built.MinOs);
            Assert.Equal(source.MaxOs, built.MaxOs);
            Assert.Equal(source.Priority, built.Priority);
            Assert.Equal(source.PausedUntilUtc, built.PausedUntilUtc);
            Assert.False(built.Enabled);
            Assert.False(built.ManageOpenWith);
            Assert.True(built.ManageFileAssociation);
            Assert.Equal(30, built.IntervalSeconds);
            Assert.Equal(RuleAction.LogOnly, built.Action);
            Assert.Equal(RuleMode.Schedule, built.Mode);
            Assert.Contains(".old", source.ProgIdMap.Keys);
        }

        [Fact]
        public void SaveRetiresRemovedMappingsButTemporaryEditsAndOutputMutationDoNot()
        {
            var source = new DefaultAppRule { ProgIdMap = { { ".a", "Example.A" }, { ".b", "Example.B" } } };
            var draft = new RuleEditorDraft(source) { Module = RuleModule.DefaultApp };
            draft.SetTargets(".a", null);
            var saved = Assert.IsType<DefaultAppRule>(draft.Build(out _));
            Assert.Single(saved.ProgIdMap);
            draft.SetTargets(".a,.b", null);
            var copy = Assert.IsType<DefaultAppRule>(draft.Build(out _));
            copy.Extensions.Clear();
            copy.ProgIdMap.Clear();
            var next = Assert.IsType<DefaultAppRule>(draft.Build(out _));
            Assert.Equal(2, next.Extensions.Count);
            Assert.Equal("Example.B", next.ProgIdMap[".b"]);

            var reopened = new RuleEditorDraft(saved) { Module = RuleModule.DefaultApp };
            reopened.SetTargets(".a,.b", null);
            AssertInvalid(reopened, ".b");
        }

        [Fact]
        public void EmptyTargetsAndNonPositiveScheduledIntervalsFailBeforeSave()
        {
            var draft = new RuleEditorDraft
            {
                Module = RuleModule.DefaultApp, Mode = RuleMode.Schedule, Interval = "0"
            };
            draft.SetTargets(" ,\n; ", " : ");
            AssertInvalid(draft, "秒数");
            draft.Interval = "999999999999999";
            AssertInvalid(draft, "秒数");
            draft.Mode = RuleMode.Manual;
            AssertInvalid(draft, "扩展名");
            draft.SetTargets(null, "mailTo:");
            AssertInvalid(draft, "协议 ProgId");
            draft.ProtocolProgId = "Mail.Handler";
            var rule = Assert.IsType<DefaultAppRule>(draft.Build(out _));
            Assert.Equal(60, rule.IntervalSeconds);
            Assert.Equal("mailto", Assert.Single(rule.Protocols));
            Assert.Empty(rule.Extensions);
        }

        [Fact]
        public void NamespacePathsSplitOnlyOnLinesAndRequireNonGuidMatchText()
        {
            var draft = new RuleEditorDraft
            {
                Module = RuleModule.NameSpace, NamespaceMatch = NameSpaceMatchType.DisplayName,
                DeleteScope = NameSpaceDeleteScope.NameSpaceOnly, RefreshShell = true
            };
            draft.SetPaths(" \r\n ");
            AssertInvalid(draft, "匹配内容");
            draft.MatchPattern = " Example ";
            AssertInvalid(draft, "路径");
            draft.SetPaths(" First,Inc;Folder\r\n  Second \n");
            var rule = Assert.IsType<NameSpaceRule>(draft.Build(out _));
            Assert.Equal(new[] { "First,Inc;Folder", "Second" }, rule.PathPatterns);
            Assert.Equal("Example", rule.MatchPattern);
            Assert.True(rule.RefreshShell);
            Assert.Equal("命名空间 Example", rule.Name);
        }

        [Theory]
        [InlineData(null, "", null)]
        [InlineData("", "", "")]
        [InlineData("before", "", null)]
        [InlineData(null, "  ", "  ")]
        [InlineData("before", " x ", " x ")]
        public void CustomDraftPreservesSignificantValuesAndKeepsActionsInSync(
            string previous, string text, string expected)
        {
            var draft = new RuleEditorDraft(new CustomRegistryRule { ExpectedData = previous })
            {
                Module = RuleModule.CustomRegistry, ValueMatch = ValueMatchType.Exact,
                Action = RuleAction.WritePolicy, ExpectedData = text, ValueName = " Name "
            };
            AssertInvalid(draft, "策略键");
            draft.PolicyKey = " Policy ";
            AssertInvalid(draft, "注册表键");
            draft.SetPaths("Alpha,Beta;Gamma");
            var rule = Assert.IsType<CustomRegistryRule>(draft.Build(out _));
            Assert.Equal("Alpha,Beta;Gamma", Assert.Single(rule.KeyPatterns));
            Assert.Equal(" Name ", rule.ValueName);
            Assert.Equal(expected, rule.ExpectedData);
            Assert.Equal("Policy", rule.PolicyKey);
            Assert.Equal(RuleAction.WritePolicy, rule.Action);
            Assert.Equal(rule.Action, rule.OnMismatch);
        }

        private static void AssertInvalid(RuleEditorDraft draft, string field)
        {
            var validation = draft.Validate();
            Assert.Contains(field, validation);
            Assert.Null(draft.Build(out var error));
            Assert.Equal(validation, error);
        }
    }
}
