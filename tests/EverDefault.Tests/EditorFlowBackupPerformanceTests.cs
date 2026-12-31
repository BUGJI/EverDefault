using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using EverDefault.App.Services;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Newtonsoft.Json;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class EditorFlowBackupPerformanceTests
    {
        private static CustomRegistryRule Example(int index) => new CustomRegistryRule
        {
            Name = "测试 " + index,
            Enabled = false,
            Action = RuleAction.LogOnly,
            OnMismatch = RuleAction.LogOnly,
            KeyPatterns = new List<string> { @"HKCU\Software\Example" },
            ValueName = "Demo",
            ExpectedData = "2026-12-31T12:34:56.1234567Z",
            Priority = index
        };

        [Fact]
        public void TenThousandDisabledRowsRoundTripInOrder()
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("many.json");
                var source = new List<RuleBase>(10000);
                for (int i = 0; i < 10000; i++) source.Add(Example(i));
                RuleBackupFile.Write(path, source, false);
                var result = RuleBackupFile.Read(path);
                Assert.Equal(source.Count, result.Count);
                for (int i = 0; i < result.Count; i++)
                {
                    var item = Assert.IsType<CustomRegistryRule>(result[i]);
                    Assert.False(item.Enabled);
                    Assert.Equal(i, item.Priority);
                    Assert.Equal(source[i].Name, item.Name);
                    Assert.Equal("2026-12-31T12:34:56.1234567Z", item.ExpectedData);
                    Assert.NotEqual(source[i].Id, item.Id);
                }
                Assert.Single(Directory.GetFiles(temp.Path));
            }
        }

        [Fact]
        public void ExistingAndStreamedV1DocumentsAreInterchangeable()
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("mix.json");
                var rows = new RuleBase[]
                {
                    Example(1),
                    new DefaultAppRule
                    {
                        Name = "测试项", Enabled = false, Action = RuleAction.LogOnly,
                        Extensions = new List<string> { ".abc" },
                        ProgIdMap = new Dictionary<string, string> { [".abc"] = "Example.Document" },
                        ManageOpenWith = false, ManageFileAssociation = false
                    },
                    new NameSpaceRule
                    {
                        Name = "示例", Enabled = false, Action = RuleAction.LogOnly,
                        RefreshShell = false, MatchPattern = "example"
                    }
                };
                var old = RuleDocumentMapper.ToDocument(rows);
                File.WriteAllText(path, PipeJson.Serialize(old), Encoding.Unicode);
                var restored = RuleBackupFile.Read(path);
                Assert.Equal(3, restored.Count);
                Assert.False(Assert.IsType<DefaultAppRule>(restored[1]).ManageOpenWith);
                Assert.False(Assert.IsType<NameSpaceRule>(restored[2]).RefreshShell);

                RuleBackupFile.Write(path, rows, true);
                var compact = File.ReadAllText(path);
                var decoded = PipeJson.Deserialize<RuleDocument>(compact);
                Assert.Equal(1, decoded.Version);
                Assert.Equal(3, decoded.Rules.Count);
                Assert.Equal(DateTimeKind.Utc, decoded.ExportedUtc.Kind);
                old.ExportedUtc = decoded.ExportedUtc;
                Assert.Equal(PipeJson.Serialize(old), compact);
                using (var input = File.OpenRead(path))
                    Assert.Equal((int)'{', input.ReadByte());
            }
        }

        [Fact]
        public void MultibyteOutputCannotReplaceABackupBeyondTheByteLimit()
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("existing.json");
                File.WriteAllText(path, "original");
                var item = Example(0);
                item.ExpectedData = new string('界', 6000);
                var rows = new List<RuleBase>();
                for (int i = 0; i < 1000; i++) rows.Add(item);
                var error = Assert.Throws<InvalidDataException>(() => RuleBackupFile.Write(path, rows, true));
                Assert.Contains("16 MiB", error.Message);
                Assert.Equal("original", File.ReadAllText(path));
                Assert.Single(Directory.GetFiles(temp.Path));
            }
        }

        [Fact]
        public void LateValidationErrorKeepsTheOriginalBackup()
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("existing.json");
                File.WriteAllText(path, "original");
                var rows = new List<RuleBase>();
                for (int i = 0; i < 512; i++) rows.Add(Example(i));
                rows[511].MinOs = OsFamily.Win11;
                rows[511].MaxOs = OsFamily.Win7;
                var error = Assert.Throws<InvalidDataException>(() => RuleBackupFile.Write(path, rows, true));
                Assert.Contains("第 512 条", error.Message);
                Assert.Equal("original", File.ReadAllText(path));
                Assert.Single(Directory.GetFiles(temp.Path));
            }
        }

        [Fact]
        public void ReaderAcceptsCommentsCaseVariantsUnknownExtensionsAndLateVersion()
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("rules.json");
                File.WriteAllText(path, "{'extra':{'a':[{},null]},'rules':[" +
                    "/*note*/{'kind':3,'Action':0,'Enabled':/*note*/false,'Priority':4," +
                    "'KeyPatterns':['Example'],'Extra':{'$note':'v1','a':[1,2,3]},'ValueName':'2026-01-01T00:00:00Z'}]," +
                    "'version':1}");
                var rule = Assert.IsType<CustomRegistryRule>(Assert.Single(RuleBackupFile.Read(path)));
                Assert.False(rule.Enabled);
                Assert.Equal(RuleAction.LogOnly, rule.Action);
                Assert.Equal(4, rule.Priority);
                Assert.Equal("2026-01-01T00:00:00Z", rule.ValueName);
            }
        }

        [Theory]
        [InlineData("'Enabled':null")]
        [InlineData("'enabled':/*note*/1")]
        [InlineData("'Priority':'42'")]
        [InlineData("'enabled':true,'Enabled':false")]
        [InlineData("'Unknown':{'dup':1,'dup':2}")]
        [InlineData("'$type':'ignored'")]
        [InlineData("'ProgIdMap':{'abc':'a','.ABC':'b'}")]
        [InlineData("'ProgIdMap':{'$type':'a'}")]
        public void RejectsInvalidTokensBeforeAnyImplicitDtoConversion(string property)
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("rules.json");
                File.WriteAllText(path, "{'Rules':[{'Kind':'CustomRegistry','KeyPatterns':['Example']," +
                    property + "}]}");
                var error = Assert.Throws<InvalidDataException>(() => RuleBackupFile.Read(path));
                Assert.Contains("第 1 条", error.Message);
            }
        }

        [Fact]
        public void SkippedContentStillHonorsTheDepthLimitAndLateVersionIsValidated()
        {
            using (var temp = new TempDirectory())
            {
                var path = temp.File("rules.json");
                File.WriteAllText(path, "{'Rules':[],'pad':" + new string('[', 33) + new string(']', 33) + "}");
                Assert.ThrowsAny<JsonException>(() => RuleBackupFile.Read(path));
                File.WriteAllText(path, "{'Rules':[],'Version':2}");
                Assert.Throws<InvalidDataException>(() => RuleBackupFile.Read(path));
            }
        }
    }
}
