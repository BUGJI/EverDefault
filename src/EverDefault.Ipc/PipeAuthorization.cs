using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Principal;
using Microsoft.Win32.SafeHandles;

namespace EverDefault.Ipc
{
    /// <summary>The authenticated identity of the process that connected to the pipe.</summary>
    public sealed class ClientIdentity
    {
        public ClientIdentity(
            string userSid,
            string userName,
            bool isAuthenticated,
            IEnumerable<string> groupSids,
            bool isAdministrator,
            bool isSystem)
        {
            UserSid = userSid ?? string.Empty;
            UserName = userName ?? string.Empty;
            IsAuthenticated = isAuthenticated;
            GroupSids = (groupSids ?? Enumerable.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList()
                .AsReadOnly();
            IsAdministrator = isAdministrator;
            IsSystem = isSystem;
        }

        public string UserSid { get; private set; }

        public string UserName { get; private set; }

        public bool IsAuthenticated { get; private set; }

        public IReadOnlyCollection<string> GroupSids { get; private set; }

        public bool IsAdministrator { get; private set; }

        public bool IsSystem { get; private set; }

        public bool IsInSidList(IEnumerable<string> sids)
        {
            if (sids == null)
                return false;

            foreach (var raw in sids)
            {
                if (string.IsNullOrWhiteSpace(raw))
                    continue;

                var sid = raw.Trim();
                if (string.Equals(sid, UserSid, StringComparison.OrdinalIgnoreCase))
                    return true;

                if (string.Equals(sid, WellKnownSidStrings.BuiltinAdministrators, StringComparison.OrdinalIgnoreCase))
                {
                    if (IsAdministrator)
                        return true;
                    continue;
                }

                if (string.Equals(sid, WellKnownSidStrings.LocalSystem, StringComparison.OrdinalIgnoreCase))
                {
                    if (IsSystem)
                        return true;
                    continue;
                }

                if (GroupSids.Contains(sid, StringComparer.OrdinalIgnoreCase))
                    return true;
            }

            return false;
        }

        public string SafeDescription
        {
            get
            {
                return string.IsNullOrEmpty(UserSid) ? "unauthenticated" : UserSid;
            }
        }
    }

    internal static class WellKnownSidStrings
    {
        public const string LocalSystem = "S-1-5-18";
        public const string BuiltinAdministrators = "S-1-5-32-544";
        public const string AuthenticatedUsers = "S-1-5-11";
    }

    public enum IpcCommandAccess
    {
        ReadOnly = 0,
        UserScoped = 1,
        Privileged = 2
    }

    public enum IpcAccessDecision
    {
        Allow = 0,
        DenyUnauthenticated = 1,
        DenyForbidden = 2
    }

    /// <summary>
    /// Server-side command authorization. This is intentionally independent of the pipe ACL:
    /// the ACL limits who can connect, this policy limits what an authenticated client may do.
    /// </summary>
    public sealed class IpcAuthorizationPolicy
    {
        private static readonly IReadOnlyDictionary<string, IpcCommandAccess> CommandClasses =
            new Dictionary<string, IpcCommandAccess>(StringComparer.OrdinalIgnoreCase)
            {
                { IpcProtocol.CommandPing, IpcCommandAccess.ReadOnly },
                { IpcProtocol.CommandGetStatus, IpcCommandAccess.ReadOnly },
                { IpcProtocol.CommandGetRules, IpcCommandAccess.ReadOnly },
                { IpcProtocol.CommandGetLog, IpcCommandAccess.ReadOnly },
                { IpcProtocol.CommandGetConflicts, IpcCommandAccess.ReadOnly },
                { IpcProtocol.CommandGetSettings, IpcCommandAccess.ReadOnly },
                { IpcProtocol.CommandScanNamespaces, IpcCommandAccess.ReadOnly },
                { IpcProtocol.CommandListNameSpaceBackups, IpcCommandAccess.ReadOnly },

                { IpcProtocol.CommandSaveRule, IpcCommandAccess.UserScoped },
                { IpcProtocol.CommandSaveRules, IpcCommandAccess.UserScoped },
                { IpcProtocol.CommandDeleteRule, IpcCommandAccess.UserScoped },
                { IpcProtocol.CommandDeleteRules, IpcCommandAccess.UserScoped },
                { IpcProtocol.CommandReloadRules, IpcCommandAccess.UserScoped },

                { IpcProtocol.CommandClearLog, IpcCommandAccess.Privileged },
                { IpcProtocol.CommandSaveSettings, IpcCommandAccess.Privileged },
                { IpcProtocol.CommandSetMonitoring, IpcCommandAccess.Privileged },
                { IpcProtocol.CommandPauseAll, IpcCommandAccess.Privileged },
                { IpcProtocol.CommandResumeAll, IpcCommandAccess.Privileged },
                { IpcProtocol.CommandRestoreLatestNameSpaceBackup, IpcCommandAccess.Privileged },
                { IpcProtocol.CommandRestoreNameSpaceBackup, IpcCommandAccess.Privileged },
                { IpcProtocol.CommandRunAll, IpcCommandAccess.Privileged },
                { IpcProtocol.CommandRunRule, IpcCommandAccess.Privileged },
                { IpcProtocol.CommandRunRules, IpcCommandAccess.Privileged },
                { IpcProtocol.CommandChangeRules, IpcCommandAccess.Privileged },
                { IpcProtocol.CommandSaveRuleAndRun, IpcCommandAccess.Privileged },
                { IpcProtocol.CommandSaveRulesAndRun, IpcCommandAccess.Privileged }
            };

