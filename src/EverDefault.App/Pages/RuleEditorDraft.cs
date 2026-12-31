using System;
using System.Collections.Generic;
using EverDefault.App.Services;
using EverDefault.Core.Model;

namespace EverDefault.App
{
    // One form lifetime. Original is the version the user edited, never a mutable
    // output. Parsing is keyed by the target text, independent of other fields.
    internal sealed class RuleEditorDraft
    {
        private static readonly char[] TargetSeparators = { ',', ';', '\n', '\r' };
        private static readonly char[] PathSeparators = { '\n', '\r' };
        private readonly Dictionary<string, string> _sourceMap;
        private Dictionary<string, string> _selectedMap;
        private string _fileText, _protocolText, _pathText;
        private List<string> _fileLabels, _protocolLabels, _extensions, _protocols, _paths;
        private string _firstMissing;

        internal RuleEditorDraft(RuleBase original = null)
        {
            Original = original;
            if (original is DefaultAppRule app)
                _sourceMap = DefaultAppRuleFactory.NormalizeProgIdMap(app.ProgIdMap);
        }

        internal RuleBase Original { get; }
        internal bool HasMappings => _sourceMap?.Count > 0;
        internal RuleModule Module;
        internal string Name, Interval;
        internal RuleMode Mode;
        internal RuleAction Action;
        internal bool Enabled;
        internal string AppName, ProgId, ProtocolProgId;
        internal bool ManageOpenWith, ManageFileAssociation;
        internal NameSpaceMatchType? NamespaceMatch;
        internal NameSpaceDeleteScope? DeleteScope;
        internal string MatchPattern;
        internal bool RefreshShell;
        internal ValueMatchType? ValueMatch;
        internal string ValueName, ExpectedKind, ExpectedData, PolicyKey;

        internal void SetTargets(string files, string protocols)
        {
            if (_fileLabels == null || files != _fileText)
            {
                _fileText = files;
                _fileLabels = SplitList(files, true);
                _extensions = DefaultAppRuleFactory.NormalizeExtensions(_fileLabels);
                _selectedMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                _firstMissing = null;
                foreach (var ext in _extensions)
                {
                    if (_sourceMap != null && _sourceMap.TryGetValue(ext, out var mapped))
                        _selectedMap.Add(ext, mapped);
                    else if (_firstMissing == null)
                        _firstMissing = ext;
                }
            }
            if (_protocolLabels == null || protocols != _protocolText)
            {
                _protocolText = protocols;
                _protocolLabels = SplitList(protocols, true);
                _protocols = DefaultAppRuleFactory.NormalizeProtocols(_protocolLabels);
            }
        }

        internal void SetPaths(string paths)
        {
            if (_paths != null && paths == _pathText) return;
            _pathText = paths;
            _paths = SplitList(paths, false);
        }

        private bool MissingProtocol => _protocols?.Count > 0 && string.IsNullOrWhiteSpace(ProtocolProgId);
        private bool MissingFile => _firstMissing != null && string.IsNullOrWhiteSpace(ProgId);
        internal bool NeedsHandler => Module == RuleModule.DefaultApp && (MissingProtocol || MissingFile);

        internal string Validate()
        {
            if (Mode == RuleMode.Schedule && (!int.TryParse(Interval, out var seconds) || seconds <= 0))
                return "定时轮询秒数需要大于 0。";

            switch (Module)
            {
                case RuleModule.DefaultApp:
                    if (MissingProtocol)
                        return "已填写 URL 协议，请同时填写“协议 ProgId”。";
                    if (MissingFile)
                        return _selectedMap.Count == 0
                            ? "请填写 ProgId，或使用“更多 → 按分组设置…”自动生成。"
                            : _firstMissing + " 没有对应的 ProgId，请补充统一的 ProgId 或重新按分组设置。";
                    if (!(_extensions?.Count > 0) && !(_protocols?.Count > 0))
                        return "请至少填写一个文件扩展名（例如 .pdf）或一个 URL 协议（例如 http）。";
                    break;
                case RuleModule.NameSpace:
                    if (!NamespaceMatch.HasValue || !DeleteScope.HasValue)
                        return "请选择匹配方式和删除范围。";
                    if (NamespaceMatch != NameSpaceMatchType.Guid && string.IsNullOrWhiteSpace(MatchPattern))
                        return "匹配方式不是 GUID 时，需要填写“匹配内容”。";
                    if (_paths == null || _paths.Count == 0)
                        return "请至少填写一条命名空间路径（可点“选择…”从注册表选择）。";
                    break;
                case RuleModule.CustomRegistry:
                    if (Action == RuleAction.WritePolicy && string.IsNullOrWhiteSpace(PolicyKey))
                        return "选择“写策略”时需要填写“策略键”。";
                    if (!ValueMatch.HasValue) return "请选择匹配方式。";
                    if (_paths == null || _paths.Count == 0)
                        return "请至少填写一个注册表键（可点“从注册表选择…”）。";
                    break;
                default:
                    return "请选择规则类型。";
            }
            return null;
        }

