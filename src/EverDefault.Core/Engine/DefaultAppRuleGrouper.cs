using System;
using System.Collections.Generic;
using EverDefault.Core.Model;

namespace EverDefault.Core.Engine
{
    /// <summary>
    /// One-time upgrade for rules created before grouped default-apps existed: rules that
    /// lock several extensions of the same application (one extension per rule, each with
    /// its own ProgId) are merged into a single <see cref="DefaultAppRule"/> that carries a
    /// per-extension <see cref="DefaultAppRule.ProgIdMap"/>.
    /// The operation is idempotent: grouped rules are skipped.
    /// </summary>
    public static class DefaultAppRuleGrouper
    {
        /// <summary>Merges legacy per-extension rules in place. Returns true when anything changed.</summary>
        public static bool Upgrade(IList<RuleBase> rules)
        {
            if (rules == null || rules.IsReadOnly)
                return false;

            var groups = new Dictionary<string, List<DefaultAppRule>>(StringComparer.OrdinalIgnoreCase);
            var hasCandidates = false;

            foreach (var rule in rules)
            {
                var app = rule as DefaultAppRule;
                if (!IsLegacyExtension(app))
                    continue;

                var key = app.GetAppKey();
                if (key == null)
                    continue;

                List<DefaultAppRule> list;
                if (!groups.TryGetValue(key, out list))
                {
                    list = new List<DefaultAppRule>();
                    groups[key] = list;
                }

                list.Add(app);
                if (list.Count > 1)
                    hasCandidates = true;
            }

            if (!hasCandidates)
                return false;

            // A conflict affects an entire rule. Never extend one to unrelated files,
            // even when the overlapping entry belongs to a different application.
            var overlaps = FindOverlaps(rules);
            var removed = new HashSet<RuleBase>();
            foreach (var group in groups)
            {
                var list = group.Value;
                if (list.Count < 2)
                    continue;

                var primary = list[0];
                var extensions = new List<string>(list.Count);
                var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var app in list)
                {
                    var ext = DefaultAppRule.NormalizeExtension(app.Extensions[0]);
                    if (overlaps.Contains(ext) || !SameSettings(primary, app))
                        break;

                    extensions.Add(ext);
                    map.Add(ext, app.ProgId.Trim());
                }

                if (extensions.Count != list.Count)
                    continue;

                primary.Extensions = extensions;
                primary.ProgIdMap = map;
                primary.ProgId = null;
                if (string.IsNullOrWhiteSpace(primary.AppName))
                    primary.AppName = group.Key;

                primary.Name = BuildName(primary.AppName, extensions);
                primary.UpdatedUtc = DateTime.UtcNow;

                for (var i = 1; i < list.Count; i++)
                    removed.Add(list[i]);
            }

            if (removed.Count == 0)
                return false;

            var mutableList = rules as List<RuleBase>;
            if (mutableList != null)
                mutableList.RemoveAll(removed.Contains);
            else
            {
                for (var i = rules.Count - 1; i >= 0; i--)
                    if (removed.Contains(rules[i]))
                        rules.RemoveAt(i);
            }
            return true;
        }

        private static bool IsLegacyExtension(DefaultAppRule app)
        {
            // A shared ProgId is also valid for modern multi-extension rules.
            // Migrating them or protocol rows would discard their original grouping.
            if (app == null || app.Extensions == null || app.Extensions.Count != 1 ||
                (app.ProgIdMap != null && app.ProgIdMap.Count > 0) ||
                (app.Protocols != null && app.Protocols.Count > 0) ||
                !string.IsNullOrWhiteSpace(app.ProtocolProgId) || string.IsNullOrWhiteSpace(app.ProgId))
                return false;

            var raw = app.Extensions[0];
            return !string.IsNullOrWhiteSpace(raw) && raw.Trim() != ".";
        }

        private static HashSet<string> FindOverlaps(IList<RuleBase> rules)
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var overlaps = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var rule in rules)
            {
                var app = rule as DefaultAppRule;
                if (app == null || app.Extensions == null)
                    continue;

                foreach (var raw in app.Extensions)
                {
                    var ext = DefaultAppRule.NormalizeExtension(raw);
                    if (ext != null && !seen.Add(ext))
                        overlaps.Add(ext);
                }
            }
            return overlaps;
        }

        private static bool SameSettings(DefaultAppRule first, DefaultAppRule other)
        {
            return first.Enabled == other.Enabled && first.PausedUntilUtc == other.PausedUntilUtc &&
                   first.Mode == other.Mode && first.IntervalSeconds == other.IntervalSeconds &&
                   first.Action == other.Action && first.Priority == other.Priority &&
                   first.MinOs == other.MinOs && first.MaxOs == other.MaxOs &&
                   first.ManageOpenWith == other.ManageOpenWith &&
                   first.ManageFileAssociation == other.ManageFileAssociation &&
                   string.Equals(first.AppPath, other.AppPath, StringComparison.OrdinalIgnoreCase);
        }

        private static string BuildName(string appName, List<string> extensions)
        {
            var label = string.IsNullOrWhiteSpace(appName) ? "默认应用" : appName.Trim();
            if (extensions == null || extensions.Count == 0)
                return label;

            var extLabel = extensions.Count == 1
                ? extensions[0]
                : extensions[0] + " 等 " + extensions.Count + " 项";
            return extLabel + " → " + label;
        }
    }
}
