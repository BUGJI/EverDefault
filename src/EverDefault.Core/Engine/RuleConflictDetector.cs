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
        {
            var reports = new List<ConflictReport>();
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
            if (apps.Count > 1) DetectDefaultAppConflicts(apps, reports);
            return reports;
        }

        /// <summary>Returns the set of rule ids involved in any conflict.</summary>
        public HashSet<System.Guid> ConflictingRuleIds(IEnumerable<RuleBase> rules)
        {
            var set = new HashSet<System.Guid>();
            foreach (var report in Detect(rules))
            {
                if (report.First != null) set.Add(report.First.Id);
                if (report.Second != null) set.Add(report.Second.Id);
            }
            return set;
        }

        private static void DetectCustomConflicts(
            List<CustomRegistryRule> rules, List<ConflictReport> reports)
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
                            members.Add(i);
                    }
                }

                // One stamp per later row avoids a pair-sized set when rules
                // share many literals. Preserve report order (first, second).
                var visited = new int[group.Count];
                var hits = new List<int>();
                var patterns = hasPatterns ? new PatternIndex(group) : null;
                for (int i = 0; i < group.Count - 1; i++)
                {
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

        private static bool SameOutcome(CustomRegistryRule a, CustomRegistryRule b) =>
            a.MatchType == b.MatchType && a.Action == b.Action &&
            string.Equals(a.ExpectedData, b.ExpectedData, StringComparison.Ordinal);

        private static ConflictReport CustomReport(CustomRegistryRule a, CustomRegistryRule b) =>
            new ConflictReport
            {
                First = a, Second = b, Description = "key patterns overlap with different expected states"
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

        // Most shared targets agree. Store a single list until the first differing
        // choice, then enumerate only pairs from different choices. No pair table
        // is allocated for a large group pointing at the same application.
        private sealed class Target
        {
            private readonly List<int> _first = new List<int>();
            private string _choice;
            private int _last = -1;
            private Dictionary<string, List<int>> _choices;
            public readonly int Order;

            public Target(int order) { Order = order; }

            public void Add(int index, string choice)
            {
                if (_last == index) return;
                _last = index;
                // ResolveProgId and ResolveProtocolProgId return null or nonempty text.
                choice = choice ?? string.Empty;
                if (_first.Count == 0) _choice = choice;
                if (StringComparer.OrdinalIgnoreCase.Equals(_choice, choice))
                {
                    _first.Add(index);
                    return;
                }
                if (_choices == null)
                    _choices = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase)
                    {
                        { _choice, _first }
                    };
                if (!_choices.TryGetValue(choice, out var members))
                    _choices.Add(choice, members = new List<int>());
                members.Add(index);
            }

            public void Collect(HashSet<long> pairs)
            {
                if (_choices == null) return;
                var choices = _choices.Values.ToList();
                for (int i = 0; i < choices.Count; i++)
                    for (int j = i + 1; j < choices.Count; j++)
                        foreach (int a in choices[i])
                            foreach (int b in choices[j])
                                pairs.Add(((long)Math.Min(a, b) << 32) | (uint)Math.Max(a, b));
            }
        }

        // The legacy result order is the first shared target in the input, then
        // rule positions. That target may agree, while a later one conflicts.
        private static void DetectDefaultAppConflicts(
            List<DefaultAppRule> rules, List<ConflictReport> reports)
        {
            var extensions = new Dictionary<string, Target>(StringComparer.OrdinalIgnoreCase);
            var protocols = new Dictionary<string, Target>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rules.Count; i++)
            {
                var rule = rules[i];
                if (rule.Extensions != null)
                    foreach (var raw in rule.Extensions)
                    {
                        var key = DefaultAppRule.NormalizeExtension(raw);
                        if (key != null)
                            GetTarget(extensions, protocols, key).Add(i, rule.ResolveProgId(key));
                    }
                if (rule.Protocols == null) continue;
                var choice = rule.ResolveProtocolProgId();
                foreach (var raw in rule.Protocols)
                {
                    var key = DefaultAppRule.NormalizeProtocol(raw);
                    if (key != null)
                        GetTarget(protocols, extensions, key).Add(i, choice);
                }
            }

            var pairs = new HashSet<long>();
            foreach (var target in extensions.Values) target.Collect(pairs);
            foreach (var target in protocols.Values) target.Collect(pairs);
            if (pairs.Count == 0) return;

            var cache = new AppDetails[rules.Count];
            var ordered = new List<OrderedReport>(pairs.Count);
            foreach (long key in pairs)
            {
                int i = (int)(key >> 32);
                int j = unchecked((int)key);
                var a = cache[i] ?? (cache[i] = new AppDetails(rules[i], extensions, protocols));
                var b = cache[j] ?? (cache[j] = new AppDetails(rules[j], extensions, protocols));
                int order = int.MaxValue;
                List<string> different = null;
                foreach (var ext in a.Extensions)
                {
                    if (b.Targets.Contains(extensions[ext].Order))
                        order = Math.Min(order, extensions[ext].Order);
                    if (b.ProgIds.TryGetValue(ext, out var other) &&
                        !StringComparer.OrdinalIgnoreCase.Equals(a.ProgIds[ext], other))
                        (different ?? (different = new List<string>())).Add(ext);
                }

                bool byExtension = different != null;
                foreach (var protocol in a.Protocols)
                {
                    if (b.Targets.Contains(protocols[protocol].Order))
                        order = Math.Min(order, protocols[protocol].Order);
                    if (!byExtension && b.ProtocolKeys.Contains(protocol) &&
                        !StringComparer.OrdinalIgnoreCase.Equals(a.ProtocolChoice, b.ProtocolChoice))
                        (different ?? (different = new List<string>())).Add(protocol);
                }
                if (different == null) continue;
                var reason = (byExtension ? "extensions " : "protocols ") +
                    string.Join(",", different) + " map to different ProgIds";
                ordered.Add(new OrderedReport
                {
                    Order = order, Pair = key,
                    Report = new ConflictReport { First = rules[i], Second = rules[j], Description = reason }
                });
            }
            ordered.Sort((a, b) => a.Order != b.Order ? a.Order.CompareTo(b.Order) : a.Pair.CompareTo(b.Pair));
            foreach (var row in ordered) reports.Add(row.Report);
        }

        private struct OrderedReport
        {
            public int Order;
            public long Pair;
            public ConflictReport Report;
        }

        private static Target GetTarget(Dictionary<string, Target> index, Dictionary<string, Target> other, string key)
        {
            if (!index.TryGetValue(key, out var target))
            {
                // An unusual dot-prefixed protocol may share its spelling with an
                // extension. Keep the original ordering, but never compare across kinds.
                var order = other.TryGetValue(key, out var existing) ? existing.Order : index.Count + other.Count;
                index.Add(key, target = new Target(order));
            }
            return target;
        }

        // Build explanatory text only for rules participating in a conflict.
        private sealed class AppDetails
        {
            public readonly List<string> Extensions = new List<string>();
            public readonly Dictionary<string, string> ProgIds = new Dictionary<string, string>();
            public readonly List<string> Protocols = new List<string>();
            public readonly HashSet<string> ProtocolKeys = new HashSet<string>(StringComparer.Ordinal);
            public readonly string ProtocolChoice;
            public readonly HashSet<int> Targets = new HashSet<int>();

            public AppDetails(DefaultAppRule rule, Dictionary<string, Target> extensions,
                Dictionary<string, Target> protocols)
            {
                if (rule.Extensions != null)
                    foreach (var raw in rule.Extensions)
                    {
                        var key = DefaultAppRule.NormalizeExtension(raw);
                        if (key == null || !Targets.Add(extensions[key].Order)) continue;
                        Extensions.Add(key);
                        ProgIds.Add(key, rule.ResolveProgId(key));
                    }

                ProtocolChoice = rule.ResolveProtocolProgId();
                if (rule.Protocols == null) return;
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                foreach (var raw in rule.Protocols)
                {
                    var key = DefaultAppRule.NormalizeProtocol(raw);
                    if (key == null || !seen.Add(key)) continue;
                    Protocols.Add(key);
                    ProtocolKeys.Add(key);
                    Targets.Add(protocols[key].Order);
                }
            }
        }

    }
}
