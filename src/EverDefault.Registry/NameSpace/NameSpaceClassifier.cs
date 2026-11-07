using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EverDefault.Core.Model;

namespace EverDefault.Registry.NameSpace
{
    /// <summary>Assigns <see cref="NameSpaceRiskLevel"/> and evidence text to scanned entries.</summary>
    internal static class NameSpaceClassifier
    {
        /// <summary>
        /// Curated built-in shell namespace GUIDs. The list is intentionally conservative:
        /// classification also protects entries backed by system files or KnownFolder.
        /// </summary>
        private static readonly HashSet<string> BuiltInGuids = new HashSet<string>(
            StringComparer.OrdinalIgnoreCase)
        {
            "{20D04FE0-3AEA-1069-A2D8-08002B30309D}", // This PC
            "{645FF040-5081-101B-9F08-00AA002F954E}", // Recycle Bin
            "{59031A47-3F72-44A7-89C5-5595FE6B30EE}", // User's Files
            "{031E4825-7B94-4DC3-B131-E946B44C8DD5}", // Libraries
            "{5399E694-6CE5-4D6C-8FCE-1D8870FDCBA0}", // Control Panel
            "{F02C1A0D-BE21-4350-88B0-7367FC96EF3C}", // Network
            "{679F85CB-0220-4080-B29B-5540CC05AAB6}", // Quick Access
            "{B4BFCC3A-DB2C-424C-B029-7FE99A87C641}", // Desktop
            "{D3162B92-9365-467A-956B-92703ACA08AF}", // Documents
            "{088E3905-0323-4B02-9826-5D99428E115F}", // Downloads
            "{3DFDF296-DBEC-4FB4-81D1-6A3438BCF4DE}", // Music
            "{24AD3AD4-A569-4530-98E1-AB02F9417AA8}", // Pictures
            "{F86FA3AB-70D2-4FC7-9C99-FCBF05467F3A}", // Videos
            "{0DB7E03F-FC29-4DC6-9020-FF41B59E513A}"  // 3D Objects
        };

        public static void Classify(IReadOnlyList<NameSpaceEntry> entries)
        {
            var duplicates = new HashSet<string>(
                entries.GroupBy(e => e.Guid, StringComparer.OrdinalIgnoreCase)
                    .Where(g => g.Count() > 1)
                    .Select(g => g.Key),
                StringComparer.OrdinalIgnoreCase);

            foreach (var entry in entries)
            {
                entry.IsDuplicate = duplicates.Contains(entry.Guid);
                var builtIn = BuiltInGuids.Contains(entry.Guid);

                if (builtIn)
                {
                    entry.Risk = NameSpaceRiskLevel.Protected;
                    entry.Evidence = "Windows 内置项";
                    continue;
                }

                // A third-party item that delegates to shell32.dll must be judged by its
                // own command/icon, otherwise it looks exactly like a system item.
                if (entry.HasThirdPartyOwner)
                {
                    entry.Risk = NameSpaceRiskLevel.Caution;
                    entry.Evidence = "第三方程序：" + NameSpaceModuleInfo.FirstNonEmpty(
                        entry.OwnerApp,
                        string.IsNullOrWhiteSpace(entry.CommandPath)
                            ? null
                            : Path.GetFileName(entry.CommandPath),
                        entry.DisplayName,
                        "来源未知");
                    continue;
                }

                if (entry.HasKnownFolder)
                {
                    entry.Risk = NameSpaceRiskLevel.Protected;
                    entry.Evidence = "系统已知文件夹";
                    continue;
                }

                // User-pinned folders often use a generic shell CLSID backed by a system DLL,
                // so this must be checked before the system-path guard.
                if (entry.IsPinnedFolder)
                {
                    entry.Risk = NameSpaceRiskLevel.Optional;
                    entry.Evidence = "用户固定的文件夹：" + entry.TargetPath;
                    continue;
                }

                // A third-party delegate whose own command no longer exists is a leftover.
                if (!string.IsNullOrEmpty(entry.CommandPath)
                    && !entry.CommandExists
                    && !NameSpaceModuleInfo.IsSystemPath(entry.CommandPath))
                {
                    entry.Risk = NameSpaceRiskLevel.Safe;
                    entry.Evidence = "关联程序已不存在：" + entry.CommandPath;
                    continue;
                }

                if (entry.IsSystem)
                {
                    entry.Risk = NameSpaceRiskLevel.Protected;
                    entry.Evidence = "由系统目录中的组件提供";
                    continue;
                }

                if (entry.IsDuplicate)
                {
                    entry.Risk = NameSpaceRiskLevel.Safe;
                    entry.Evidence = "重复项（同一 GUID 出现在多个位置）";
                    continue;
                }

                if (string.IsNullOrEmpty(entry.ClsidKeyPath))
                {
                    entry.Risk = NameSpaceRiskLevel.Safe;
                    entry.Evidence = "未注册 CLSID，疑似残留";
                    continue;
                }

                if (!string.IsNullOrEmpty(entry.ServerPath) && !entry.ServerExists)
                {
                    entry.Risk = NameSpaceRiskLevel.Safe;
                    entry.Evidence = "关联程序已不存在：" + entry.ServerPath;
                    continue;
                }

                if (!string.IsNullOrEmpty(entry.OwnerApp))
                {
                    entry.Risk = NameSpaceRiskLevel.Caution;
                    entry.Evidence = "第三方程序：" + entry.OwnerApp;
                    continue;
                }

                entry.Risk = NameSpaceRiskLevel.Caution;
                entry.Evidence = string.IsNullOrWhiteSpace(entry.DisplayName)
                    ? "来源不明的命名空间项"
                    : "第三方命名空间项，来源未知";
            }
        }
    }
}
