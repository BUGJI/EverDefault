using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using EverDefault.Core.Model;
using EverDefault.Core.Storage;
using EverDefault.Persistence.Json;
using Newtonsoft.Json;

namespace EverDefault.Persistence
{
    /// <summary>
    /// Append-only change log. Entries are stored one JSON object per line, so appending is
    /// normally O(1). Reads come from an in-memory cache loaded once; compaction
    /// replaces the file only occasionally.
    /// </summary>
    public sealed class JsonChangeLogStore : IChangeLogStore
    {
        private const int HardMaxEntries = 10000;
        private const int CompactionBatch = 256;

        private static readonly JsonSerializerSettings LineSettings = new JsonSerializerSettings
        {
            TypeNameHandling = TypeNameHandling.None,
            NullValueHandling = NullValueHandling.Ignore,
            DateParseHandling = DateParseHandling.DateTime,
            DateTimeZoneHandling = DateTimeZoneHandling.Utc,
            Formatting = Formatting.None
        };

        private readonly object _sync = new object();
        private readonly string _path;
        private List<ChangeLogEntry> _cache;
        private long _lastId;
        private bool _needsSeparator;
        private StreamWriter _writer;

        public JsonChangeLogStore(string path)
        {
            _path = path;
        }

        public JsonChangeLogStore()
            : this(DataPaths.ChangeLogFile)
        {
        }

        public event Action<ChangeLogEntry> Appended;

        public long LastId
        {
            get
            {
                lock (_sync)
                {
                    Load();
                    return _lastId;
                }
            }
        }

        public int Count
        {
            get
            {
                lock (_sync)
                {
                    return Load().Count;
                }
            }
        }

        public void Append(ChangeLogEntry entry)
        {
            if (entry == null) throw new ArgumentNullException(nameof(entry));

            var stored = Copy(entry);
            lock (_sync)
            {
                var list = Load();
                stored.Id = checked(_lastId + 1);
                if (stored.Utc == default(DateTime))
                    stored.Utc = DateTime.UtcNow;
                else if (stored.Utc.Kind == DateTimeKind.Local)
                    stored.Utc = stored.Utc.ToUniversalTime();

                // Compact with the new entry in a single replacement. A failed rewrite
                // cannot report an append failure after its record was already durable.
                if (list.Count >= HardMaxEntries + CompactionBatch)
                {
                    var next = list.GetRange(list.Count - HardMaxEntries + 1, HardMaxEntries - 1);
                    next.Add(stored);
                    Rewrite(next);
                }
                else
                {
                    AppendLine(stored);
                    list.Add(stored);
                }
                _lastId = stored.Id;
                entry.Id = stored.Id;
                entry.Utc = stored.Utc;
            }

            var handler = Appended;
            if (handler != null)
                handler(Copy(stored));
        }

        public IReadOnlyList<ChangeLogEntry> Query(int max = 500, Guid? ruleId = null)
        {
            if (max <= 0)
                return new List<ChangeLogEntry>();

            lock (_sync)
            {
                var list = Load();
                var result = new List<ChangeLogEntry>(Math.Min(max, list.Count));
                for (var i = list.Count - 1; i >= 0 && result.Count < max; i--)
                {
                    var entry = list[i];
                    if (ruleId.HasValue && entry.RuleId != ruleId.Value)
                        continue;

                    result.Add(Copy(entry));
                }

                return result;
            }
        }

        public IReadOnlyList<ChangeLogEntry> QueryAfter(long afterId, int max)
        {
            if (max <= 0)
                return new List<ChangeLogEntry>();

            lock (_sync)
            {
                var list = Load();
                var start = LowerBound(list, afterId);
                var count = Math.Min(max, list.Count - start);
                if (count <= 0)
                    return new List<ChangeLogEntry>();

                var result = new List<ChangeLogEntry>(count);
                for (var i = 0; i < count; i++)
                    result.Add(Copy(list[start + i]));
                return result;
            }
        }

        public void Trim(int keep)
        {
            if (keep < 0)
                keep = 0;

            lock (_sync)
            {
                var list = Load();
                if (list.Count <= keep)
                    return;

                Rewrite(list.GetRange(list.Count - keep, keep));
            }
        }

        public int Maintenance(DateTime cutoffUtc, int maxKeep)
        {
            lock (_sync)
            {
                var list = Load();
                int retain = 0;
                for (int i = list.Count - 1; i >= 0 && (maxKeep <= 0 || retain < maxKeep); i--)
                    if (list[i].Utc >= cutoffUtc) retain++;

                if (retain == list.Count) return 0;
                var next = new List<ChangeLogEntry>(retain);
                for (int i = list.Count - 1; i >= 0 && next.Count < retain; i--)
                    if (list[i].Utc >= cutoffUtc) next.Add(list[i]);
                next.Reverse();
                Rewrite(next);
                return list.Count - retain;
            }
        }

