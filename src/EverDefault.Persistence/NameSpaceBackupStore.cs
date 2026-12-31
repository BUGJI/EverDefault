using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Persistence.Json;
using Newtonsoft.Json.Linq;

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
        private Dictionary<string, FileInfo> _verified = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);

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
                return ReadMatching(id);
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
                else if (!IsValidId(backup.Id))
                {
                    throw new ArgumentException("Invalid backup ID.", nameof(backup));
                }

                if (backup.CreatedUtc == default(DateTime))
                    backup.CreatedUtc = DateTime.UtcNow;

                var path = PathFor(backup.Id);
                if (File.Exists(path) && !IsBackupFile(path))
                    throw new IOException("Existing file is not a matching backup: " + backup.Id);
                JsonFile.Write(path, backup);
                Trim(backup.Id);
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
                if (!File.Exists(path) || !IsBackupFile(path))
                    return false;

                File.Delete(path);
                return true;
            }
        }

        private NameSpaceBackup ReadMatching(string id)
        {
            try
            {
                // A directory listing must never rename a malformed or unrelated file.
                var backup = JsonFile.ReadStrict<NameSpaceBackup>(PathFor(id));
                return backup != null && string.Equals(backup.Id, id, StringComparison.OrdinalIgnoreCase)
                    ? backup : null;
            }
            catch (InvalidDataException) { return null; }
        }

        private static bool IsBackupFile(string path)
        {
            try
            {
                var document = JsonFile.ReadStrict<JObject>(path);
                var id = document?.GetValue("Id", StringComparison.OrdinalIgnoreCase);
                return id != null && id.Type == JTokenType.String &&
                       string.Equals((string)id, Path.GetFileNameWithoutExtension(path),
                           StringComparison.OrdinalIgnoreCase) &&
                       document.GetValue("Keys", StringComparison.OrdinalIgnoreCase) is JArray;
            }
            catch (InvalidDataException) { return false; }
        }

        private List<NameSpaceBackup> LoadAll()
        {
            var result = new List<NameSpaceBackup>();
            if (!Directory.Exists(_directory))
                return result;

            foreach (var path in Directory.EnumerateFiles(_directory, "*.json"))
            {
                try
                {
                    var id = Path.GetFileNameWithoutExtension(path);
                    if (!IsValidId(id)) continue;
                    var backup = ReadMatching(id);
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

        private void Trim(string justSaved)
        {
            List<FileInfo> candidates;
            try
            {
                // A clock change or tied timestamps must not evict the file just saved.
                candidates = new DirectoryInfo(_directory).EnumerateFiles("*.json")
                    .Where(file => IsValidId(Path.GetFileNameWithoutExtension(file.Name)) &&
                        !string.Equals(Path.GetFileNameWithoutExtension(file.Name), justSaved,
                            StringComparison.OrdinalIgnoreCase))
                    .ToList();
                if (candidates.Count < MaxBackups) return;
                candidates = candidates.OrderByDescending(file => file.LastWriteTimeUtc)
                    .ThenByDescending(file => file.Name, StringComparer.OrdinalIgnoreCase).ToList();
            }
            catch (IOException) { return; }
            catch (UnauthorizedAccessException) { return; }

            var retained = new Dictionary<string, FileInfo>(StringComparer.OrdinalIgnoreCase);
            foreach (var file in candidates)
            {
                try
                {
                    // Cache only the retained files' directory metadata. Never use a
                    // cached result to delete a file that may have been replaced.
                    var keep = retained.Count < MaxBackups - 1;
                    FileInfo previous;
                    if (!keep || !_verified.TryGetValue(file.Name, out previous) ||
                        previous.LastWriteTimeUtc != file.LastWriteTimeUtc || previous.Length != file.Length)
                    {
                        if (!IsBackupFile(file.FullName)) continue;
                    }
                    if (keep)
                        retained[file.Name] = file;
                    else
                        file.Delete();
                }
                catch
                {
                    // Best effort; retention is a convenience, not a correctness requirement.
                }
            }
            _verified = retained;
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

            // Reserved DOS device names are not ordinary files even with a .json suffix.
            var name = id.ToUpperInvariant();
            if (name == "CON" || name == "PRN" || name == "AUX" || name == "NUL")
                return false;
            return name.Length != 4 || name[3] < '0' || name[3] > '9' ||
                (name.Substring(0, 3) != "COM" && name.Substring(0, 3) != "LPT");
        }

        private string PathFor(string id)
        {
            return Path.Combine(_directory, id + ".json");
        }
    }
}
