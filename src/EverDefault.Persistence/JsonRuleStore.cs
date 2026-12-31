using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Core.Storage;
using EverDefault.Persistence.Json;

namespace EverDefault.Persistence
{
    public sealed class JsonRuleStore : IRuleStore
    {
        private readonly object _sync = new object();
        private readonly string _path;
        private List<RuleBase> _cache;
        private List<RuleBase> _ordered;
        private bool _staging;

        public JsonRuleStore(string path)
        {
            _path = path;
        }

        public JsonRuleStore()
            : this(DataPaths.RulesFile)
        {
        }

        public IReadOnlyList<RuleBase> GetAll()
        {
            lock (_sync)
            {
                if (_ordered == null)
                    _ordered = Load().OrderBy(r => r.Priority).ThenBy(r => r.Name).ToList();
                return RuleClone.CloneAll(_ordered);
            }
        }

        public RuleBase Get(Guid id)
        {
            lock (_sync)
            {
                return RuleClone.Clone(Load().FirstOrDefault(r => r.Id == id));
            }
        }

        public void Upsert(RuleBase rule)
        {
            if (rule == null) throw new ArgumentNullException(nameof(rule));
            UpsertMany(new[] { rule });
        }

        public void UpsertMany(IEnumerable<RuleBase> rules)
        {
            var incoming = RuleClone.CloneAll(rules);
            if (incoming.Count == 0)
                return;

            lock (_sync)
            {
                // Existing rules are private and never edited in place. Only the list
                // changes until the replacement file has been written successfully.
                var list = new List<RuleBase>(Load());
                var index = new Dictionary<Guid, int>(list.Count);
                for (var i = 0; i < list.Count; i++)
                    index[list[i].Id] = i;

                var now = DateTime.UtcNow;
                foreach (var rule in incoming)
                {
                    rule.UpdatedUtc = now;
                    int position;
                    if (index.TryGetValue(rule.Id, out position))
                    {
                        list[position] = rule;
                    }
                    else
                    {
                        index[rule.Id] = list.Count;
                        list.Add(rule);
                    }
                }

                Save(list);
            }
        }

        public void Delete(Guid id)
        {
            DeleteMany(new[] { id });
        }

        public void DeleteMany(IEnumerable<Guid> ids)
        {
            if (ids == null)
                return;

            var wanted = new HashSet<Guid>(ids);
            if (wanted.Count == 0)
                return;

            lock (_sync)
            {
                var list = new List<RuleBase>(Load());
                if (list.RemoveAll(r => wanted.Contains(r.Id)) > 0)
                    Save(list);
            }
        }

        public void ReplaceAll(IEnumerable<RuleBase> rules)
        {
            lock (_sync)
            {
                Save(RuleClone.CloneAll(rules));
            }
        }

        private List<RuleBase> Load()
        {
            if (_cache == null)
            {
                _cache = JsonFile.Read<List<RuleBase>>(_path) ?? new List<RuleBase>();
                _cache.RemoveAll(r => r == null);
            }
            return _cache;
        }

        // The service edits both stores synchronously in this lock order. Staging
        // keeps readers from seeing an uncommitted list and defers disk writes.
        internal void CommitWith(JsonBaselineStore baselines, Action editRules, Action editBaselines)
        {
            lock (_sync)
            {
                if (_staging) throw new InvalidOperationException("Nested rules transaction.");
                RuleFilePair.RequireClean(_path);
                var original = Load();
                var ordered = _ordered;
                _staging = true;
                try
                {
                    baselines.Stage(() =>
                    {
                        editRules();
                        editBaselines();
                    }, (baselinePath, rows) =>
                    {
                        if (ReferenceEquals(original, _cache))
                        {
                            if (rows != null) JsonFile.Write(baselinePath, rows);
                        }
                        else if (rows == null)
                            JsonFile.Write(_path, _cache);
                        else
                            RuleFilePair.Commit(_path, _cache, baselinePath, rows);
                    });
                }
                catch
                {
                    _cache = original;
                    _ordered = ordered;
                    throw;
                }
                finally { _staging = false; }
            }
        }

        private void Save(List<RuleBase> list)
        {
            if (!_staging)
            {
                RuleFilePair.RequireClean(_path);
                JsonFile.Write(_path, list);
            }
            _cache = list;
            _ordered = null;
        }
    }
}
