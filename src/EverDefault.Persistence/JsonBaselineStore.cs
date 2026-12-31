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
        private List<BaselineRecord> _pending;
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
                if (_index == null)
                    _index = Load().ToLookup(b => b.RuleId);
                return _index[ruleId].Select(b => Copy(b, ruleId)).ToList();
            }
        }

        public void ReplaceForRule(Guid ruleId, IEnumerable<BaselineRecord> records)
        {
            if (records == null) throw new ArgumentNullException(nameof(records));
            // A throwing iterator must never erase existing rows or stage a partial batch.
            var incoming = records.Select(b => Copy(b, ruleId)).ToList();
            lock (_sync)
            {
                var list = _pending ?? new List<BaselineRecord>(Load());
                list.RemoveAll(b => b.RuleId == ruleId);
                list.AddRange(incoming);
                Persist(list);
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
                var list = _pending ?? new List<BaselineRecord>(Load());
                if (list.RemoveAll(b => wanted.Contains(b.RuleId)) > 0)
                    Persist(list);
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
                    commit(_path, _pending);
                    if (_pending != null) _cache = _pending;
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
                _index = null;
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
                    var next = _pending;
                    _pending = null;
                    _index = null;
                    Save(next);
                }
            }
        }

        private void Persist(List<BaselineRecord> list)
        {
            if (_batchDepth > 0)
            {
                _pending = list;
                _index = null;
                return;
            }

            Save(list);
        }

        private List<BaselineRecord> Load()
        {
            if (_cache == null)
            {
                // A damaged baseline is not evidence that the original value was absent.
                var rows = JsonFile.ReadStrict<List<BaselineRecord>>(_path) ?? new List<BaselineRecord>();
                if (rows.Contains(null))
                    throw new InvalidDataException("Invalid null baseline.");
                _cache = rows;
            }
            return _pending ?? _cache;
        }

        private void Save(List<BaselineRecord> list)
        {
            JsonFile.Write(_path, list);
            _cache = list;
            _index = null;
        }
    }
}
