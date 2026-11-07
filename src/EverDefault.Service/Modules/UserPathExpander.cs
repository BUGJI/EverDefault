using System.Collections.Generic;
using EverDefault.Core.Util;
using EverDefault.Registry.Users;

namespace EverDefault.Service.Modules
{
    /// <summary>
    /// Expands an HKCU path (optionally wildcarded) into one HKEY_USERS\&lt;SID&gt; path per
    /// target user. Non-HKCU paths pass through unchanged.
    /// </summary>
    internal static class UserPathExpander
    {
        public static IEnumerable<string> Expand(UserScope scope, string pattern)
        {
            if (string.IsNullOrWhiteSpace(pattern))
                yield break;

            if (scope == null)
            {
                yield return pattern;
                yield break;
            }

            if (!Wildcard.HasWildcard(pattern))
            {
                foreach (var expanded in scope.ExpandCurrentUser(pattern))
                    yield return expanded;
                yield break;
            }

            var prefix = Wildcard.StaticPrefix(pattern);
            if (prefix.Length == 0)
            {
                // A bare wildcard cannot be scoped to a user hive; return it as-is.
                yield return pattern;
                yield break;
            }

            var suffix = pattern.Substring(prefix.Length);
            foreach (var expanded in scope.ExpandCurrentUser(prefix))
                yield return expanded + suffix;
        }
    }
}
