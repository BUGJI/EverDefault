using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Registry.Access;

namespace EverDefault.Registry.NameSpace
{
    public sealed class NameSpaceEntry
    {
        public string NameSpaceKeyPath { get; set; }

        public string Guid { get; set; }

        public string ClsidKeyPath { get; set; }

        public string DisplayName { get; set; }

        public string TargetPath { get; set; }

        /// <summary>Path from the CLSID's InprocServer32/LocalServer32, when present.</summary>
        public string ServerPath { get; set; }

        public bool ServerExists { get; set; }

        /// <summary>Product/company name read from the server binary, when available.</summary>
        public string OwnerApp { get; set; }

        public bool HasShellFolder { get; set; }

        /// <summary>True when the entry points at a KnownFolder instead of a user-chosen path.</summary>
        public bool HasKnownFolder { get; set; }

        /// <summary>True when the entry is a user-pinned normal folder.</summary>
        public bool IsPinnedFolder { get; set; }

        /// <summary>True when the CLSID server is a file under the Windows directory.</summary>
        public bool IsSystem { get; set; }

        public bool IsDuplicate { get; set; }

        public NameSpaceRiskLevel Risk { get; set; }

        /// <summary>Human-readable reason behind <see cref="Risk"/>.</summary>
        public string Evidence { get; set; }

        public override string ToString()
        {
            return string.Format("{0} [{1}] {2}", Guid, DisplayName, NameSpaceKeyPath);
        }
    }

    /// <summary>
    /// Scans the well-known "This PC" / Desktop namespace roots for CLSID entries and
    /// classifies each one so callers can tell system items from real leftovers.
    /// </summary>
    public static class NameSpaceScanner
    {
        /// <summary>
        /// Curated built-in shell namespace GUIDs. The list is intentionally conservative:
        /// <see cref="Classify"/> also protects entries backed by system files or KnownFolder.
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

        public static readonly IReadOnlyList<string> DefaultRoots = new[]
        {
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace",
            @"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace",
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace",
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\Desktop\NameSpace"
        };

        public static IReadOnlyList<NameSpaceEntry> Scan(
            IRegistryAccess access, IEnumerable<string> roots = null)
        {
            var result = new List<NameSpaceEntry>();

            foreach (var root in roots ?? DefaultRoots)
            {
                if (!access.KeyExists(root))
                    continue;

                foreach (var nameSpacePath in access.EnumerateSubKeys(root, false))
                {
                    var guid = nameSpacePath.Substring(nameSpacePath.LastIndexOf('\\') + 1);
                    if (guid.Length < 3 || guid[0] != '{')
                        continue;

                    var display = access.ReadValue(nameSpacePath, string.Empty);
                    var clsidPath = FindClsidPath(access, guid, nameSpacePath);
                    var target = FindTargetPath(access, clsidPath);

                    var entry = new NameSpaceEntry
                    {
                        NameSpaceKeyPath = nameSpacePath,
                        Guid = guid,
                        ClsidKeyPath = clsidPath,
                        DisplayName = display.Exists ? display.Data : null,
                        TargetPath = target
                    };

                    Enrich(access, entry);
                    result.Add(entry);
                }
            }

            Classify(result);
            return result;
        }

