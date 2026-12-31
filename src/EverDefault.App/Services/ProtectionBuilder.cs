using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows.Media;
using EverDefault.Core.Model;
using EverDefault.Registry.Associations;

namespace EverDefault.App
{
    /// <summary>A friendly, app-centric view over one or more underlying rules.</summary>
    public sealed class ProtectionItem : ObservableObject
    {
        private bool _enabled;
        private bool _paused;
        private string _statusText;
        private string _statusShort;
        private ImageSource _iconSource;

        public string Title { get; set; }

        public string Subtitle { get; set; }

        public string ModuleText { get; set; }

        public ImageSource IconSource
        {
            get { return _iconSource; }
            set
            {
                if (Set(ref _iconSource, value))
                    OnPropertyChanged("HasIcon");
            }
        }

        public bool HasIcon
        {
            get { return _iconSource != null; }
        }

        public string StatusText
        {
            get { return _statusText; }
            set { Set(ref _statusText, value); }
        }

        public string StatusShort
        {
            get { return _statusShort; }
            set { Set(ref _statusShort, value); }
        }

        public string Glyph { get; set; }

        public bool Enabled
        {
            get { return _enabled; }
            set { Set(ref _enabled, value); }
        }

        public bool Paused
        {
            get { return _paused; }
            set
            {
                if (Set(ref _paused, value))
                    OnPropertyChanged("PauseMenuText");
            }
        }

        public string PauseMenuText
        {
            get { return Paused ? "恢复保护" : "暂停 1 小时"; }
        }

        public string AppPath { get; set; }

        public Guid PrimaryId { get; set; }

        public RuleModule Module { get; set; }

        public List<RuleBase> Rules { get; } = new List<RuleBase>();

        public string EditLabel => Rules.Count > 1 ? "选择规则" : "编辑";
        public string DeleteLabel => Rules.Count > 1 ? "删除全部 " + Rules.Count + " 条规则" : "删除保护";
        public string ToggleHint => Rules.Count > 1 ? "启用或停用这组的全部 " + Rules.Count + " 条规则" : "启用或停用这项保护";

        internal RuleBase DirectEditTarget => Rules.Count == 1 ? Rules[0] : null;
        internal List<RuleRow> EditChoices() => Rules.ConvertAll(rule => new RuleRow(rule));

        internal string DeletePrompt()
        {
            var prompt = Rules.Count > 1
                ? "删除「" + Title + "」下的全部 " + Rules.Count + " 条规则？"
                : "删除保护「" + Title + "」？";
            if (!string.IsNullOrWhiteSpace(AppPath)) prompt += "\n" + AppPath;
            if (Module == RuleModule.DefaultApp) prompt += "\n" + Subtitle;
            return prompt + "\n删除后将停止对这些目标的保护。";
        }

        public List<Guid> RuleIds
        {
            get { return Rules.Select(r => r.Id).ToList(); }
        }
    }

    /// <summary>Builds friendly protection items and creates rules from current associations.</summary>
    public static class ProtectionBuilder
    {
        public static List<ProtectionItem> BuildItems(IEnumerable<RuleBase> rules)
        {
            var list = GroupItems(rules);
            foreach (var item in list)
                if (!string.IsNullOrWhiteSpace(item.AppPath))
                    item.IconSource = AppIcons.Load(item.AppPath);
            return list;
        }

