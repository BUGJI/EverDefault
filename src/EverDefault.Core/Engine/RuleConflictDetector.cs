using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Core.Util;

namespace EverDefault.Core.Engine
{
    /// <summary>
    /// Heuristic conflict detection: two enabled rules in the same module whose target
    /// spaces overlap but whose desired end-states differ are reported so the UI can ask
    /// the user to resolve them. Conflicting rules are not executed by the engine.
    /// </summary>
    public sealed class RuleConflictDetector
    {
        public IReadOnlyList<ConflictReport> Detect(IEnumerable<RuleBase> rules)
            => Detect(rules, out _);

        /// <summary>Indexes reports and affected rules in the same pass. Treat input rules as immutable.</summary>
        public IReadOnlyList<ConflictReport> Detect(IEnumerable<RuleBase> rules, out HashSet<Guid> affected)
        {
            var reports = new ConflictIndex();
            affected = reports.Affected;
            var custom = new List<CustomRegistryRule>();
            var apps = new List<DefaultAppRule>();
            foreach (var rule in rules)
            {
                if (rule == null || !rule.Enabled) continue;
                if (rule is CustomRegistryRule entry) custom.Add(entry);
                else if (rule is DefaultAppRule app) apps.Add(app);
                // NameSpace targets share the same end state and never conflict.
            }

            if (custom.Count > 1) DetectCustomConflicts(custom, reports);
            if (apps.Count > 1) DefaultAppConflicts.AddTo(apps, reports);
            return reports;
        }

        /// <summary>Returns the set of rule ids involved in any conflict.</summary>
        public HashSet<System.Guid> ConflictingRuleIds(IEnumerable<RuleBase> rules)
        {
            Detect(rules, out var ids);
            return ids;
        }

        private static void DetectCustomConflicts(
            List<CustomRegistryRule> rules, ConflictIndex reports)
        {
            var groups = new Dictionary<string, List<CustomRegistryRule>>(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in rules)
            {
                var name = rule.ValueName ?? string.Empty;
                if (!groups.TryGetValue(name, out var group))
                    groups.Add(name, group = new List<CustomRegistryRule>());
                group.Add(rule);
            }

            foreach (var group in groups.Values)
            {
                if (group.Count < 2 || group.All(rule => SameOutcome(group[0], rule)))
                    continue;

                // A mixed rule contributes to both indexes. Keep the fast literal-only
                // path free of prefix sorting and wildcard allocations.
                var literals = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
                bool hasPatterns = false;
                int largest = 0;
                for (int i = 0; i < group.Count; i++)
                {
                    var keys = group[i].KeyPatterns;
                    if (keys == null) continue;
                    foreach (var key in keys)
                    {
                        if (string.IsNullOrEmpty(key)) continue;
                        if (Wildcard.HasWildcard(key))
                        {
                            hasPatterns = true;
                            continue;
                        }
                        if (!literals.TryGetValue(key, out var members))
                            literals.Add(key, members = new List<int>());
                        if (members.Count == 0 || members[members.Count - 1] != i)
                        {
                            members.Add(i);
                            largest = Math.Max(largest, members.Count);
                        }
                    }
                }

                // A shared literal or identical wildcard guarantees overlap.
                if (group.Count >= ConflictIndex.SharedThreshold &&
                    (largest == group.Count || (hasPatterns && SamePattern(group))))
                {
                    reports.AddShared(group, i => Outcome(group[i]), null, CustomReason);
                    continue;
                }

                var patterns = hasPatterns ? new PatternIndex(group) : null;
                var compact = largest >= ConflictIndex.SharedThreshold
                    ? IndependentRows(group, literals, patterns, reports) : null;

                // One stamp per later row avoids a pair-sized set when rules
                // share many literals. Preserve report order (first, second).
                var visited = new int[group.Count];
                var hits = new List<int>();
                for (int i = 0; i < group.Count - 1; i++)
                {
                    if (compact?[i] != null)
                    {
                        compact[i]();
                        continue;
                    }
                    var first = group[i];
                    if (first.KeyPatterns == null || first.KeyPatterns.Count == 0) continue;
                    hits.Clear();
                    foreach (var key in first.KeyPatterns)
                    {
                        if (string.IsNullOrEmpty(key) || !literals.TryGetValue(key, out var members)) continue;
                        for (int p = members.Count - 1; p >= 0 && members[p] > i; p--)
                        {
                            int j = members[p];
                            if (visited[j] == i + 1) continue;
                            visited[j] = i + 1;
                            if (!SameOutcome(first, group[j])) hits.Add(j);
                        }
                    }
                    patterns?.Find(i, visited, hits);
                    hits.Sort();
                    foreach (int j in hits)
                        reports.Add(CustomReport(first, group[j]));
                }
            }
        }

        private static bool SamePattern(List<CustomRegistryRule> group)
        {
            var key = group[0].KeyPatterns?.FirstOrDefault();
            return Wildcard.HasWildcard(key) && group.All(r => r.KeyPatterns?.FirstOrDefault() == key);
        }

        // Keep an unrelated rule with the same value name from expanding a
        // whole dense bucket. Only isolate buckets with no cross-bucket edges.
        private static Action[] IndependentRows(List<CustomRegistryRule> group,
            Dictionary<string, List<int>> literals, PatternIndex patterns, ConflictIndex reports)
        {
            Action[] rows = null;
            foreach (var members in literals.Values)
            {
                if (members.Count < ConflictIndex.SharedThreshold || members.Any(i => group[i].KeyPatterns.Count != 1))
                    continue;
                if (patterns != null && members.Any(patterns.HasPatternCandidate)) continue;

                var subset = members.ConvertAll(i => group[i]);
                var append = reports.PrepareRows(subset, i => Outcome(subset[i]), null, CustomReason);
                if (rows == null) rows = new Action[group.Count];
                for (int j = 0; j < members.Count; j++)
                {
                    int row = j;
                    rows[members[j]] = () => append(row);
                }
            }
            return rows;
        }

