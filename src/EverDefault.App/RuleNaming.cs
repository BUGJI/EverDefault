using System.Collections.Generic;
using EverDefault.Core.Model;

namespace EverDefault.App
{
    /// <summary>Builds short, readable rule names from the configured fields.</summary>
    public static class RuleNaming
    {
        public static string Suggest(RuleBase rule)
        {
            var app = rule as DefaultAppRule;
            if (app != null)
                return ForDefaultApp(app.Extensions, app.ProgId, app.AppName, app.Protocols);

            var nameSpace = rule as NameSpaceRule;
            if (nameSpace != null)
                return ForNameSpace(nameSpace.MatchPattern);

            var custom = rule as CustomRegistryRule;
            if (custom != null)
                return ForCustom(custom.KeyPatterns, custom.ValueName);

            return "规则";
        }

        public static string ForDefaultApp(IList<string> extensions, string progId)
        {
            return ForDefaultApp(extensions, progId, null, null);
        }

        public static string ForDefaultApp(IList<string> extensions, string progId, string appName)
        {
            return ForDefaultApp(extensions, progId, appName, null);
        }

        public static string ForDefaultApp(
            IList<string> extensions, string progId, string appName, IList<string> protocols)
        {
            var count = CountDistinct(extensions, true, out var firstExt)
                        + CountDistinct(protocols, true, out var firstProtocol);
            var prog = Trim(progId);
            var app = Trim(appName);

            var label = firstExt ?? firstProtocol;
            if (label == null)
                return prog == null ? "默认应用规则" : "锁定默认程序 " + prog;
            if (count > 1)
                label += " 等 " + count + " 项";

            if (app != null)
                return label + " → " + app;

            return prog == null ? label + " 默认程序" : label + " → " + prog;
        }

        public static string ForNameSpace(string matchPattern)
        {
            var pattern = Trim(matchPattern);
            return pattern == null ? "命名空间清理" : "命名空间 " + Clip(pattern, 30);
        }

        public static string ForCustom(IList<string> keyPatterns, string valueName)
        {
            var count = CountDistinct(keyPatterns, false, out var first);
            if (count == 0)
                return "自定义注册表规则";

            var value = string.IsNullOrEmpty(valueName) ? "(默认)" : valueName.Trim();
            var name = Leaf(first) + "\\" + value;
            if (count > 1)
                name += " 等 " + count + " 项";

            return Clip(name, 48);
        }

        private static string Leaf(string key)
        {
            if (string.IsNullOrEmpty(key))
                return key;

            var text = key.Trim().TrimEnd('\\');
            if (text.EndsWith("*"))
            {
                text = text.Substring(0, text.Length - 1).TrimEnd('\\');
            }

            var slash = text.LastIndexOf('\\');
            return slash < 0 ? text : text.Substring(slash + 1);
        }

        // Names only use the first target and a count. Keep extension and protocol
        // namespaces separate, and retain ordinal case sensitivity for custom keys.
        private static int CountDistinct(IList<string> values, bool lowerCase, out string first)
        {
            first = null;
            if (values == null)
                return 0;

            HashSet<string> others = null;
            foreach (var value in values)
            {
                if (string.IsNullOrWhiteSpace(value))
                    continue;

                var text = value.Trim();
                if (lowerCase)
                    text = text.ToLowerInvariant();

                if (first == null)
                    first = text;
                else if (text != first)
                {
                    if (others == null) others = new HashSet<string>();
                    others.Add(text);
                }
            }

            return first == null ? 0 : 1 + (others?.Count ?? 0);
        }

        private static string Trim(string value)
        {
            return string.IsNullOrWhiteSpace(value) ? null : value.Trim();
        }

        private static string Clip(string value, int max)
        {
            if (string.IsNullOrEmpty(value) || value.Length <= max)
                return value;

            return value.Substring(0, max - 1) + "…";
        }
    }
}
