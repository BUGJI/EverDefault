using System;
using System.Collections.Generic;
using EverDefault.Core.Model;
using EverDefault.Registry;
using EverDefault.Registry.Users;

namespace EverDefault.Service.Modules
{
    /// <summary>Read declared handler names without changing any association or requesting write access.</summary>
    internal static class DefaultAppObservation
    {
        internal static RuleRunOutcome Check(ModuleContext context, UserScope scope, DefaultAppRule rule,
            ChangeOrigin origin, HashSet<string> targets)
        {
            var coverage = new RuleRunCoverage();
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var sid in scope.Sids ?? Array.Empty<string>())
            {
                if (string.IsNullOrWhiteSpace(sid) || !seen.Add(sid)) continue;
                var root = @"HKEY_USERS\" + sid;
                if (targets != null && !targets.AnyUnder(root)) continue;
                coverage.Targeted++;
                try
                {
                    if (!context.Registry.KeyExists(root))
                    {
                        coverage.Skipped++;
                        coverage.Issues.Add(new RuleRunIssue { Sid = sid, Reason = "hive-not-loaded" });
                        continue;
                    }

                    var checkedPaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                    foreach (var raw in rule.Extensions ?? new List<string>())
                    {
                        var extension = DefaultAppRule.NormalizeExtension(raw);
                        if (extension == null) continue;
                        var desired = rule.ResolveProgId(extension);
                        if (string.IsNullOrWhiteSpace(desired)) continue;
                        var path = root + "\\" + RegistryPaths.FileExts + "\\" + extension;
                        var fallback = rule.ManageFileAssociation
                            ? root + "\\" + RegistryPaths.Classes + "\\" + extension : null;
                        if (targets != null && !targets.Contains(path) &&
                            (fallback == null || !targets.Contains(fallback))) continue;
                        if (checkedPaths.Add(path)) Inspect(context, rule, origin, path, desired, fallback);
                    }
                    var protocolId = rule.ResolveProtocolProgId();
                    if (protocolId != null)
                    {
                        foreach (var raw in rule.Protocols ?? new List<string>())
                        {
                            var protocol = DefaultAppRule.NormalizeProtocol(raw);
                            if (protocol == null) continue;
                            var path = root + "\\" + RegistryPaths.UrlAssociations + "\\" + protocol;
                            if (targets != null && !targets.Contains(path)) continue;
                            if (checkedPaths.Add(path)) Inspect(context, rule, origin, path, protocolId, null);
                        }
                    }
                    coverage.Processed++;
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    coverage.Failed++;
                    coverage.Issues.Add(new RuleRunIssue { Sid = sid, Reason = "read-failed" });
                    context.WriteLog(rule, root, null, null, null, nameof(RuleAction.LogOnly),
                        "failed", origin, "只读检查未完成（" + ex.GetType().Name + "），未修改默认应用。");
                }
            }
            if (coverage.Failed + coverage.Skipped == 0) return RuleRunOutcome.Ok(coverage);
            const string reason = "部分用户的默认应用声明无法读取。";
            return coverage.Processed == 0 ? RuleRunOutcome.Failed(reason, coverage)
                : RuleRunOutcome.Partial(reason, coverage);
        }

        private static bool AnyUnder(this HashSet<string> targets, string root)
        {
            var prefix = root + "\\";
            foreach (var target in targets)
                if (target.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return true;
            return false;
        }

        private static void Inspect(ModuleContext context, DefaultAppRule rule, ChangeOrigin origin,
            string target, string desired, string fallback)
        {
            var path = target + @"\UserChoice";
            var name = "ProgId";
            var value = context.Registry.ReadValue(path, name);
            if (!value.Exists && fallback != null)
            {
                path = fallback;
                name = string.Empty;
                value = context.Registry.ReadValue(path, name);
            }
            if (value.Exists && string.Equals(value.Data, desired, StringComparison.OrdinalIgnoreCase)) return;

            // Absence of a per-user declaration does not establish the effective shell default.
            context.WriteLog(rule, path, name, value.Exists ? value.Data : null, null,
                nameof(RuleAction.LogOnly), "logged", origin,
                value.Exists ? "当前用户的关联声明与规则不符，仅记录。"
                    : "未找到当前用户的关联声明，仅记录。");
        }
    }
}
