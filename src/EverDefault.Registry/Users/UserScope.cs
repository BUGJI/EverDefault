using System;
using System.Collections.Generic;
using EverDefault.Core.Model;
using EverDefault.Registry.Access;
using Win32 = Microsoft.Win32;

namespace EverDefault.Registry.Users
{
    /// <summary>
    /// Resolves per-user work when hosted as a service (SYSTEM has no meaningful HKCU).
    /// All operations go through HKEY_USERS\&lt;SID&gt; so the same code path works for an
    /// interactive user and for a service enforcing rules for logged-on users.
    /// </summary>
    public class UserScope
    {
        private readonly List<string> _sids = new List<string>();

        protected UserScope()
        {
        }

        public UserScope(UserScopeMode mode)
            : this(mode, CurrentSid(), () => Win32.Registry.Users.GetSubKeyNames(), HasExplorerProfile)
        {
        }

        internal UserScope(UserScopeMode mode, string processSid, Func<IEnumerable<string>> loadedUsers,
            Func<string, bool> hasProfile)
        {
            IsSystem = processSid == "S-1-5-18";
            // A service account has no interactive HKCU. In particular, CurrentUser
            // must never turn into AllUsers just because nobody has logged on yet.
            var interactive = !IsSystem && processSid != "S-1-5-19" && processSid != "S-1-5-20"
                && !string.IsNullOrWhiteSpace(processSid);

            if (mode == UserScopeMode.CurrentUser)
            {
                if (interactive)
                    _sids.Add(processSid);
                return;
            }

            if (mode != UserScopeMode.AllUsers)
                return;

            foreach (var sid in loadedUsers())
                if (IsProfileSid(sid) && hasProfile(sid))
                    _sids.Add(sid);

            if (_sids.Count == 0 && interactive)
                _sids.Add(processSid);
        }

        public bool IsSystem { get; private set; }

        public virtual IReadOnlyList<string> Sids
        {
            get { return _sids; }
        }

        public virtual Win32.RegistryKey OpenHive(string sid, bool writable = false)
        {
            return Win32.Registry.Users.OpenSubKey(sid, writable);
        }

        /// <summary>Expands an HKCU path into one HKEY_USERS\&lt;SID&gt; path per target user.</summary>
        public IEnumerable<string> ExpandCurrentUser(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                yield break;

            RegPath parsed = null;
            try
            {
                parsed = RegPath.Parse(path);
            }
            catch (ArgumentException)
            {
                parsed = null;
            }

            if (parsed == null)
            {
                yield return path;
                yield break;
            }

            if (parsed.Hive != RegistryHiveRoot.CurrentUser)
            {
                yield return parsed.Canonical;
                yield break;
            }

            var users = RegPath.HiveName(RegistryHiveRoot.Users);
            foreach (var sid in Sids)
            {
                var root = users + "\\" + sid;
                yield return string.IsNullOrEmpty(parsed.SubKey) ? root : root + "\\" + parsed.SubKey;
            }
        }

        public static string CurrentSid()
        {
            try
            {
                using (var identity = System.Security.Principal.WindowsIdentity.GetCurrent())
                    return identity.User?.Value;
            }
            catch (Exception)
            {
                return null;
            }
        }

        private static bool IsProfileSid(string name)
        {
            if (string.IsNullOrEmpty(name) || !name.StartsWith("S-1-5-21-", StringComparison.OrdinalIgnoreCase))
                return false;

            // Only a profile hive, never its sibling <SID>_Classes or a built-in account.
            var parts = name.Split('-');
            if (parts.Length != 8) return false;
            uint rid = 0;
            for (int i = 4; i < parts.Length; i++)
                if (!uint.TryParse(parts[i], System.Globalization.NumberStyles.None,
                    System.Globalization.CultureInfo.InvariantCulture, out rid)) return false;
            return rid != 500 && rid != 501 && rid != 503 && rid != 504;
        }

        private static bool HasExplorerProfile(string name)
        {
            using (var probe = Win32.Registry.Users.OpenSubKey(name + @"\Software\Microsoft\Windows\CurrentVersion\Explorer"))
                return probe != null;
        }
    }
}