        private static (ValueMatchType, RuleAction, string) Outcome(CustomRegistryRule rule) =>
            (rule.MatchType, rule.Action, rule.ExpectedData);

        private static bool SameOutcome(CustomRegistryRule a, CustomRegistryRule b) =>
            a.MatchType == b.MatchType && a.Action == b.Action &&
            string.Equals(a.ExpectedData, b.ExpectedData, StringComparison.Ordinal);

        private const string CustomReason = "key patterns overlap with different expected states";

        private static ConflictReport CustomReport(CustomRegistryRule a, CustomRegistryRule b) =>
            new ConflictReport
            {
                First = a, Second = b, Description = CustomReason
            };

        // In sorted order all paths below a prefix form one contiguous range. Link
        // each path to enclosing ranges as well, so queries can stay in input order
        // without building a set of all potentially overlapping pairs.
        private sealed class PatternIndex
        {
            private sealed class Path
            {
                internal string Text, Prefix, IndexKey;
                internal int Row, Position, End;
                internal bool Pattern;
                internal Path Parent, Next;
            }

            private readonly List<CustomRegistryRule> _rules;
            private readonly List<Path> _sorted = new List<Path>();
            private readonly Path[] _rows;

            internal PatternIndex(List<CustomRegistryRule> rules)
            {
                _rules = rules;
                _rows = new Path[rules.Count];
                HashSet<string> seen = null;
                for (int i = 0; i < rules.Count; i++)
                {
                    var keys = rules[i].KeyPatterns;
                    if (keys == null) continue;
                    if (keys.Count > 1)
                    {
                        if (seen == null) seen = new HashSet<string>(StringComparer.Ordinal);
                        else seen.Clear();
                    }
                    foreach (var text in keys)
                    {
                        if (string.IsNullOrEmpty(text) || (keys.Count > 1 && !seen.Add(text))) continue;
                        bool pattern = Wildcard.HasWildcard(text);
                        var prefix = pattern ? Wildcard.StaticPrefix(text) : text;
                        _rows[i] = new Path
                        {
                            Row = i, Next = _rows[i], Text = text, Pattern = pattern,
                            Prefix = prefix, IndexKey = IndexPrefix(prefix)
                        };
                        _sorted.Add(_rows[i]);
                    }
                }

                _sorted.Sort((a, b) =>
                {
                    int order = StringComparer.OrdinalIgnoreCase.Compare(a.IndexKey, b.IndexKey);
                    return order != 0 ? order : b.Pattern.CompareTo(a.Pattern);
                });
                Path parent = null;
                for (int i = 0; i < _sorted.Count; i++)
                {
                    var path = _sorted[i];
                    while (parent != null && !path.IndexKey.StartsWith(parent.IndexKey, StringComparison.OrdinalIgnoreCase))
                    {
                        parent.End = i;
                        parent = parent.Parent;
                    }
                    path.Parent = parent;
                    path.Position = i;
                    path.End = i + 1;
                    if (path.Pattern || path.IndexKey.Length < path.Text.Length)
                    {
                        parent = path;
                        path.End = _sorted.Count;
                    }
                }
            }

            // Invariant regex casing and ordinal-ignore-case are not identical for
            // every Unicode letter. Use a conservative range and verify actual keys.
            private static string IndexPrefix(string text)
            {
                for (int i = 0; i < text.Length; i++)
                {
                    char c = text[i];
                    if (c > 127 && (char.IsSurrogate(c) || char.ToUpperInvariant(c) != char.ToLowerInvariant(c)))
                        return text.Substring(0, i);
                }
                return text;
            }

            // Use precisely the same candidate boundaries as Find in both row
            // directions. An uncertain overlap stays on the general path.
            internal bool HasPatternCandidate(int row)
            {
                var literal = _rows[row]; // caller checked a single non-empty literal
                for (var parent = literal.Parent; parent != null; parent = parent.Parent)
                    if (parent.Pattern) return true;
                for (int p = literal.Position + 1; p < literal.End; p++)
                    if (_sorted[p].Pattern) return true;
                return false;
            }

            internal void Find(int row, int[] visited, List<int> hits)
            {
                for (var a = _rows[row]; a != null; a = a.Next)
                {
                    for (var parent = a.Parent; parent != null; parent = parent.Parent)
                        Check(a, parent, visited, hits);
                    for (int p = a.Position + 1; p < a.End; p++)
                        Check(a, _sorted[p], visited, hits);
                }
            }

            private void Check(Path a, Path b, int[] visited, List<int> hits)
            {
                if (b.Row <= a.Row || visited[b.Row] == a.Row + 1 || (!a.Pattern && !b.Pattern))
                    return;
                if (!SameOutcome(_rules[a.Row], _rules[b.Row]))
                {
                    if (!Overlap(a, b)) return;
                    hits.Add(b.Row);
                }
                visited[b.Row] = a.Row + 1;
            }

            private static bool Overlap(Path a, Path b)
            {
                // A literal is a single target, not every child of its parent.
                if (!a.Pattern) return Wildcard.IsMatch(a.Text, b.Text);
                if (!b.Pattern) return Wildcard.IsMatch(b.Text, a.Text);
                return a.Prefix.StartsWith(b.Prefix, StringComparison.OrdinalIgnoreCase)
                    || b.Prefix.StartsWith(a.Prefix, StringComparison.OrdinalIgnoreCase)
                    || Wildcard.IsMatch(a.Text, b.Text) || Wildcard.IsMatch(b.Text, a.Text);
            }
        }
    }
}
