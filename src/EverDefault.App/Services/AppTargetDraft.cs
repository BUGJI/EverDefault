using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Model;

namespace EverDefault.App
{
    // A replacement saves the whole rule under its original ID. A partial preview
    // must never silently remove targets or substitute a different application.
    internal static class AppTargetDraft
    {
        internal static string RetargetError(IReadOnlyList<string> targets, IReadOnlyList<MappingRow> preview)
        {
            const string stale = "预览与原规则不符，请重新扫描。";
            if (targets.Count == 0 || targets.Count != preview.Count) return stale;
            for (int i = 0; i < targets.Count; i++)
            {
                var row = preview[i];
                if (row == null || !string.Equals(row.Extension, targets[i], StringComparison.OrdinalIgnoreCase))
                    return stale;
                if (string.IsNullOrWhiteSpace(row.ProgId))
                    return "该应用不支持 " + targets[i] + "。为保留原规则的全部文件类型，请换一个应用或先拆分规则。";
            }
            return null;
        }

        // The simple protocol picker combines HTTP and HTTPS and resolves the
        // current defaults. It cannot represent a saved, explicit protocol handler.
        internal static bool NeedsAdvanced(DefaultAppRule rule) => rule?.Protocols?.Count > 0;

        internal static bool SameApp(AppInfo expected, AppInfo selected)
        {
            if (expected == null || selected == null) return false;
            return ReferenceEquals(expected, selected) ||
                (!string.IsNullOrWhiteSpace(expected.ExePath) &&
                 string.Equals(expected.ExePath, selected.ExePath, StringComparison.OrdinalIgnoreCase));
        }

        internal static bool ScanMatches(AppInfo requested, int version, AppInfo selected, int currentVersion) =>
            version == currentVersion && SameApp(requested, selected);

        internal static AppInfo Selection(IEnumerable<AppInfo> apps, AppInfo selected, string text)
        {
            if (string.IsNullOrWhiteSpace(text)) return null;
            var name = text.Trim();
            bool Matches(AppInfo app) =>
                string.Equals(name, app?.DisplayName?.Trim(), StringComparison.CurrentCultureIgnoreCase);
            if (Matches(selected)) return selected;
            // Free text must identify a single application, never the last scanned app.
            AppInfo found = null;
            foreach (var app in apps)
            {
                if (!Matches(app)) continue;
                if (found != null) return null;
                found = app;
            }
            return found;
        }

        internal static DefaultAppRule UnchangedFiles(DefaultAppRule loaded, IEnumerable<string> selected)
        {
            if (loaded == null || NeedsAdvanced(loaded) || loaded.Extensions == null) return null;
            var files = new HashSet<string>(loaded.Extensions.Select(DefaultAppRule.NormalizeExtension),
                StringComparer.OrdinalIgnoreCase);
            // Preserve target order, common ProgID, per-format overrides and extra fields
            // even when the checkboxes display the same targets in a different order.
            return files.SetEquals(selected) ? (DefaultAppRule)RuleClone.Clone(loaded) : null;
        }

        internal static bool CoversSelection(IReadOnlyList<DefaultAppRule> rules,
            IEnumerable<string> extensions, IEnumerable<string> protocols)
        {
            var files = new HashSet<string>(extensions, StringComparer.OrdinalIgnoreCase);
            var links = new HashSet<string>(protocols, StringComparer.OrdinalIgnoreCase);
            return files.SetEquals(rules.SelectMany(r => r.Extensions ?? Enumerable.Empty<string>())) &&
                   links.SetEquals(rules.SelectMany(r => r.Protocols ?? Enumerable.Empty<string>()));
        }
    }
}
