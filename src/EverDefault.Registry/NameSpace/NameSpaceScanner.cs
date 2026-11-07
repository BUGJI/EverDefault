using System;
using System.Collections.Generic;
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

        /// <summary>Path from the CLSID's Shell\Open\Command, when present.</summary>
        public string CommandPath { get; set; }

        public bool CommandExists { get; set; }

        /// <summary>Path from the CLSID's DefaultIcon, when present.</summary>
        public string IconPath { get; set; }

        public bool IconExists { get; set; }

        /// <summary>
        /// True when the item's own open command or icon lives outside the Windows
        /// directory. Such an item often reuses a system DLL as a shell delegate.
        /// </summary>
        public bool HasThirdPartyOwner { get; set; }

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

            NameSpaceClassifier.Classify(result);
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
            if (probe.Exists && !string.IsNullOrWhiteSpace(probe.Data))
                return probe.Data;

            var icon = access.ReadValue(clsidPath + @"\DefaultIcon", string.Empty);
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
            entry.OwnerApp = NameSpaceModuleInfo.ReadOwnerApp(entry.ServerPath);
            entry.IsSystem = NameSpaceModuleInfo.IsSystemPath(entry.ServerPath);

            // Third-party "This PC" icons often register their CLSID with shell32.dll as
            // a delegate, so the server alone cannot tell them apart from Windows items.
            // The open command and icon point at the real owner instead.
            entry.CommandPath = ReadCommandPath(access, entry.ClsidKeyPath);
            entry.CommandExists = !string.IsNullOrEmpty(entry.CommandPath)
                                  && File.Exists(entry.CommandPath);

            entry.IconPath = ReadIconPath(access, entry.ClsidKeyPath);
            entry.IconExists = !string.IsNullOrEmpty(entry.IconPath)
                               && File.Exists(entry.IconPath);

            entry.HasThirdPartyOwner =
                (entry.CommandExists && !NameSpaceModuleInfo.IsSystemPath(entry.CommandPath))
                || (entry.IconExists && !NameSpaceModuleInfo.IsSystemPath(entry.IconPath));

            if (entry.HasThirdPartyOwner)
            {
                entry.OwnerApp = NameSpaceModuleInfo.FirstNonEmpty(
                    entry.CommandExists ? NameSpaceModuleInfo.ReadOwnerApp(entry.CommandPath) : null,
                    entry.IconExists ? NameSpaceModuleInfo.ReadOwnerApp(entry.IconPath) : null,
                    entry.DisplayName,
                    entry.OwnerApp);
            }
        }

        private static string ReadCommandPath(IRegistryAccess access, string clsidPath)
        {
            var command = access.ReadValue(clsidPath + @"\Shell\Open\Command", string.Empty);
            return command.Exists
                ? NameSpaceModuleInfo.ResolveModulePath(NameSpaceModuleInfo.NormalizeModulePath(command.Data))
                : null;
        }

        private static string ReadIconPath(IRegistryAccess access, string clsidPath)
        {
            var icon = access.ReadValue(clsidPath + @"\DefaultIcon", string.Empty);
            if (!icon.Exists)
                return null;

            var text = NameSpaceModuleInfo.NormalizeModulePath(icon.Data);
            if (string.IsNullOrWhiteSpace(text))
                return text;

            var comma = text.LastIndexOf(',');
            if (comma > 0)
                text = text.Substring(0, comma);

            return text.Trim().Trim('"');
        }

        private static string ReadServerPath(IRegistryAccess access, string clsidPath)
        {
            var inproc = access.ReadValue(clsidPath + @"\InprocServer32", string.Empty);
            if (inproc.Exists)
                return NameSpaceModuleInfo.ResolveModulePath(NameSpaceModuleInfo.NormalizeModulePath(inproc.Data));

            var local = access.ReadValue(clsidPath + @"\LocalServer32", string.Empty);
            if (local.Exists)
                return NameSpaceModuleInfo.ResolveModulePath(NameSpaceModuleInfo.NormalizeModulePath(local.Data));

            return null;
        }

    }
}