        private readonly ServiceHostMode _mode;
        private readonly List<string> _authorizedSids;
        private readonly string _engineUserSid;

        public IpcAuthorizationPolicy(
            ServiceHostMode mode,
            IEnumerable<string> authorizedServiceSids,
            string engineUserSid = null)
        {
            _mode = mode;
            _authorizedSids = (authorizedServiceSids ?? Enumerable.Empty<string>())
                .Where(s => !string.IsNullOrWhiteSpace(s))
                .Select(s => s.Trim())
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
            _engineUserSid = engineUserSid ?? TryGetCurrentUserSid();
        }

        public ServiceHostMode Mode
        {
            get { return _mode; }
        }

        public IReadOnlyCollection<string> AuthorizedServiceSids
        {
            get { return _authorizedSids.AsReadOnly(); }
        }

        public static IpcCommandAccess Classify(string command)
        {
            IpcCommandAccess access;
            if (!string.IsNullOrWhiteSpace(command)
                && CommandClasses.TryGetValue(command, out access))
                return access;

            // Fail closed: unknown commands are treated as privileged.
            return IpcCommandAccess.Privileged;
        }

        public static bool IsKnownCommand(string command)
        {
            return !string.IsNullOrWhiteSpace(command) && CommandClasses.ContainsKey(command);
        }

        public IpcAccessDecision Authorize(string command, ClientIdentity client)
        {
            if (client == null || !client.IsAuthenticated || string.IsNullOrEmpty(client.UserSid))
                return IpcAccessDecision.DenyUnauthenticated;

            if (!IsKnownCommand(command))
                return IpcAccessDecision.DenyForbidden;

            if (_mode == ServiceHostMode.User)
            {
                // The per-user console engine belongs to the interactive user who launched it.
                if (string.IsNullOrEmpty(_engineUserSid)
                    || !string.Equals(client.UserSid, _engineUserSid, StringComparison.OrdinalIgnoreCase))
                    return IpcAccessDecision.DenyForbidden;

                return IpcAccessDecision.Allow;
            }

            var access = Classify(command);
            if (access == IpcCommandAccess.ReadOnly)
                return IpcAccessDecision.Allow;

            // Service mode: writes, execution and service-wide configuration require an
            // explicitly privileged identity. Both UserScoped and Privileged commands are
            // elevated in this mode because they can affect the SYSTEM-hosted engine.
            if (client.IsSystem || client.IsAdministrator || client.IsInSidList(_authorizedSids))
                return IpcAccessDecision.Allow;

            return IpcAccessDecision.DenyForbidden;
        }

        private static string TryGetCurrentUserSid()
        {
            try
            {
                var identity = WindowsIdentity.GetCurrent();
                return identity.User != null ? identity.User.Value : null;
            }
            catch (Exception)
            {
                return null;
            }
        }
    }

    /// <summary>Obtains the real client identity of a connected named pipe via SCM impersonation.</summary>
    public static class PipeClientAuthenticator
    {
        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool ImpersonateNamedPipeClient(SafePipeHandle hNamedPipe);

        [DllImport("advapi32.dll", SetLastError = true)]
        [return: MarshalAs(UnmanagedType.Bool)]
        private static extern bool RevertToSelf();

        public static ClientIdentity Authenticate(NamedPipeServerStream server)
        {
            if (server == null)
                throw new ArgumentNullException(nameof(server));

            if (!ImpersonateNamedPipeClient(server.SafePipeHandle))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "ImpersonateNamedPipeClient failed");

            try
            {
                using (var identity = WindowsIdentity.GetCurrent(true))
                {
                    if (identity == null || identity.User == null)
                        return new ClientIdentity(null, null, false, null, false, false);

                    var sid = identity.User.Value;
                    var groupSids = new List<string>();
                    if (identity.Groups != null)
                    {
                        foreach (var group in identity.Groups)
                        {
                            try
                            {
                                groupSids.Add(group.Value);
                            }
                            catch (Exception)
                            {
                            }
                        }
                    }

                    var principal = new WindowsPrincipal(identity);
                    bool isAdmin = false;
                    try
                    {
                        isAdmin = principal.IsInRole(new SecurityIdentifier(
                            WellKnownSidType.BuiltinAdministratorsSid, null));
                    }
                    catch (Exception)
                    {
                        isAdmin = false;
                    }

                    bool isSystem = identity.User.IsWellKnown(WellKnownSidType.LocalSystemSid);
                    return new ClientIdentity(sid, identity.Name, true, groupSids, isAdmin, isSystem);
                }
            }
            finally
            {
                RevertToSelf();
            }
        }
    }
}
