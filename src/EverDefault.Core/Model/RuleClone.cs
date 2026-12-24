using System;
using System.Collections.Generic;

namespace EverDefault.Core.Model
{
    /// <summary>
    /// Creates deep copies of rules so published snapshots and IPC boundaries never share
    /// mutable rule graphs with callers.
    /// </summary>
    public static class RuleClone
    {
        public static RuleBase Clone(RuleBase rule)
        {
            if (rule == null)
                return null;

            var app = rule as DefaultAppRule;
            if (app != null)
            {
                var copy = new DefaultAppRule();
                CopyBase(rule, copy);
                copy.Extensions = app.Extensions == null ? null : new List<string>(app.Extensions);
                copy.Protocols = app.Protocols == null ? null : new List<string>(app.Protocols);
                copy.ProtocolProgId = app.ProtocolProgId;
                copy.ProgId = app.ProgId;
                copy.ProgIdMap = app.ProgIdMap == null
                    ? null
                    : new Dictionary<string, string>(app.ProgIdMap, StringComparer.OrdinalIgnoreCase);
                copy.AppName = app.AppName;
                copy.AppPath = app.AppPath;
                copy.ManageOpenWith = app.ManageOpenWith;
                copy.ManageFileAssociation = app.ManageFileAssociation;
                return copy;
            }

            var nameSpace = rule as NameSpaceRule;
            if (nameSpace != null)
            {
                var copy = new NameSpaceRule();
                CopyBase(rule, copy);
                copy.PathPatterns = nameSpace.PathPatterns == null
                    ? null
                    : new List<string>(nameSpace.PathPatterns);
                copy.MatchType = nameSpace.MatchType;
                copy.MatchPattern = nameSpace.MatchPattern;
                copy.DeleteScope = nameSpace.DeleteScope;
                copy.RefreshShell = nameSpace.RefreshShell;
                return copy;
            }

            var custom = rule as CustomRegistryRule;
            if (custom != null)
            {
                var copy = new CustomRegistryRule();
                CopyBase(rule, copy);
                copy.KeyPatterns = custom.KeyPatterns == null
                    ? null
                    : new List<string>(custom.KeyPatterns);
                copy.ValueName = custom.ValueName;
                copy.MatchType = custom.MatchType;
                copy.ExpectedKind = custom.ExpectedKind;
                copy.ExpectedData = custom.ExpectedData;
                copy.OnMismatch = custom.OnMismatch;
                copy.PolicyKey = custom.PolicyKey;
                return copy;
            }

            // Unknown future rule type: fall back to a base copy so callers still cannot
            // mutate the original instance through the snapshot.
            var fallback = new CustomRegistryRule();
            CopyBase(rule, fallback);
            return fallback;
        }

        public static List<RuleBase> CloneAll(IEnumerable<RuleBase> rules)
        {
            var result = new List<RuleBase>();
            if (rules == null)
                return result;

            foreach (var rule in rules)
            {
                if (rule != null)
                    result.Add(Clone(rule));
            }

            return result;
        }

        private static void CopyBase(RuleBase source, RuleBase target)
        {
            target.Id = source.Id;
            target.Name = source.Name;
            target.Enabled = source.Enabled;
            target.Mode = source.Mode;
            target.IntervalSeconds = source.IntervalSeconds;
            target.Action = source.Action;
            target.Priority = source.Priority;
            target.MinOs = source.MinOs;
            target.MaxOs = source.MaxOs;
            target.CreatedUtc = source.CreatedUtc;
            target.UpdatedUtc = source.UpdatedUtc;
            target.PausedUntilUtc = source.PausedUntilUtc;
        }
    }
}
