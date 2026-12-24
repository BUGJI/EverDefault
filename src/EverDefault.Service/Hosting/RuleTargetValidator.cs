using System;
using System.Collections.Generic;
using EverDefault.Core.Model;
using EverDefault.Registry.Access;

namespace EverDefault.Service.Hosting
{
    /// <summary>
    /// Validates registry targets carried by rules received over IPC before the engine saves
    /// or executes them. In service mode only authorized clients can reach these commands and
    /// the engine targets the registry through well-formed registry paths; malformed or
    /// rootless targets are rejected rather than being interpreted relative to an arbitrary hive.
    /// </summary>
    public static class RuleTargetValidator
    {
        public static string Validate(RuleBase rule)
        {
            if (rule == null)
                return "invalid rule payload";

            var custom = rule as CustomRegistryRule;
            if (custom != null)
            {
                if (custom.KeyPatterns == null || custom.KeyPatterns.Count == 0)
                    return "custom rule has no key target";

                foreach (var pattern in custom.KeyPatterns)
                {
                    var error = ValidateRegistryTarget(pattern);
                    if (error != null)
                        return error;
                }

                if (!string.IsNullOrWhiteSpace(custom.PolicyKey))
                {
                    var error = ValidateRegistryTarget(custom.PolicyKey);
                    if (error != null)
                        return error;
                }

                var action = custom.OnMismatch != RuleAction.Restore ? custom.OnMismatch : custom.Action;
                if (action == RuleAction.WritePolicy && string.IsNullOrWhiteSpace(custom.PolicyKey))
                    return "WritePolicy rule requires PolicyKey";
            }

            var nameSpace = rule as NameSpaceRule;
            if (nameSpace != null && nameSpace.PathPatterns != null)
            {
                foreach (var pattern in nameSpace.PathPatterns)
                {
                    if (string.IsNullOrWhiteSpace(pattern))
                        continue;

                    var error = ValidateRegistryTarget(pattern);
                    if (error != null)
                        return error;
                }
            }

            var app = rule as DefaultAppRule;
            if (app != null)
            {
                foreach (var extension in app.Extensions ?? new List<string>())
                {
                    if (!string.IsNullOrWhiteSpace(extension)
                        && DefaultAppRule.NormalizeExtension(extension) == null)
                        return "invalid extension target";
                }

                foreach (var protocol in app.Protocols ?? new List<string>())
                {
                    if (!string.IsNullOrWhiteSpace(protocol)
                        && DefaultAppRule.NormalizeProtocol(protocol) == null)
                        return "invalid protocol target";
                }
            }

            return null;
        }

        private static string ValidateRegistryTarget(string target)
        {
            if (string.IsNullOrWhiteSpace(target))
                return "registry target is empty";

            try
            {
                var path = RegPath.Parse(target);
                if (string.IsNullOrEmpty(path.SubKey))
                {
                    // A bare hive is syntactically valid but not a meaningful rule target.
                    return "registry target must name a key below a hive: " + target;
                }

                return null;
            }
            catch (Exception ex)
            {
                return "invalid registry target '" + target + "': " + ex.Message;
            }
        }
    }
}
