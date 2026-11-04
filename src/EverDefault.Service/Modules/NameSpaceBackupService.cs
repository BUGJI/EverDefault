using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Persistence;
using EverDefault.Registry.Access;
using EverDefault.Registry.NameSpace;
using EverDefault.Registry.Native;

namespace EverDefault.Service.Modules
{
    /// <summary>
    /// Captures namespace keys before deletion and writes them back on request.
    /// A backup covers every entry removed by one rule run, so "restore last cleanup"
    /// brings the whole batch back.
    /// </summary>
    public static class NameSpaceBackupService
    {
        public static NameSpaceBackup Capture(
            IRegistryAccess access, NameSpaceEntry entry, NameSpaceDeleteScope scope, string ruleName)
        {
            return CaptureMany(access, new[] { entry }, scope, ruleName);
        }

        public static NameSpaceBackup CaptureMany(
            IRegistryAccess access, IEnumerable<NameSpaceEntry> entries,
            NameSpaceDeleteScope scope, string ruleName)
        {
            if (access == null || entries == null)
                return null;

            try
            {
                var items = entries
                    .Where(entry => entry != null && !string.IsNullOrWhiteSpace(entry.NameSpaceKeyPath))
                    .ToList();
                if (items.Count == 0)
                    return null;

                var paths = new List<string>();
                foreach (var entry in items)
                {
                    paths.Add(entry.NameSpaceKeyPath);
                    if (scope >= NameSpaceDeleteScope.WithClsid
                        && !string.IsNullOrWhiteSpace(entry.ClsidKeyPath))
                    {
                        paths.Add(entry.ClsidKeyPath);
                    }
                }

                var backup = new NameSpaceBackup
                {
                    RuleName = ruleName,
                    Summary = items.Count == 1
                        ? (string.IsNullOrWhiteSpace(items[0].DisplayName)
                            ? items[0].Guid
                            : items[0].DisplayName)
                        : items.Count + " 个此电脑/桌面项目"
                };

                foreach (var path in paths.Distinct(StringComparer.OrdinalIgnoreCase))
                    AddKey(access, backup, path);

                if (backup.Keys.Count == 0)
                    return null;

                new NameSpaceBackupStore().Save(backup);
                return backup;
            }
            catch
            {
                return null;
            }
        }

        private static void AddKey(IRegistryAccess access, NameSpaceBackup backup, string path)
        {
            if (!access.KeyExists(path))
                return;

            backup.Keys.Add(new NameSpaceBackupKey
            {
                KeyPath = path,
                Values = CopyValues(access, path)
            });

            foreach (var subKey in access.EnumerateSubKeys(path, true))
            {
                backup.Keys.Add(new NameSpaceBackupKey
                {
                    KeyPath = subKey,
                    Values = CopyValues(access, subKey)
                });
            }
        }

        private static List<NameSpaceBackupValue> CopyValues(IRegistryAccess access, string path)
        {
            return access.EnumerateValues(path)
                .Select(value => new NameSpaceBackupValue
                {
                    Name = value.Name,
                    Kind = value.Kind,
                    Data = value.Data
                })
                .ToList();
        }

        public static bool Restore(IRegistryAccess access, NameSpaceBackup backup, out string error)
        {
            error = null;
            if (access == null || backup == null || backup.Keys == null || backup.Keys.Count == 0)
            {
                error = "备份为空。";
                return false;
            }

            try
            {
                // Parents must exist before children; this is stable for the capture order too.
                var ordered = backup.Keys
                    .Where(key => key != null && !string.IsNullOrWhiteSpace(key.KeyPath))
                    .OrderBy(key => key.KeyPath.Count(c => c == '\\'))
                    .ToList();

                foreach (var key in ordered)
                {
                    access.EnsureKey(key.KeyPath);
                    foreach (var value in key.Values ?? new List<NameSpaceBackupValue>())
                    {
                        access.WriteValue(key.KeyPath, value.Name ?? string.Empty,
                            value.Kind ?? "String", value.Data ?? string.Empty);
                    }
                }

                ShellRefresh.NotifyAssociationsChanged();
                return true;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }
    }
}
