using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Core.Storage;
using EverDefault.Persistence.Json;

namespace EverDefault.Persistence
{
    public sealed class JsonBaselineStore : ICancelableBaselineStore
    {
        private readonly object _sync = new object();
        private readonly string _path;
        private List<BaselineRecord> _cache;
        private int _batchDepth;
        private PendingBatch _pending;
        private ILookup<Guid, BaselineRecord> _index;

        public JsonBaselineStore(string path)
        {
            _path = path;
        }

        public JsonBaselineStore()
            : this(DataPaths.BaselinesFile)
        {
        }

        public IReadOnlyList<BaselineRecord> GetForRule(Guid ruleId)
        {
            lock (_sync)
            {
                var rows = _pending?.Read(ruleId);
                if (rows == null)
                {
                    // The lookup describes committed rows only. Pending edits to other
                    // rules cannot invalidate it, even when a batch is cancelled.
                    if (_index == null)
                    {
                        // An unavailable file may reappear after a restore. Don't
                        // pin a fabricated empty snapshot on a read-only miss.
                        var loaded = Load(allowMissing: _batchDepth == 0);
                        if (loaded == null) return Array.Empty<BaselineRecord>();
                        _index = loaded.ToLookup(b => b.RuleId);
                    }
                    rows = _index[ruleId];
                }
                return rows.Select(b => Copy(b, ruleId)).ToList();
            }
        }

        public void ReplaceForRule(Guid ruleId, IEnumerable<BaselineRecord> records)
        {
            if (records == null) throw new ArgumentNullException(nameof(records));
            // A throwing iterator must never erase existing rows or stage a partial batch.
            var incoming = records.Select(b => Copy(b, ruleId)).ToList();
            lock (_sync)
            {
                if (_batchDepth > 0)
                {
                    Changes.Set(ruleId, incoming);
                    return;
                }
                var list = new List<BaselineRecord>(Load());
                list.RemoveAll(b => b.RuleId == ruleId);
                list.AddRange(incoming);
                Save(list);
            }
        }

        private static BaselineRecord Copy(BaselineRecord row, Guid id)
        {
            if (row == null) throw new ArgumentException("Baseline cannot contain a null row.");
            return new BaselineRecord
            {
                RuleId = id, KeyPath = row.KeyPath, ValueName = row.ValueName,
                Exists = row.Exists, ValueKind = row.ValueKind, Data = row.Data,
                KeyLastWriteTimeUtc = row.KeyLastWriteTimeUtc, CapturedUtc = row.CapturedUtc
            };
        }

        public void DeleteForRule(Guid ruleId)
        {
            DeleteForRules(new[] { ruleId });
        }

        public void DeleteForRules(IEnumerable<Guid> ruleIds)
        {
            if (ruleIds == null)
                return;

            var wanted = new HashSet<Guid>(ruleIds);
            if (wanted.Count == 0)
                return;

            lock (_sync)
            {
                if (_batchDepth > 0)
                {
                    foreach (var id in wanted) Changes.Set(id, null);
                    return;
                }
                var list = new List<BaselineRecord>(Load());
                if (list.RemoveAll(b => wanted.Contains(b.RuleId)) > 0)
                    Save(list);
            }
        }

        internal void Stage(Action edit, Action<string, List<BaselineRecord>> commit)
        {
            lock (_sync)
            {
                if (_batchDepth != 0) throw new InvalidOperationException("Baseline batch already open.");
                BeginBatch();
                try
                {
                    edit();
                    var next = _pending?.Merge(_cache);
                    commit(_path, next);
                    if (next != null)
                    {
                        _cache = next;
                        _index = null;
                    }
                }
                finally { CancelBatch(); }
            }
        }

        public void BeginBatch()
        {
            lock (_sync)
            {
                // Validate the file before the caller commits the matching rules.
                Load();
                _batchDepth++;
            }
        }

        public void CancelBatch()
        {
            lock (_sync)
            {
                _batchDepth = 0;
                _pending = null;
            }
        }

        public void EndBatch()
        {
            lock (_sync)
            {
                if (_batchDepth > 0)
                    _batchDepth--;

                if (_batchDepth == 0 && _pending != null)
                {
                    var batch = _pending;
                    _pending = null;
                    var next = batch.Merge(_cache);
                    if (next != null) Save(next);
                }
            }
        }

        private PendingBatch Changes => _pending ?? (_pending = new PendingBatch());

        // Replacing a rule used to remove its old rows from a flat list and append
        // the new rows. Keep that exact order without scanning the list for every edit.
        private sealed class PendingBatch
        {
            private readonly Dictionary<Guid, int> _positions = new Dictionary<Guid, int>();
            private readonly List<List<BaselineRecord>> _replacements = new List<List<BaselineRecord>>();

            internal void Set(Guid id, List<BaselineRecord> rows)
            {
                if (_positions.TryGetValue(id, out var old) && old >= 0)
                    _replacements[old] = null; // release the superseded rows
                _positions[id] = rows == null ? -1 : _replacements.Count;
                if (rows != null) _replacements.Add(rows);
            }

            internal IEnumerable<BaselineRecord> Read(Guid id)
            {
                if (!_positions.TryGetValue(id, out var position)) return null;
                if (position < 0) return Array.Empty<BaselineRecord>(); // deleted
                return _replacements[position];
            }

            internal List<BaselineRecord> Merge(List<BaselineRecord> original)
            {
                var next = new List<BaselineRecord>(original.Count);
                foreach (var row in original)
                    if (!_positions.ContainsKey(row.RuleId)) next.Add(row);
                // Deleting missing IDs alone must not write a new file. An explicit
                // empty replacement still counts as a write, as in the non-batch path.
                if (_replacements.Count == 0 && next.Count == original.Count) return null;
                foreach (var rows in _replacements)
                    if (rows != null) next.AddRange(rows);
                return next;
            }
        }

        private List<BaselineRecord> Load(bool allowMissing = false)
        {
            if (_cache == null)
            {
                // A damaged baseline is not evidence that the original value was absent.
                var rows = JsonFile.ReadStrict<List<BaselineRecord>>(_path);
                if (rows == null)
                {
                    if (allowMissing) return null;
                    rows = new List<BaselineRecord>();
                }
                if (rows.Any(row => row == null || !row.HasExistenceState()))
                    throw new InvalidDataException("Invalid baseline or missing Exists field.");
                _cache = rows;
            }
            return _cache;
        }

        private void Save(List<BaselineRecord> list)
        {
            JsonFile.Write(_path, list);
            _cache = list;
            _index = null;
        }
    }
}