        public void Clear()
        {
            lock (_sync)
            {
                CloseWriter();
                try { File.Delete(_path); }
                catch (DirectoryNotFoundException) { }
                _cache = new List<ChangeLogEntry>();
                _lastId = 0;
                _needsSeparator = false;
            }
        }

        public void Flush()
        {
            lock (_sync)
            {
                CloseWriter();
            }
        }

        private static ChangeLogEntry Copy(ChangeLogEntry entry)
        {
            return new ChangeLogEntry
            {
                Id = entry.Id, Utc = entry.Utc, RuleId = entry.RuleId, Module = entry.Module,
                KeyPath = entry.KeyPath, ValueName = entry.ValueName, OldData = entry.OldData,
                NewData = entry.NewData, Action = entry.Action, Result = entry.Result,
                Origin = entry.Origin, Message = entry.Message
            };
        }

        private List<ChangeLogEntry> Load()
        {
            if (_cache != null)
                return _cache;

            var list = new List<ChangeLogEntry>();
            bool legacy = false;
            bool transcode = false;
            try
            {
                using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read))
                using (var reader = new StreamReader(stream, Encoding.UTF8, true))
                {
                    // Appending UTF-8 to an older UTF-16 log would break all future reads.
                    while (reader.Peek() >= 0 && char.IsWhiteSpace((char)reader.Peek()))
                        reader.Read();
                    legacy = reader.Peek() == '[';
                    transcode = reader.CurrentEncoding.CodePage != Encoding.UTF8.CodePage;
                    if (!legacy)
                    {
                        string line;
                        while ((line = reader.ReadLine()) != null)
                        {
                            if (string.IsNullOrWhiteSpace(line)) continue;
                            try
                            {
                                var row = JsonConvert.DeserializeObject<ChangeLogEntry>(line, LineSettings);
                                if (row != null) list.Add(row);
                            }
                            catch (JsonException)
                            {
                                // A damaged line does not invalidate the surrounding records.
                            }
                        }
                        if (!transcode && stream.Length != 0)
                        {
                            stream.Seek(-1, SeekOrigin.End);
                            _needsSeparator = stream.ReadByte() != '\n';
                        }
                    }
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }

            if (legacy)
            {
                list = JsonFile.Read<List<ChangeLogEntry>>(_path) ?? list;
                list.RemoveAll(item => item == null);
            }

            // Most logs already have increasing IDs. Only sort out-of-order
            // input, preserving file order for duplicate and missing IDs.
            for (int i = 1; i < list.Count; i++)
                if (list[i].Id < list[i - 1].Id)
                {
                    list = list.OrderBy(entry => entry.Id).ToList();
                    break;
                }

            long previous = 0;
            bool reindex = list.Count > 0 && list[list.Count - 1].Id >= long.MaxValue - list.Count - HardMaxEntries;
            foreach (var entry in list)
            {
                if (reindex || entry.Id <= previous) entry.Id = previous + 1;
                previous = entry.Id;
                if (entry.Utc == default(DateTime)) entry.Utc = DateTime.UtcNow;
            }

            // Even [] must be migrated before appending the first JSON line.
            if (legacy || transcode || reindex)
                Rewrite(list);
            else
            {
                _cache = list;
                _lastId = previous;
            }
            return _cache;
        }

        private static int LowerBound(List<ChangeLogEntry> list, long afterId)
        {
            var low = 0;
            var high = list.Count;
            while (low < high)
            {
                var mid = low + ((high - low) / 2);
                if (list[mid].Id <= afterId)
                    low = mid + 1;
                else
                    high = mid;
            }

            return low;
        }

        private void AppendLine(ChangeLogEntry entry)
        {
            var json = JsonConvert.SerializeObject(entry, Formatting.None, LineSettings);
            if (_writer == null)
            {
                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                _writer = new StreamWriter(_path, true, new UTF8Encoding(false));
            }

            try
            {
                if (_needsSeparator) _writer.WriteLine();
                _writer.WriteLine(json);
                _writer.Flush();
                _needsSeparator = false;
            }
            catch (IOException)
            {
                // A partial line must not swallow the next successful append.
                _needsSeparator = true;
                try { CloseWriter(); }
                catch (IOException) { }
                throw;
            }
        }

        private void CloseWriter()
        {
            var writer = _writer;
            _writer = null;
            if (writer != null) writer.Dispose();
        }

        private void Rewrite(List<ChangeLogEntry> list)
        {
            CloseWriter();
            JsonFile.WriteAtomic(_path, writer =>
            {
                var serializer = JsonSerializer.Create(LineSettings);
                foreach (var row in list)
                {
                    serializer.Serialize(writer, row);
                    writer.WriteLine();
                }
            });
            _needsSeparator = false;
            _cache = list;
            _lastId = list.Count == 0 ? 0 : list[list.Count - 1].Id;
        }
    }
}
