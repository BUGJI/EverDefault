using System;
using System.Collections;
using System.Collections.Generic;
using EverDefault.Core.Model;

namespace EverDefault.Core.Engine
{
    // Reports are ordered by their first rule. For a shared target store one row
    // per first rule and the positions of each equal outcome, never one per pair.
    // Irregular overlaps keep their existing explicit reports in contiguous runs.
    internal sealed class ConflictIndex : IReadOnlyList<ConflictReport>
    {
        // Avoid building a group index for a handful of pairs.
        internal const int SharedThreshold = 16;

        private sealed class Run
        {
            internal int End;
            internal List<ConflictReport> Explicit;
            internal RuleBase First;
            internal IReadOnlyList<RuleBase> Rules;
            internal List<int> Equal;
            internal int Rank;
            internal string Reason;

            internal ConflictReport Read(int offset)
            {
                if (Explicit != null) return Explicit[offset];

                // Equal[k] - k is the number of eligible entries before that
                // excluded position. Find how many exclusions precede our rank.
                int rank = Rank + offset;
                int lo = 0, hi = Equal.Count;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (Equal[mid] - mid <= rank) lo = mid + 1;
                    else hi = mid;
                }
                return new ConflictReport { First = First, Second = Rules[rank + lo], Description = Reason };
            }
        }

        private readonly List<Run> _runs = new List<Run>();
        internal HashSet<Guid> Affected { get; } = new HashSet<Guid>();
        public int Count { get; private set; }

        internal void Add(ConflictReport report)
        {
            var last = _runs.Count == 0 ? null : _runs[_runs.Count - 1];
            if (last?.Explicit == null)
            {
                last = new Run { Explicit = new List<ConflictReport>() };
                _runs.Add(last);
            }
            last.Explicit.Add(report);
            Count = checked(Count + 1);
            last.End = Count;
            Affected.Add(report.First.Id);
            Affected.Add(report.Second.Id);
        }

        // Each position belongs to exactly one outcome. Each row sees only later
        // positions with a different outcome. Count stays exact even with repeats.
        internal void AddShared<TKey>(IReadOnlyList<RuleBase> rules, Func<int, TKey> outcome,
            IEqualityComparer<TKey> comparer, string reason)
        {
            var append = PrepareRows(rules, outcome, comparer, reason);
            for (int i = 0; i < rules.Count - 1; i++) append(i);
        }

        // Different target groups can interleave in the original report order.
        // Prepare once, then append each row as its input position is reached.
        internal Action<int> PrepareRows<TKey>(IReadOnlyList<RuleBase> rules, Func<int, TKey> outcome,
            IEqualityComparer<TKey> comparer, string reason)
        {
            var classes = new Dictionary<TKey, List<int>>(comparer);
            var equal = new List<int>[rules.Count];
            var rank = new int[rules.Count];
            for (int i = 0; i < rules.Count; i++)
            {
                var key = outcome(i);
                if (!classes.TryGetValue(key, out var indices))
                    classes.Add(key, indices = new List<int>());
                equal[i] = indices;
                rank[i] = i - indices.Count;
                indices.Add(i);
            }
            if (classes.Count < 2) return _ => { };

            int firstDifferent = 1;
            while (equal[firstDifferent] == equal[0]) firstDifferent++;
            return i =>
            {
                int length = rules.Count - equal[i].Count - rank[i];
                if (length == 0) return;

                // Match the ID encounter order of a complete nested scan.
                if (i == 0)
                {
                    Affected.Add(rules[0].Id);
                    for (int j = 1; j < rules.Count; j++)
                        if (equal[j] != equal[0]) Affected.Add(rules[j].Id);
                }
                else Affected.Add(rules[i].Id);
                if (i == firstDifferent)
                    foreach (int j in equal[0]) Affected.Add(rules[j].Id);

                Count = checked(Count + length);
                _runs.Add(new Run
                {
                    First = rules[i], Rules = rules, Equal = equal[i],
                    Rank = rank[i], End = Count, Reason = reason
                });
            };
        }

        public ConflictReport this[int index]
        {
            get
            {
                if (index < 0 || index >= Count) throw new ArgumentOutOfRangeException(nameof(index));
                int lo = 0, hi = _runs.Count - 1;
                while (lo < hi)
                {
                    int mid = lo + (hi - lo) / 2;
                    if (_runs[mid].End <= index) lo = mid + 1;
                    else hi = mid;
                }
                return _runs[lo].Read(index - (lo == 0 ? 0 : _runs[lo - 1].End));
            }
        }

        public IEnumerator<ConflictReport> GetEnumerator()
        {
            int start = 0;
            foreach (var run in _runs)
            {
                for (int i = start; i < run.End; i++) yield return run.Read(i - start);
                start = run.End;
            }
        }

        IEnumerator IEnumerable.GetEnumerator() => GetEnumerator();
    }
}
