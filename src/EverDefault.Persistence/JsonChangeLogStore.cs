using System;
using System.Collections.Generic;
using System.Globalization;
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
        private const int MaxRecordChars = 16 * 1024 * 1024;
        private static readonly Encoding Utf8 = new UTF8Encoding(false, true);
        private static readonly byte[] NewLine = Utf8.GetBytes(Environment.NewLine);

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
        private readonly JsonSerializer _serializer = JsonSerializer.Create(LineSettings);
        private readonly byte[] _appendBuffer = new byte[4096];
        private StringWriter _line = new StringWriter(CultureInfo.InvariantCulture);
        private List<ChangeLogEntry> _cache;
        private Dictionary<Guid, List<ChangeLogEntry>> _byRule;
        private DateTime _oldestUtc = DateTime.MaxValue;
        private Dictionary<ChangeLogEntry, string> _compactedLines;
        private long _lastId;
        private bool _needsSeparator;
        private bool _preserveOnRewrite;
        private FileStream _writer;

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
                if (_lastId == long.MaxValue)
                {
                    // A long-running process can reach the limit after startup.
                    list = list.Select(Copy).ToList();
                    for (int i = 0; i < list.Count; i++) list[i].Id = i + 1;
                    Rewrite(list);
                }
                stored.Id = checked(_lastId + 1);
                if (stored.Utc == default(DateTime))
                    stored.Utc = DateTime.UtcNow;
                else if (stored.Utc.Kind == DateTimeKind.Local)
                    stored.Utc = stored.Utc.ToUniversalTime();
                else if (stored.Utc.Kind == DateTimeKind.Unspecified)
                    stored.Utc = DateTime.SpecifyKind(stored.Utc, DateTimeKind.Utc);

                // Compact with the new entry in a single replacement. A failed rewrite
                // cannot report an append failure after its record was already durable.
                if (list.Count >= HardMaxEntries + CompactionBatch)
                {
                    var next = list.GetRange(list.Count - HardMaxEntries + 1, HardMaxEntries - 1);
                    next.Add(stored);
                    Rewrite(next, compact: true);
                }
                else
                {
                    AppendLine(SerializeLine(stored));
                    list.Add(stored);
                    if (_byRule != null) Index(_byRule, stored);
                    if (stored.Utc < _oldestUtc) _oldestUtc = stored.Utc;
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
                return Array.Empty<ChangeLogEntry>();

            lock (_sync)
            {
                var list = Load();
                if (ruleId.HasValue)
                {
                    // Normal unfiltered polling never pays for an index.
                    if (_byRule == null)
                    {
                        var index = new Dictionary<Guid, List<ChangeLogEntry>>();
                        foreach (var row in list) Index(index, row);
                        _byRule = index;
                    }
                    if (!_byRule.TryGetValue(ruleId.Value, out list))
                        return Array.Empty<ChangeLogEntry>();
                }
                var result = new ChangeLogEntry[Math.Min(max, list.Count)];
                for (int i = 0; i < result.Length; i++)
                    result[i] = Copy(list[list.Count - 1 - i]);
                return result;
            }
        }

        private static void Index(Dictionary<Guid, List<ChangeLogEntry>> index, ChangeLogEntry row)
        {
            if (!row.RuleId.HasValue) return;
            if (!index.TryGetValue(row.RuleId.Value, out var rows))
                index.Add(row.RuleId.Value, rows = new List<ChangeLogEntry>());
            rows.Add(row);
        }

        public IReadOnlyList<ChangeLogEntry> QueryAfter(long afterId, int max)
        {
            if (max <= 0)
                return Array.Empty<ChangeLogEntry>();

            lock (_sync)
            {
                var list = Load();
                if (afterId >= _lastId || list.Count == 0) return Array.Empty<ChangeLogEntry>();
                var start = LowerBound(list, afterId);
                var count = Math.Min(max, list.Count - start);
                var result = new ChangeLogEntry[count];
                for (var i = 0; i < count; i++)
                    result[i] = Copy(list[start + i]);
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
                var limit = maxKeep <= 0 ? list.Count : Math.Min(maxKeep, list.Count);
                List<ChangeLogEntry> next;
                if (_oldestUtc >= cutoffUtc)
                {
                    if (limit == list.Count) return 0;
                    next = list.GetRange(list.Count - limit, limit);
                }
                else
                {
                    // The clock can move backwards; only IDs are ordered.
                    next = new List<ChangeLogEntry>(limit);
                    for (int i = list.Count - 1; i >= 0 && next.Count < limit; i--)
                        if (list[i].Utc >= cutoffUtc) next.Add(list[i]);
                    next.Reverse();
                }
                Rewrite(next);
                return list.Count - next.Count;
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
                _byRule = null;
                _compactedLines = null;
                _oldestUtc = DateTime.MaxValue;
                _lastId = 0;
                _needsSeparator = false;
                _preserveOnRewrite = false;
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
            if (_cache != null) return _cache;

            var replay = new Replay();
            bool legacy = false;
            bool transcode = false;
            try
            {
                using (var stream = new FileStream(_path, FileMode.Open, FileAccess.Read, FileShare.Read))
                {
                    // Preserve support for BOM-marked UTF-16/32. For UTF-8, use an
                    // invalid raw JSON character to isolate a bad byte to its line.
                    var encoding = Encoding.GetEncoding(Encoding.UTF8.CodePage,
                        EncoderFallback.ExceptionFallback, new DecoderReplacementFallback("\u001a"));
                    using (var reader = new StreamReader(stream, encoding, true))
                    {
                        while (reader.Peek() >= 0 && char.IsWhiteSpace((char)reader.Peek()))
                            reader.Read();
                        legacy = reader.Peek() == '[';
                        transcode = reader.CurrentEncoding.CodePage != Encoding.UTF8.CodePage;
                        if (legacy)
                            replay.ReadArray(reader);
                        else
                            replay.ReadLines(reader);
                        if (!transcode && !legacy && stream.Length != 0)
                        {
                            stream.Seek(-1, SeekOrigin.End);
                            _needsSeparator = stream.ReadByte() != '\n';
                        }
                    }
                }
            }
            catch (FileNotFoundException) { }
            catch (DirectoryNotFoundException) { }

            var list = replay.Finish();
            _preserveOnRewrite = replay.Incomplete;
            long previous = 0;
            var oldest = DateTime.MaxValue;
            bool reindex = list.Count > 0 && list[list.Count - 1].Id >= long.MaxValue - list.Count - HardMaxEntries;
            foreach (var entry in list)
            {
                if (reindex || entry.Id <= previous) entry.Id = previous + 1;
                previous = entry.Id;
                if (entry.Utc == default(DateTime)) entry.Utc = DateTime.UtcNow;
                if (entry.Utc < oldest) oldest = entry.Utc;
            }

            // Even [] must be migrated before appending the first JSON line.
            if (legacy || transcode || reindex)
                Rewrite(list);
            else
            {
                _cache = list;
                _oldestUtc = oldest;
                _lastId = previous;
            }
            return _cache;
        }

        /// <summary>
        /// Replay has a bounded working set even if an interrupted write left a
        /// huge unterminated line. Keep the original file until an atomic rewrite
        /// can archive it. A normal, complete JSONL log is never rewritten on read.
        /// </summary>
        private sealed class Replay : IArrayPool<char>
        {
            private const int Window = HardMaxEntries + CompactionBatch;
            private const int MaxTextChars = 32 * 1024 * 1024;
            private List<ChangeLogEntry> _rows = new List<ChangeLogEntry>();
            private long _textChars;
            private bool _unordered;
            private readonly JsonSerializer _lineReader = JsonSerializer.Create(LineSettings);
            private char[] _readBuffer;
            public bool Incomplete { get; private set; }

            // Each line still gets an independent parser so a broken row cannot
            // poison the next one. Reuse just its scratch array within this replay.
            public char[] Rent(int minimumLength)
            {
                var buffer = _readBuffer;
                _readBuffer = null;
                return buffer != null && buffer.Length >= minimumLength ? buffer : new char[minimumLength];
            }

            public void Return(char[] array)
            {
                if (array != null && array.Length <= 8192) _readBuffer = array;
            }

            public void ReadLines(TextReader reader)
            {
                _lineReader.CheckAdditionalContent = true;
                var buffer = new char[8192];
                var line = new StringBuilder();
                bool skip = false;
                int count;
                while ((count = reader.Read(buffer, 0, buffer.Length)) > 0)
                {
                    int start = 0;
                    for (int i = 0; i <= count; i++)
                    {
                        if (i < count && buffer[i] != '\n' && buffer[i] != '\r') continue;
                        if (!skip && line.Length + i - start > MaxRecordChars)
                        {
                            Incomplete = skip = true;
                            line = new StringBuilder();
                        }
                        if (!skip) line.Append(buffer, start, i - start);
                        if (i == count) break;
                        if (line.Length != 0) ReadLine(line.ToString());
                        if (line.Capacity > 65536) line = new StringBuilder();
                        else line.Clear();
                        skip = false;
                        start = i + 1;
                    }
                }
                if (line.Length != 0) ReadLine(line.ToString());
            }

            private void ReadLine(string text)
            {
                if (string.IsNullOrWhiteSpace(text)) return;
                if (text.IndexOf('\u001a') >= 0 || text.IndexOf('\0') >= 0) { Incomplete = true; return; }
                try
                {
                    using (var json = new JsonTextReader(new StringReader(text)) { ArrayPool = this })
                        Add(_lineReader.Deserialize<ChangeLogEntry>(json));
                }
                catch (JsonException) { Incomplete = true; }
            }

            public void ReadArray(TextReader reader)
            {
                // Deserialize one record at a time so a truncated last item cannot
                // invalidate earlier records. Also accept old [] + JSONL files.
                var input = new RecordReader(reader);
                using (var json = new JsonTextReader(input) { SupportMultipleContent = true })
                {
                    var serializer = JsonSerializer.Create(LineSettings);
                    bool inside = false;
                    try
                    {
                        while (json.Read())
                        {
                            if (json.TokenType == JsonToken.StartArray && !inside)
                                inside = true;
                            else if (json.TokenType == JsonToken.EndArray && inside)
                                inside = false;
                            else if (json.TokenType == JsonToken.StartObject)
                                Add(serializer.Deserialize<ChangeLogEntry>(json));
                            else if (json.TokenType != JsonToken.Null && json.TokenType != JsonToken.Comment)
                            {
                                Incomplete = true;
                                return;
                            }
                            input.ResetLimit();
                        }
                        if (inside) Incomplete = true;
                    }
                    catch (JsonException) { Incomplete = true; }
                    catch (InvalidDataException) { Incomplete = true; }
                }
            }

            private void Add(ChangeLogEntry row)
            {
                if (row == null) return;
                if (_rows.Count > 0 && row.Id < _rows[_rows.Count - 1].Id) _unordered = true;
                _rows.Add(row);
                _textChars += TextSize(row);
                // Batch the count-based eviction instead of shifting the list for every line.
                if (_rows.Count >= 2 * Window || _textChars > MaxTextChars) Finish();
            }

            private static long TextSize(ChangeLogEntry row)
            {
                return (long)(row.Message?.Length ?? 0) + (row.KeyPath?.Length ?? 0) +
                    (row.ValueName?.Length ?? 0) + (row.OldData?.Length ?? 0) +
                    (row.NewData?.Length ?? 0) + (row.Action?.Length ?? 0) + (row.Result?.Length ?? 0);
            }

            public List<ChangeLogEntry> Finish()
            {
                if (_unordered)
                {
                    _rows = _rows.OrderBy(row => row.Id).ToList();
                    _unordered = false;
                }
                int remove = 0;
                while (remove < _rows.Count && (_rows.Count - remove > Window || _textChars > MaxTextChars))
                    _textChars -= TextSize(_rows[remove++]);
                if (remove > 0)
                {
                    _rows.RemoveRange(0, remove);
                    Incomplete = true;
                }
                return _rows;
            }

            // JsonTextReader buffers ahead. Allow one extra chunk at a boundary,
            // but never let an unterminated string grow with the entire legacy file.
            private sealed class RecordReader : TextReader
            {
                private readonly TextReader _reader;
                private int _remaining;
                private bool _invalidEncoding;
                public RecordReader(TextReader reader) { _reader = reader; ResetLimit(); }
                public void ResetLimit() { _remaining = MaxRecordChars + 4096; }
                public override int Read(char[] buffer, int index, int count)
                {
                    // ResetLimit is called after earlier tokens buffered ahead of a
                    // bad byte. It must never allow the next chunk to fill that gap.
                    if (_invalidEncoding) throw new InvalidDataException("Invalid log encoding.");
                    if (_remaining == 0) throw new InvalidDataException("Log record too long.");
                    int read = _reader.Read(buffer, index, Math.Min(4096, Math.Min(count, _remaining)));
                    // A permissive JSON parser can accept raw control characters in
                    // a string. Expose only the intact prefix before a decoding error.
                    var bad = Array.IndexOf(buffer, '\u001a', index, read);
                    if (bad >= 0)
                    {
                        _invalidEncoding = true;
                        if (bad == index) throw new InvalidDataException("Invalid log encoding.");
                        return bad - index;
                    }
                    _remaining -= read;
                    return read;
                }
            }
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

        // All serializers and buffers here are local to the store and protected
        // by _sync. Validate the canonical line on rewrite too: omitted defaults
        // and JSON escaping can expand a previously readable row past the limit.
        private string SerializeLine(ChangeLogEntry entry)
        {
            var buffer = _line.GetStringBuilder();
            try
            {
                _serializer.Serialize(_line, entry);
                if (buffer.Length > MaxRecordChars)
                    throw new InvalidDataException("Log entry exceeds the maximum recoverable line length.");
                return buffer.ToString();
            }
            finally
            {
                if (buffer.Capacity > 65536) _line = new StringWriter(CultureInfo.InvariantCulture);
                else buffer.Clear();
            }
        }

        private void AppendLine(string json)
        {
            int prefix = _needsSeparator ? NewLine.Length : 0;
            int size = prefix + Utf8.GetByteCount(json) + NewLine.Length;
            var bytes = size <= _appendBuffer.Length ? _appendBuffer : new byte[size];
            if (prefix != 0) Buffer.BlockCopy(NewLine, 0, bytes, 0, prefix);
            Utf8.GetBytes(json, 0, json.Length, bytes, prefix);
            Buffer.BlockCopy(NewLine, 0, bytes, size - NewLine.Length, NewLine.Length);
            if (_writer == null)
            {
                var directory = Path.GetDirectoryName(_path);
                if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
                _writer = new FileStream(_path, FileMode.Append, FileAccess.Write, FileShare.Read);
            }

            long start = _writer.Position;
            try
            {
                _writer.Write(bytes, 0, size);
                _writer.Flush();
                _needsSeparator = false;
            }
            catch (IOException)
            {
                // Do not publish a failed record. Roll back a short write while
                // holding the writer handle. If that fails, isolate the partial
                // line on retry and archive the original before any replacement.
                try { _writer.SetLength(start); }
                catch (IOException)
                {
                    _needsSeparator = true;
                    _preserveOnRewrite = true;
                }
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

        private void Rewrite(List<ChangeLogEntry> list, bool compact = false)
        {
            CloseWriter();
            // A saturated log rewrites nearly the same 10,000 immutable records
            // every 257 appends. Cache only canonical lines from a full compaction,
            // not the original untrusted JSON. Trim and maintenance release them.
            var lines = compact ? new Dictionary<ChangeLogEntry, string>(list.Count) : null;
            int remainingChars = 2 * 1024 * 1024;
            var oldest = DateTime.MaxValue;
            JsonFile.WriteAtomic(_path, writer =>
            {
                foreach (var row in list)
                {
                    string json;
                    if (_compactedLines == null || !_compactedLines.TryGetValue(row, out json))
                        json = SerializeLine(row);
                    writer.WriteLine(json);
                    if (row.Utc < oldest) oldest = row.Utc;
                    if (lines != null && json.Length <= remainingChars && json.Length <= 8192)
                    {
                        lines.Add(row, json);
                        remainingChars -= json.Length;
                    }
                }
            }, _preserveOnRewrite);
            _compactedLines = lines;
            _byRule = null;
            _oldestUtc = oldest;
            _preserveOnRewrite = false;
            _needsSeparator = false;
            _cache = list;
            _lastId = list.Count == 0 ? 0 : list[list.Count - 1].Id;
        }
    }
}
