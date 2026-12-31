using System;
using System.Collections.Generic;
using System.IO;
using EverDefault.Core.Model;
using EverDefault.Registry.NameSpace;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class NameSpaceClassifierTests
    {
        private static NameSpaceEntry Entry(string guid)
        {
            return new NameSpaceEntry
            {
                Guid = guid,
                ClsidKeyPath = @"HKCU\Software\Classes\CLSID\" + guid,
                DisplayName = "Test"
            };
        }

        [Fact]
        public void BuiltInGuidIsProtectedBeforeAnyOtherRule()
        {
            var entry = Entry("{20d04fe0-3aea-1069-a2d8-08002b30309d}");
            entry.HasThirdPartyOwner = true;
            entry.IsPinnedFolder = true;
            entry.HasKnownFolder = true;
            entry.IsSystem = true;

            NameSpaceClassifier.Classify(new[] { entry });

            Assert.Equal(NameSpaceRiskLevel.Protected, entry.Risk);
            Assert.Equal("Windows 内置项", entry.Evidence);
        }

        [Fact]
        public void ThirdPartyOwnerTakesPriorityOverKnownFolderAndSystemFlags()
        {
            var entry = Entry("{11111111-1111-1111-1111-111111111111}");
            entry.HasThirdPartyOwner = true;
            entry.HasKnownFolder = true;
            entry.IsPinnedFolder = true;
            entry.IsSystem = true;
            entry.OwnerApp = "Contoso";

            NameSpaceClassifier.Classify(new[] { entry });

            Assert.Equal(NameSpaceRiskLevel.Caution, entry.Risk);
            Assert.Equal("第三方程序：Contoso", entry.Evidence);
        }

        [Fact]
        public void ThirdPartyOwnerEvidenceFallsBackThroughCommandDisplayNameAndUnknown()
        {
            var byCommand = Entry("{22222222-2222-2222-2222-222222222222}");
            byCommand.HasThirdPartyOwner = true;
            byCommand.OwnerApp = " ";
            byCommand.CommandPath = @"C:\Apps\plugin.exe";

            var byDisplay = Entry("{33333333-3333-3333-3333-333333333333}");
            byDisplay.HasThirdPartyOwner = true;
            byDisplay.DisplayName = "Display Name";

            var unknown = Entry("{44444444-4444-4444-4444-444444444444}");
            unknown.HasThirdPartyOwner = true;
            unknown.DisplayName = null;

            NameSpaceClassifier.Classify(new[] { byCommand, byDisplay, unknown });

            Assert.Equal(NameSpaceRiskLevel.Caution, byCommand.Risk);
            Assert.Equal("第三方程序：plugin.exe", byCommand.Evidence);
            Assert.Equal(NameSpaceRiskLevel.Caution, byDisplay.Risk);
            Assert.Equal("第三方程序：Display Name", byDisplay.Evidence);
            Assert.Equal(NameSpaceRiskLevel.Caution, unknown.Risk);
            Assert.Equal("第三方程序：来源未知", unknown.Evidence);
        }

        [Fact]
        public void KnownFolderIsProtectedBeforePinnedFolderAndSystemFlags()
        {
            var entry = Entry("{55555555-5555-5555-5555-555555555555}");
            entry.HasKnownFolder = true;
            entry.IsPinnedFolder = true;
            entry.IsSystem = true;

            NameSpaceClassifier.Classify(new[] { entry });

            Assert.Equal(NameSpaceRiskLevel.Protected, entry.Risk);
            Assert.Equal("系统已知文件夹", entry.Evidence);
        }

        [Fact]
        public void PinnedFolderIsOptionalBeforeSystemAndMissingCommandRules()
        {
            var entry = Entry("{66666666-6666-6666-6666-666666666666}");
            entry.IsPinnedFolder = true;
            entry.IsSystem = true;
            entry.TargetPath = @"C:\Users\Me\Documents";
            entry.CommandPath = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".exe");
            entry.CommandExists = false;

            NameSpaceClassifier.Classify(new[] { entry });

            Assert.Equal(NameSpaceRiskLevel.Optional, entry.Risk);
            Assert.Equal("用户固定的文件夹：C:\\Users\\Me\\Documents", entry.Evidence);
        }

        [Fact]
        public void MissingNonSystemCommandIsSafe()
        {
            var missing = Path.Combine(Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".exe");
            var entry = Entry("{77777777-7777-7777-7777-777777777777}");
            entry.CommandPath = missing;
            entry.CommandExists = false;

            NameSpaceClassifier.Classify(new[] { entry });

            Assert.Equal(NameSpaceRiskLevel.Safe, entry.Risk);
            Assert.Equal("关联程序已不存在：" + missing, entry.Evidence);
        }

        [Fact]
        public void MissingCommandUnderWindowsDirectoryIsNotTreatedAsOrphan()
        {
            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrWhiteSpace(windows)) return;
            var entry = Entry("{88888888-8888-8888-8888-888888888888}");
            entry.CommandPath = Path.Combine(windows, "explorer.exe");
            entry.CommandExists = false;

            NameSpaceClassifier.Classify(new[] { entry });

            Assert.Equal(NameSpaceRiskLevel.Caution, entry.Risk);
            Assert.Equal("第三方命名空间项，来源未知", entry.Evidence);
        }

        [Fact]
        public void SystemComponentIsProtected()
        {
            var entry = Entry("{99999999-9999-9999-9999-999999999999}");
            entry.IsSystem = true;

            NameSpaceClassifier.Classify(new[] { entry });

            Assert.Equal(NameSpaceRiskLevel.Protected, entry.Risk);
            Assert.Equal("由系统目录中的组件提供", entry.Evidence);
        }

        [Fact]
        public void DuplicateGuidIsMarkedCaseInsensitivelyAndClassifiedSafe()
        {
            var first = Entry("{AAAAAAAA-AAAA-AAAA-AAAA-AAAAAAAAAAAA}");
            var second = Entry("{aaaaaaaa-aaaa-aaaa-aaaa-aaaaaaaaaaaa}");
            var unique = Entry("{BBBBBBBB-BBBB-BBBB-BBBB-BBBBBBBBBBBB}");

            NameSpaceClassifier.Classify(new[] { first, second, unique });

            Assert.True(first.IsDuplicate);
            Assert.True(second.IsDuplicate);
            Assert.False(unique.IsDuplicate);
            Assert.Equal(NameSpaceRiskLevel.Safe, first.Risk);
            Assert.Equal("重复项（同一 GUID 出现在多个位置）", first.Evidence);
            Assert.Equal(NameSpaceRiskLevel.Safe, second.Risk);
            Assert.Equal(NameSpaceRiskLevel.Caution, unique.Risk);
        }

        [Fact]
        public void DuplicateCheckRunsAfterSystemProtection()
        {
            var first = Entry("{CCCCCCCC-CCCC-CCCC-CCCC-CCCCCCCCCCCC}");
            var second = Entry("{CCCCCCCC-CCCC-CCCC-CCCC-CCCCCCCCCCCC}");
            first.IsSystem = true;

            NameSpaceClassifier.Classify(new[] { first, second });

            Assert.Equal(NameSpaceRiskLevel.Protected, first.Risk);
            Assert.Equal(NameSpaceRiskLevel.Safe, second.Risk);
            Assert.True(second.IsDuplicate);
        }

        [Fact]
        public void MissingClsidRegistrationIsSafe()
        {
            var entry = Entry("{DDDDDDDD-DDDD-DDDD-DDDD-DDDDDDDDDDDD}");
            entry.ClsidKeyPath = null;

            NameSpaceClassifier.Classify(new[] { entry });

            Assert.Equal(NameSpaceRiskLevel.Safe, entry.Risk);
            Assert.Equal("未注册 CLSID，疑似残留", entry.Evidence);
        }

        [Fact]
        public void MissingServerBinaryIsSafe()
        {
            var entry = Entry("{EEEEEEEE-EEEE-EEEE-EEEE-EEEEEEEEEEEE}");
            entry.ServerPath = @"C:\Apps\gone.dll";
            entry.ServerExists = false;

            NameSpaceClassifier.Classify(new[] { entry });

            Assert.Equal(NameSpaceRiskLevel.Safe, entry.Risk);
            Assert.Equal("关联程序已不存在：C:\\Apps\\gone.dll", entry.Evidence);
        }

        [Fact]
        public void ExistingServerWithOwnerIsCautionWithOwnerName()
        {
            var entry = Entry("{FFFFFFFF-FFFF-FFFF-FFFF-FFFFFFFFFFFF}");
            entry.ServerPath = @"C:\Apps\present.dll";
            entry.ServerExists = true;
            entry.OwnerApp = "Contoso";

            NameSpaceClassifier.Classify(new[] { entry });

            Assert.Equal(NameSpaceRiskLevel.Caution, entry.Risk);
            Assert.Equal("第三方程序：Contoso", entry.Evidence);
        }

        [Fact]
        public void UnknownEntryWithoutDisplayNameUsesUnknownSourceEvidence()
        {
            var entry = Entry("{12121212-1212-1212-1212-121212121212}");
            entry.DisplayName = "  ";

            NameSpaceClassifier.Classify(new[] { entry });

            Assert.Equal(NameSpaceRiskLevel.Caution, entry.Risk);
            Assert.Equal("来源不明的命名空间项", entry.Evidence);
        }
    }
}