        internal static List<ProtectionItem> GroupItems(IEnumerable<RuleBase> rules)
        {
            var list = new List<ProtectionItem>();
            var all = (rules ?? Enumerable.Empty<RuleBase>())
                .Where(r => r != null)
                .ToList();

            var appGroups = new Dictionary<string, ProtectionItem>(StringComparer.OrdinalIgnoreCase);

            foreach (var rule in all.OfType<DefaultAppRule>())
            {
                var key = AppKey(rule);
                ProtectionItem item;
                if (!appGroups.TryGetValue(key, out item))
                {
                    item = new ProtectionItem
                    {
                        Title = FriendlyTitle(Blank(rule.AppName) ?? Blank(rule.ProgId) ??
                            Blank(rule.ProtocolProgId) ?? Blank(rule.Name)),
                        ModuleText = "默认应用",
                        Glyph = "\uE8B7",
                        Module = RuleModule.DefaultApp,
                        PrimaryId = rule.Id,
                        AppPath = Blank(rule.AppPath)
                    };
                    appGroups[key] = item;
                    list.Add(item);
                }

                item.Rules.Add(rule);
            }

            foreach (var item in appGroups.Values)
            {
                ApplyDefaultAppDetails(item);
                if (item.Rules.Count > 1) item.ModuleText += " · " + item.Rules.Count + " 条规则";
            }

            foreach (var rule in all.Where(r => r.Module == RuleModule.NameSpace))
            {
                list.Add(new ProtectionItem
                {
                    Title = string.IsNullOrWhiteSpace(rule.Name) ? "此电脑图标清理" : rule.Name,
                    Subtitle = DescribeNameSpace(rule as NameSpaceRule),
                    ModuleText = "此电脑",
                    Glyph = "\uE8B7",
                    Module = RuleModule.NameSpace,
                    PrimaryId = rule.Id,
                    Rules = { rule }
                });
            }

            foreach (var rule in all.Where(r => r.Module == RuleModule.CustomRegistry))
            {
                list.Add(new ProtectionItem
                {
                    Title = string.IsNullOrWhiteSpace(rule.Name) ? "自定义注册表保护" : rule.Name,
                    Subtitle = DescribeCustom(rule as CustomRegistryRule),
                    ModuleText = "自定义注册表",
                    Glyph = "\uE713",
                    Module = RuleModule.CustomRegistry,
                    PrimaryId = rule.Id,
                    Rules = { rule }
                });
            }

            foreach (var item in list)
                ApplyStatus(item);

            return list
                .OrderBy(i => i.Module)
                .ThenBy(i => i.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToList();
        }

        /// <summary>Creates one grouped rule per application from the given associations.</summary>
        public static List<DefaultAppRule> BuildRulesFromAssociations(IEnumerable<AssociationAppGroup> groups)
        {
            var rules = new List<DefaultAppRule>();

            foreach (var group in groups ?? Enumerable.Empty<AssociationAppGroup>())
            {
                if (group == null || group.Entries.Count == 0)
                    continue;

                var extensions = group.Entries
                    .Where(e => e.Kind == AssociationKind.FileExtension)
                    .GroupBy(e => e.Name, StringComparer.OrdinalIgnoreCase)
                    .Select(g => g.First())
                    .ToList();

                var progIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                foreach (var entry in extensions)
                    progIdMap[entry.Name] = entry.ProgId;

                if (extensions.Count > 0)
                {
                    var extList = extensions.Select(e => e.Name).ToList();
                    rules.Add(new DefaultAppRule
                    {
                        Name = RuleNaming.ForDefaultApp(extList, null, group.AppName),
                        AppName = group.AppName,
                        AppPath = group.AppPath,
                        Extensions = extList,
                        ProgIdMap = progIdMap,
                        ManageOpenWith = true,
                        ManageFileAssociation = true
                    });
                }

                foreach (var protocolGroup in group.Entries
                    .Where(e => e.Kind == AssociationKind.UrlProtocol)
                    .GroupBy(e => e.ProgId, StringComparer.OrdinalIgnoreCase))
                {
                    var names = protocolGroup.Select(e => e.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                    rules.Add(new DefaultAppRule
                    {
                        Name = RuleNaming.ForDefaultApp(null, null, group.AppName, names),
                        AppName = group.AppName,
                        AppPath = group.AppPath,
                        Protocols = names,
                        ProtocolProgId = protocolGroup.Key,
                        ManageOpenWith = true,
                        ManageFileAssociation = true
                    });
                }
            }

            return rules;
        }

        /// <summary>Creates rules that lock the current handler for the given targets.</summary>
        public static List<DefaultAppRule> BuildCurrentRules(
            IEnumerable<string> extensions, IEnumerable<string> protocols)
        {
            return BuildCurrentRules(extensions, protocols, null, AssociationCatalog.Resolve);
        }

        internal static List<DefaultAppRule> BuildCurrentRules(
            IEnumerable<string> extensions, IEnumerable<string> protocols,
            IEnumerable<RuleBase> existing, Func<string, AssociationKind, AssociationEntry> resolve)
        {
            var entries = new List<AssociationEntry>();
            // Resolve only uncovered targets. Filtering whole groups after resolving
            // them can duplicate a covered target in a new rule and its ProgIdMap.
            var files = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var links = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in (existing ?? Enumerable.Empty<RuleBase>()).OfType<DefaultAppRule>())
            {
                if (app.Extensions != null) files.UnionWith(app.Extensions.Select(DefaultAppRule.NormalizeExtension));
                if (app.Protocols != null) links.UnionWith(app.Protocols.Select(DefaultAppRule.NormalizeProtocol));
            }

            foreach (var raw in extensions ?? Enumerable.Empty<string>())
            {
                var extension = DefaultAppRule.NormalizeExtension(raw);
                if (extension == null || !files.Add(extension)) continue;
                var entry = resolve(raw, AssociationKind.FileExtension);
                if (entry != null)
                    entries.Add(entry);
            }

            foreach (var raw in protocols ?? Enumerable.Empty<string>())
            {
                var protocol = DefaultAppRule.NormalizeProtocol(raw);
                if (protocol == null || !links.Add(protocol)) continue;
                var entry = resolve(raw, AssociationKind.UrlProtocol);
                if (entry != null)
                    entries.Add(entry);
            }

            return BuildRulesFromAssociations(AssociationCatalog.GroupByApp(entries));
        }

        public static bool IsCovered(IEnumerable<RuleBase> existing, AssociationEntry entry)
        {
            if (entry == null)
                return false;

            foreach (var app in (existing ?? Enumerable.Empty<RuleBase>()).OfType<DefaultAppRule>())
            {
                if (entry.Kind == AssociationKind.FileExtension
                    && app.Extensions != null
                    && app.Extensions.Any(e => string.Equals(
                        DefaultAppRule.NormalizeExtension(e), entry.Name, StringComparison.OrdinalIgnoreCase)))
                    return true;

                if (entry.Kind == AssociationKind.UrlProtocol
                    && app.Protocols != null
                    && app.Protocols.Any(p => string.Equals(
                        DefaultAppRule.NormalizeProtocol(p), entry.Name, StringComparison.OrdinalIgnoreCase)))
                    return true;
            }

            return false;
        }

        private static void ApplyDefaultAppDetails(ProtectionItem item)
        {
            // Membership is independent of display order. Only the first five
            // distinct extensions are shown, even for a very large application.
            var extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            var preview = new List<string>();
            var protocols = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            foreach (DefaultAppRule rule in item.Rules)
            {
                if (rule.Extensions != null)
                {
                    foreach (var raw in rule.Extensions)
                    {
                        var ext = DefaultAppRule.NormalizeExtension(raw);
                        if (ext != null && extensions.Add(ext) && preview.Count < 5)
                            preview.Add(ext);
                    }
                }

                if (rule.Protocols != null)
                {
                    foreach (var raw in rule.Protocols)
                    {
                        var protocol = DefaultAppRule.NormalizeProtocol(raw);
                        if (protocol != null) protocols.Add(protocol);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(item.Title) || item.Title == "默认应用")
                item.Title = "默认应用";

            var parts = new List<string>();
            if (protocols.Count > 0)
                parts.Add(ProtocolLabel(protocols));
            if (extensions.Count > 0)
                parts.Add(string.Join("、", preview) +
                    (extensions.Count > preview.Count ? " 等 " + extensions.Count + " 项" : string.Empty));

            item.Subtitle = parts.Count == 0 ? "未指定保护范围" : "打开 " + string.Join(" 和 ", parts);
        }

        public static void ApplyStatus(ProtectionItem item)
        {
            ApplyStatus(item, DateTime.UtcNow);
        }

        internal static void ApplyStatus(ProtectionItem item, DateTime now)
        {
            if (item == null)
                return;

            int enabled = 0;
            var latest = DateTime.MinValue;
            foreach (var rule in item.Rules)
            {
                if (!rule.Enabled) continue;
                enabled++;
                if (rule.PausedUntilUtc > latest) latest = rule.PausedUntilUtc.Value;
            }
            item.Enabled = enabled > 0;
            item.Paused = item.Enabled && latest > now;

            if (!item.Enabled)
            {
                item.StatusText = "已停用";
                item.StatusShort = "已停用";
            }
            else if (item.Paused)
            {
                var until = latest.ToLocalTime().ToString("HH:mm");
                item.StatusText = enabled > 1 ? "有规则已暂停，最晚将在 " + until + " 恢复" : "已暂停，将在 " + until + " 恢复";
                item.StatusShort = (enabled > 1 ? "最晚恢复 " : "已暂停至 ") + until;
            }
            else if (enabled < item.Rules.Count)
            {
                item.StatusText = item.StatusShort = "已启用 " + enabled + " / " + item.Rules.Count;
            }
            else
            {
                item.StatusText = "保护中";
                item.StatusShort = "保护中";
            }
        }

        private static string AppKey(DefaultAppRule rule)
        {
            var app = Blank(rule.AppName);
            var path = Blank(rule.AppPath);
            // Group actions affect every member. A display name alone must never
            // join different installations, or collide with a fallback ProgID.
            if (path != null) return "P" + path.Length + ":" + path + app;
            if (app != null) return "N" + app;
            var progId = Blank(rule.ProgId) ?? Blank(rule.ProtocolProgId);
            // Rules with only a per-extension map have no shared app identity.
            return progId != null ? "H" + progId : "R" + rule.Id.ToString("N");
        }

        private static string DescribeNameSpace(NameSpaceRule rule)
        {
            if (rule == null)
                return string.Empty;

            if (rule.MatchType == NameSpaceMatchType.Guid)
                return "按 GUID 清理 " + (rule.MatchPattern ?? string.Empty);
            return "清理匹配「" + (rule.MatchPattern ?? string.Empty) + "」的项目";
        }

        private static string DescribeCustom(CustomRegistryRule rule)
        {
            if (rule == null)
                return string.Empty;

            var value = string.IsNullOrEmpty(rule.ValueName) ? "(默认值)" : rule.ValueName;
            var mode = rule.OnMismatch == RuleAction.WritePolicy ? "用系统策略强制"
                : rule.OnMismatch == RuleAction.Delete ? "被修改时删除"
                : "被修改时还原";
            return value + " · " + mode;
        }

        private static string ProtocolLabel(HashSet<string> protocols)
        {
            if (protocols.Count == 0)
                return string.Empty;

            if (protocols.Contains("http") && protocols.Contains("https"))
                return "网页链接";
            if (protocols.Contains("mailto"))
                return "邮件链接";

            return protocols.Count == 1 ? protocols.First() + " 链接" : protocols.Count + " 个链接类型";
        }

        private static string FriendlyTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title))
                return "默认应用";

            var text = title.Trim();
            if (text.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && text.Length > 4)
                return text.Substring(0, text.Length - 4);
            return text;
        }

        private static string Blank(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }
    }
}