        public static string FindClsidPath(
            IRegistryAccess access, string guid, string nameSpacePath = null)
        {
            var candidates = new List<string>();

            // In service mode a per-user namespace entry lives under HKEY_USERS\SID, so its
            // CLSID registration must be looked up in that same user's classes hive first.
            var userPrefix = UserClassesPrefix(nameSpacePath);
            if (!string.IsNullOrEmpty(userPrefix))
                candidates.Add(userPrefix + guid);

            candidates.Add(@"HKEY_CURRENT_USER\Software\Classes\CLSID\" + guid);
            candidates.Add(@"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID\" + guid);
            candidates.Add(@"HKEY_LOCAL_MACHINE\SOFTWARE\WOW6432Node\Classes\CLSID\" + guid);

            foreach (var candidate in candidates.Distinct(StringComparer.OrdinalIgnoreCase))
            {
                if (access.KeyExists(candidate))
                    return candidate;
            }

            return null;
        }

        private static string UserClassesPrefix(string nameSpacePath)
        {
            if (string.IsNullOrEmpty(nameSpacePath))
                return null;

            const string usersRoot = @"HKEY_USERS\";
            if (nameSpacePath.StartsWith(usersRoot, StringComparison.OrdinalIgnoreCase))
            {
                var rest = nameSpacePath.Substring(usersRoot.Length);
                var slash = rest.IndexOf('\\');
                var sid = slash < 0 ? rest : rest.Substring(0, slash);
                return string.IsNullOrEmpty(sid)
                    ? null
                    : usersRoot + sid + @"\Software\Classes\CLSID\";
            }

            if (nameSpacePath.StartsWith(@"HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase))
                return @"HKEY_CURRENT_USER\Software\Classes\CLSID\";

            return null;
        }

        private static string FindTargetPath(IRegistryAccess access, string clsidPath)
        {
            if (string.IsNullOrEmpty(clsidPath))
                return null;

            var probe = access.ReadValue(clsidPath + @"\Instance\InitPropertyBag", "Target");
            if (probe.Exists)
                return probe.Data;

            var icon = access.ReadValue(clsidPath, "DefaultIcon");
            return icon.Exists ? icon.Data : null;
        }

        private static void Enrich(IRegistryAccess access, NameSpaceEntry entry)
        {
            if (string.IsNullOrEmpty(entry.ClsidKeyPath))
            {
                entry.ServerExists = false;
                return;
            }

            entry.HasShellFolder = access.KeyExists(entry.ClsidKeyPath + @"\ShellFolder");

            var initBag = entry.ClsidKeyPath + @"\Instance\InitPropertyBag";
            var knownFolder = access.ReadValue(initBag, "KnownFolder");
            entry.HasKnownFolder = knownFolder.Exists;

            var target = access.ReadValue(initBag, "Target");
            entry.IsPinnedFolder = target.Exists
                                   && !entry.HasKnownFolder
                                   && Directory.Exists(
                                       Environment.ExpandEnvironmentVariables(target.Data ?? string.Empty));

            entry.ServerPath = ReadServerPath(access, entry.ClsidKeyPath);
            entry.ServerExists = !string.IsNullOrEmpty(entry.ServerPath)
                                 && File.Exists(entry.ServerPath);
            entry.OwnerApp = ReadOwnerApp(entry.ServerPath);
            entry.IsSystem = IsSystemPath(entry.ServerPath);
        }

        private static string ReadServerPath(IRegistryAccess access, string clsidPath)
        {
            var inproc = access.ReadValue(clsidPath + @"\InprocServer32", string.Empty);
            if (inproc.Exists)
                return ResolveModulePath(NormalizeModulePath(inproc.Data));

            var local = access.ReadValue(clsidPath + @"\LocalServer32", string.Empty);
            if (local.Exists)
                return ResolveModulePath(NormalizeModulePath(local.Data));

            return null;
        }

        /// <summary>
        /// InprocServer32 is often a bare file name such as "shell32.dll". Resolve it against
        /// the Windows directories so a system component is never mistaken for a leftover.
        /// </summary>
        private static string ResolveModulePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return path;

            if (Path.IsPathRooted(path) || path.IndexOf('\\') >= 0 || path.IndexOf('/') >= 0)
                return path;

            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrWhiteSpace(windows))
                return path;

            foreach (var directory in new[]
            {
                Path.Combine(windows, "System32"),
                Path.Combine(windows, "SysWOW64"),
                windows
            })
            {
                var candidate = Path.Combine(directory, path);
                if (File.Exists(candidate))
                    return candidate;
            }

            return path;
        }

        private static string NormalizeModulePath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            var text = Environment.ExpandEnvironmentVariables(raw.Trim());

            if (text.StartsWith("\"", StringComparison.Ordinal))
            {
                var close = text.IndexOf('"', 1);
                return close > 1 ? text.Substring(1, close - 1) : text.Trim('"');
            }

            var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            var dll = text.IndexOf(".dll", StringComparison.OrdinalIgnoreCase);
            var cut = -1;
            if (exe >= 0 && dll >= 0)
                cut = Math.Min(exe, dll);
            else if (exe >= 0)
                cut = exe;
            else if (dll >= 0)
                cut = dll;

            if (cut >= 0)
                text = text.Substring(0, cut + 4);

            return text.Trim().Trim('"');
        }

        private static string ReadOwnerApp(string serverPath)
        {
            if (string.IsNullOrWhiteSpace(serverPath) || !File.Exists(serverPath))
                return null;

            try
            {
                var info = FileVersionInfo.GetVersionInfo(serverPath);
                return FirstNonEmpty(info.ProductName, info.FileDescription, info.CompanyName);
            }
            catch
            {
                return null;
            }
        }

        private static string FirstNonEmpty(params string[] values)
        {
            foreach (var value in values ?? new string[0])
            {
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }

            return null;
        }

        private static bool IsSystemPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            try
            {
                var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (string.IsNullOrWhiteSpace(windows))
                    return false;

                var full = Path.GetFullPath(path);
                var root = Path.GetFullPath(windows).TrimEnd('\\') + "\\";
                return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        private static void Classify(IReadOnlyList<NameSpaceEntry> entries)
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

                if (builtIn || entry.HasKnownFolder)
                {
                    entry.Risk = NameSpaceRiskLevel.Protected;
                    entry.Evidence = builtIn ? "Windows 内置项" : "系统已知文件夹";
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
