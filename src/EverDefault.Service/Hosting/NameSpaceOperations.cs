using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using EverDefault.Persistence;
using EverDefault.Registry.Access;
using EverDefault.Registry.NameSpace;
using EverDefault.Registry.Users;
using EverDefault.Service.Modules;

namespace EverDefault.Service.Hosting
{
    /// <summary>Namespace scan, backup listing, and restore operations.</summary>
    public sealed class NameSpaceOperations
    {
        private readonly IRegistryAccess _registry;
        private readonly Func<UserScope> _scope;
        private readonly NameSpaceBackupStore _backups;
        private readonly Action<string> _trace;

        public NameSpaceOperations(
            IRegistryAccess registry,
            Func<UserScope> scope,
            NameSpaceBackupStore backups,
            Action<string> trace)
        {
            _registry = registry;
            _scope = scope;
            _backups = backups;
            _trace = trace;
        }

        /// <summary>Lists "This PC" / Desktop namespace entries for the configured user scope.</summary>
        public List<NameSpaceScanEntry> Scan()
        {
            var roots = new List<string>();
            var scope = _scope != null ? _scope() : null;

            foreach (var root in NameSpaceScanner.DefaultRoots)
            {
                if (scope == null)
                {
                    roots.Add(root);
                    continue;
                }

                foreach (var expanded in scope.ExpandCurrentUser(root))
                {
                    if (!roots.Contains(expanded, StringComparer.OrdinalIgnoreCase))
                        roots.Add(expanded);
                }
            }

            var found = NameSpaceScanner.Scan(_registry, roots);
            return found.Select(entry => new NameSpaceScanEntry
            {
                Guid = entry.Guid,
                DisplayName = entry.DisplayName,
                TargetPath = entry.TargetPath,
                NameSpaceKeyPath = entry.NameSpaceKeyPath,
                ClsidKeyPath = entry.ClsidKeyPath,
                Location = DescribeLocation(entry.NameSpaceKeyPath),
                Scope = DescribeScope(entry.NameSpaceKeyPath),
                Risk = entry.Risk,
                Evidence = entry.Evidence,
                OwnerApp = entry.OwnerApp,
                ServerPath = entry.ServerPath,
                ServerExists = entry.ServerExists,
                IsSystem = entry.IsSystem,
                IsDuplicate = entry.IsDuplicate
            }).ToList();
        }

        public List<NameSpaceBackupInfo> ListBackups()
        {
            return _backups.List()
                .Select(backup => new NameSpaceBackupInfo
                {
                    Id = backup.Id,
                    CreatedUtc = backup.CreatedUtc,
                    RuleName = backup.RuleName,
                    Summary = backup.Summary,
                    KeyCount = backup.Keys == null ? 0 : backup.Keys.Count
                })
                .ToList();
        }

        public NameSpaceRestoreResult RestoreLatest()
        {
            return RestoreBackup(_backups.Latest());
        }

        public NameSpaceRestoreResult Restore(string id)
        {
            return RestoreBackup(_backups.Load(id));
        }

        private NameSpaceRestoreResult RestoreBackup(NameSpaceBackup backup)
        {
            if (backup == null)
            {
                return new NameSpaceRestoreResult
                {
                    Success = false,
                    Message = "没有可恢复的命名空间备份。"
                };
            }

            string error;
            if (!NameSpaceBackupService.Restore(_registry, backup, out error))
            {
                return new NameSpaceRestoreResult
                {
                    Success = false,
                    BackupId = backup.Id,
                    Message = "恢复失败：" + error
                };
            }

            Raise("namespace backup restored: " + backup.Id);
            return new NameSpaceRestoreResult
            {
                Success = true,
                BackupId = backup.Id,
                Message = "已恢复「" + backup.Summary + "」。"
            };
        }

        private static string DescribeLocation(string keyPath)
        {
            var text = keyPath ?? string.Empty;
            var where = text.IndexOf(@"\Desktop\NameSpace", StringComparison.OrdinalIgnoreCase) >= 0
                ? "桌面"
                : "此电脑";

            if (text.StartsWith(@"HKEY_USERS\", StringComparison.OrdinalIgnoreCase))
                return where + " · 当前用户";
            if (text.StartsWith(@"HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase))
                return where + " · 当前用户";

            return where + " · 所有用户";
        }

        private static string DescribeScope(string keyPath)
        {
            var text = keyPath ?? string.Empty;
            var currentUser = text.StartsWith(@"HKEY_USERS\", StringComparison.OrdinalIgnoreCase)
                              || text.StartsWith(@"HKEY_CURRENT_USER", StringComparison.OrdinalIgnoreCase);
            return currentUser ? "当前用户" : "所有用户";
        }

        private void Raise(string message)
        {
            var handler = _trace;
            if (handler != null)
                handler(message);
        }
    }
}
