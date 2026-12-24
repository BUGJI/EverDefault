using System;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;

namespace EverDefault.Ipc
{
    internal static class PipeSecurityFactory
    {
        public static PipeSecurity Create()
        {
            return Create(ServiceHostMode.Service);
        }

        public static PipeSecurity Create(ServiceHostMode mode)
        {
            var security = new PipeSecurity();

            var administrators = new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null);
            security.AddAccessRule(new PipeAccessRule(
                administrators, PipeAccessRights.FullControl, AccessControlType.Allow));

            var localSystem = new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null);
            security.AddAccessRule(new PipeAccessRule(
                localSystem, PipeAccessRights.FullControl, AccessControlType.Allow));

            if (mode == ServiceHostMode.Service)
            {
                // Ordinary authenticated users may connect only to issue read-only requests;
                // IpcAuthorizationPolicy rejects state-changing commands in the dispatcher.
                // CreateNewInstance is deliberately not granted to this group.
                var authenticatedUsers = new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null);
                security.AddAccessRule(new PipeAccessRule(
                    authenticatedUsers, PipeAccessRights.ReadWrite, AccessControlType.Allow));
            }
            else
            {
                // Per-user engine: only the owning interactive user (and SYSTEM for
                // maintenance/cleanup) can connect to this pipe instance.
                var owner = WindowsIdentity.GetCurrent().User;
                if (owner == null)
                    throw new InvalidOperationException("Cannot resolve current user SID for user-mode pipe.");

                security.AddAccessRule(new PipeAccessRule(
                    owner, PipeAccessRights.FullControl, AccessControlType.Allow));
            }

            return security;
        }

        public static NamedPipeServerStream CreateServer(string pipeName)
        {
            return CreateServer(pipeName, ServiceHostMode.Service);
        }

        public static NamedPipeServerStream CreateServer(string pipeName, ServiceHostMode mode)
        {
            return new NamedPipeServerStream(
                pipeName,
                PipeDirection.InOut,
                NamedPipeServerStream.MaxAllowedServerInstances,
                PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous,
                0,
                0,
                Create(mode));
        }
    }
}