        internal string Suggest()
        {
            switch (Module)
            {
                case RuleModule.DefaultApp:
                    return RuleNaming.ForDefaultApp(_fileLabels, Blank(ProgId) ?? Blank(ProtocolProgId),
                        Blank(AppName), _protocolLabels);
                case RuleModule.NameSpace:
                    return RuleNaming.ForNameSpace(Blank(MatchPattern));
                default:
                    return RuleNaming.ForCustom(_paths, ValueName);
            }
        }

        internal RuleBase Build(out string error)
        {
            error = Validate();
            if (error != null) return null;

            RuleBase rule;
            switch (Module)
            {
                case RuleModule.DefaultApp:
                    var path = (Original as DefaultAppRule)?.AppPath;
                    rule = new DefaultAppRule
                    {
                        Extensions = new List<string>(_extensions),
                        Protocols = new List<string>(_protocols),
                        ProgIdMap = new Dictionary<string, string>(_selectedMap, StringComparer.OrdinalIgnoreCase),
                        AppName = Blank(AppName), AppPath = string.IsNullOrWhiteSpace(path) ? null : path,
                        ProgId = Blank(ProgId), ProtocolProgId = Blank(ProtocolProgId),
                        ManageOpenWith = ManageOpenWith, ManageFileAssociation = ManageFileAssociation
                    };
                    break;
                case RuleModule.NameSpace:
                    rule = new NameSpaceRule
                    {
                        PathPatterns = new List<string>(_paths),
                        MatchType = NamespaceMatch.Value, MatchPattern = Blank(MatchPattern),
                        DeleteScope = DeleteScope.Value, RefreshShell = RefreshShell
                    };
                    break;
                default:
                    // An explicitly empty imported value is distinct from a missing baseline.
                    var empty = (Original as CustomRegistryRule)?.ExpectedData == "" ? "" : null;
                    rule = new CustomRegistryRule
                    {
                        KeyPatterns = new List<string>(_paths), ValueName = ValueName ?? string.Empty,
                        MatchType = ValueMatch.Value, ExpectedKind = Blank(ExpectedKind),
                        ExpectedData = string.IsNullOrEmpty(ExpectedData) ? empty : ExpectedData,
                        OnMismatch = Action, PolicyKey = Blank(PolicyKey)
                    };
                    break;
            }

            rule.Name = Blank(Name) ?? Suggest();
            rule.Mode = Mode;
            rule.Action = Action;
            rule.Enabled = Enabled;
            rule.IntervalSeconds = int.TryParse(Interval, out var interval) && interval > 0 ? interval : 60;
            if (Original != null)
            {
                rule.Id = Original.Id;
                rule.Priority = Original.Priority;
                rule.MinOs = Original.MinOs;
                rule.MaxOs = Original.MaxOs;
                rule.CreatedUtc = Original.CreatedUtc;
                rule.PausedUntilUtc = Original.PausedUntilUtc;
            }
            return rule;
        }

        internal static List<string> SplitList(string text, bool commaSeparated)
        {
            var values = new List<string>();
            if (string.IsNullOrWhiteSpace(text)) return values;
            var separators = commaSeparated ? TargetSeparators : PathSeparators;
            foreach (var raw in text.Split(separators, StringSplitOptions.RemoveEmptyEntries))
            {
                var value = raw.Trim();
                if (value.Length > 0) values.Add(value);
            }
            return values;
        }

        private static string Blank(string text) => string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
