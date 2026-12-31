using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Model;

namespace EverDefault.Core.Engine
{
    internal static class DefaultAppConflicts
    {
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
            private bool _sharedWithOtherTargets;

            public Target(int order) { Order = order; }

            public void Add(int index, string choice, ref Target first)
            {
                if (first == null) first = this;
                else if (!ReferenceEquals(first, this))
                    _sharedWithOtherTargets = first._sharedWithOtherTargets = true;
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

            // Every member has only this target. No other target can produce a
            // duplicate pair, change its order, or contribute to its description.
            public bool CanGroup => _choices != null && !_sharedWithOtherTargets &&
                _choices.Values.Sum(rows => rows.Count) >= ConflictIndex.SharedThreshold;

            public Action Prepare(ConflictIndex reports, List<DefaultAppRule> apps, string key, bool protocol) => () =>
            {
                var group = _choices.Values.SelectMany(rows => rows).OrderBy(i => i).Select(i => apps[i]).ToList();
                reports.AddShared(group, i => (protocol ? group[i].ResolveProtocolProgId() :
                    group[i].ResolveProgId(key)) ?? string.Empty, StringComparer.OrdinalIgnoreCase,
                    (protocol ? "protocols " : "extensions ") + key + " map to different ProgIds");
            };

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
        internal static void AddTo(
            List<DefaultAppRule> rules, ConflictIndex reports)
        {
            var extensions = new Dictionary<string, Target>(StringComparer.OrdinalIgnoreCase);
            var protocols = new Dictionary<string, Target>(StringComparer.OrdinalIgnoreCase);
            for (int i = 0; i < rules.Count; i++)
            {
                var rule = rules[i];
                Target first = null;
                if (rule.Extensions != null)
                    foreach (var raw in rule.Extensions)
                    {
                        var key = DefaultAppRule.NormalizeExtension(raw);
                        if (key != null)
                            GetTarget(extensions, protocols, key).Add(i, rule.ResolveProgId(key), ref first);
                    }
                if (rule.Protocols == null) continue;
                var choice = rule.ResolveProtocolProgId();
                foreach (var raw in rule.Protocols)
                {
                    var key = DefaultAppRule.NormalizeProtocol(raw);
                    if (key != null)
                        GetTarget(protocols, extensions, key).Add(i, choice, ref first);
                }
            }

            var pairs = new HashSet<long>();
            var ordered = new List<OrderedReport>();
            void Collect(Dictionary<string, Target> index, Dictionary<string, Target> other, bool protocol)
            {
                foreach (var entry in index)
                {
                    var target = entry.Value;
                    // A protocol and an extension with the same spelling share
                    // an ordering slot. Such rows still need pair-level sorting.
                    if (target.CanGroup && !other.ContainsKey(entry.Key))
                    {
                        ordered.Add(new OrderedReport
                        {
                            Order = target.Order, AppendGroup = target.Prepare(reports, rules, entry.Key, protocol)
                        });
                    }
                    else target.Collect(pairs);
                }
            }
            Collect(extensions, protocols, false);
            Collect(protocols, extensions, true);
            if (ordered.Count == 0 && pairs.Count == 0) return;

            var cache = pairs.Count == 0 ? null : new AppDetails[rules.Count];
            ordered.Capacity = ordered.Count + pairs.Count;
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
            foreach (var row in ordered)
            {
                if (row.AppendGroup != null) row.AppendGroup();
                else reports.Add(row.Report);
            }
        }

        private struct OrderedReport
        {
            public int Order;
            public long Pair;
            public ConflictReport Report;
            public Action AppendGroup;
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
