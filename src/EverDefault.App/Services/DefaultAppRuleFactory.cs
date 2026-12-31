using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Model;

namespace EverDefault.App.Services
{
    /// <summary>
    /// Shared normalization and construction for default-app rules, used by both the basic
    /// checklist editor and the advanced rule editor so the two stay in sync.
    /// </summary>
    public static class DefaultAppRuleFactory
    {
        public static List<string> NormalizeExtensions(IEnumerable<string> values)
        {
            return NormalizeTargets(values, false);
        }

        public static List<string> NormalizeProtocols(IEnumerable<string> values)
        {
            return NormalizeTargets(values, true);
        }

        private static List<string> NormalizeTargets(IEnumerable<string> values, bool protocol)
        {
            var result = new List<string>();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var raw in values ?? Enumerable.Empty<string>())
            {
                var target = protocol ? DefaultAppRule.NormalizeProtocol(raw) : DefaultAppRule.NormalizeExtension(raw);
                if (target != null && seen.Add(target))
                    result.Add(target);
            }

            return result;
        }

        public static Dictionary<string, string> NormalizeProgIdMap(IDictionary<string, string> map)
        {
            var result = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            if (map == null)
                return result;

            foreach (var pair in map)
            {
                var ext = DefaultAppRule.NormalizeExtension(pair.Key);
                if (ext == null || string.IsNullOrWhiteSpace(pair.Value))
                    continue;

                result[ext] = pair.Value.Trim();
            }

            return result;
        }

        public static DefaultAppRule Create(
            string name,
            string appName,
            string appPath,
            IEnumerable<string> extensions,
            IEnumerable<string> protocols,
            string progId,
            string protocolProgId,
            IDictionary<string, string> progIdMap,
            bool manageOpenWith,
            bool manageFileAssociation)
        {
            var normalizedExtensions = NormalizeExtensions(extensions);
            var normalizedProtocols = NormalizeProtocols(protocols);

            return new DefaultAppRule
            {
                Name = string.IsNullOrWhiteSpace(name)
                    ? RuleNaming.ForDefaultApp(normalizedExtensions, progId, appName, normalizedProtocols)
                    : name.Trim(),
                AppName = string.IsNullOrWhiteSpace(appName) ? null : appName.Trim(),
                AppPath = string.IsNullOrWhiteSpace(appPath) ? null : appPath,
                Extensions = normalizedExtensions,
                Protocols = normalizedProtocols,
                ProgId = string.IsNullOrWhiteSpace(progId) ? null : progId.Trim(),
                ProtocolProgId = string.IsNullOrWhiteSpace(protocolProgId) ? null : protocolProgId.Trim(),
                ProgIdMap = NormalizeProgIdMap(progIdMap),
                ManageOpenWith = manageOpenWith,
                ManageFileAssociation = manageFileAssociation
            };
        }
    }
}
