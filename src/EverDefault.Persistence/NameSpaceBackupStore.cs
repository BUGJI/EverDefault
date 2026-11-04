using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Persistence.Json;

namespace EverDefault.Persistence
{
    /// <summary>
    /// Stores namespace-cleanup snapshots under ProgramData. Only the service writes them;
    /// the tray lists and restores through IPC.
    /// </summary>
    public sealed class NameSpaceBackupStore
    {
        private const int MaxBackups = 50;

        private readonly object _sync = new object();
        private readonly string _directory;

        public NameSpaceBackupStore()
            : this(DataPaths.NameSpaceBackupDirectory)
        {
        }

        public NameSpaceBackupStore(string directory)
        {
            _directory = directory;
        }

        public IReadOnlyList<NameSpaceBackup> List()
        {
            lock (_sync)
                return LoadAll().OrderByDescending(b => b.CreatedUtc).ToList();
        }

        public NameSpaceBackup Latest()
        {
            return List().FirstOrDefault();
        }

        public NameSpaceBackup Load(string id)
        {
            if (!IsValidId(id))
                return null;

            lock (_sync)
                return JsonFile.Read<NameSpaceBackup>(PathFor(id));
        }

        public string Save(NameSpaceBackup backup)
        {
            if (backup == null)
                return null;

            lock (_sync)
            {
                if (string.IsNullOrWhiteSpace(backup.Id))
                {
                    backup.Id = DateTime.UtcNow.ToString("yyyyMMdd-HHmmss")
                                + "-" + Guid.NewGuid().ToString("N").Substring(0, 8);
                }

                if (backup.CreatedUtc == default(DateTime))
                    backup.CreatedUtc = DateTime.UtcNow;

                JsonFile.Write(PathFor(backup.Id), backup);
                Trim();
                return backup.Id;
            }
        }

        public bool Delete(string id)
        {
            if (!IsValidId(id))
                return false;

            lock (_sync)
            {
                var path = PathFor(id);
                if (!File.Exists(path))
                    return false;

                File.Delete(path);
                return true;
            }
        }

        private List<NameSpaceBackup> LoadAll()
        {
            var result = new List<NameSpaceBackup>();
            if (!Directory.Exists(_directory))
                return result;

            foreach (var path in Directory.GetFiles(_directory, "*.json"))
            {
                try
                {
                    var backup = JsonFile.Read<NameSpaceBackup>(path);
                    if (backup != null)
                        result.Add(backup);
                }
                catch
                {
                    // A corrupt backup must not stop the rest from being listed.
                }
            }

            return result;
        }

        private void Trim()
        {
            var stale = Directory.GetFiles(_directory, "*.json")
                .Select(path => new FileInfo(path))
                .OrderByDescending(info => info.LastWriteTimeUtc)
                .Skip(MaxBackups)
                .ToList();

            foreach (var info in stale)
            {
                try
                {
                    info.Delete();
                }
                catch
                {
                    // Best effort; retention is a convenience, not a correctness requirement.
                }
            }
        }

        private static bool IsValidId(string id)
        {
            if (string.IsNullOrWhiteSpace(id))
                return false;

            foreach (var c in id)
            {
                if (!char.IsLetterOrDigit(c) && c != '-' && c != '_')
                    return false;
            }

            return true;
        }

        private string PathFor(string id)
        {
            return Path.Combine(_directory, id + ".json");
        }
    }
}
