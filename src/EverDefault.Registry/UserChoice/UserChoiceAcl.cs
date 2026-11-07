using System;
using System.Collections.Generic;
using System.Security.AccessControl;
using System.Security.Principal;
using Microsoft.Win32;

namespace EverDefault.Registry.UserChoice
{
    /// <summary>
    /// Repairs the Windows-imposed DENY ace on a protected UserChoice key so the manager
    /// can delete or rewrite it. Taking ownership is required when the service (SYSTEM)
    /// operates on a user's key.
    /// </summary>
    public static class UserChoiceAcl
    {
        public static void EnsureWritable(RegistryKey extensionKey, string userSid)
        {
            if (extensionKey == null)
                throw new ArgumentNullException(nameof(extensionKey));

            using (var probe = extensionKey.OpenSubKey("UserChoice", false))
            {
                if (probe == null)
                    return; // nothing exists yet; a new key inherits normal rights
            }

            var user = WindowsIdentity.GetCurrent().User;

            using (var userChoice = extensionKey.OpenSubKey(
                "UserChoice",
                RegistryKeyPermissionCheck.ReadWriteSubTree,
                RegistryRights.TakeOwnership | RegistryRights.ChangePermissions | RegistryRights.ReadPermissions))
            {
                if (userChoice == null)
                    throw new UnauthorizedAccessException("Cannot open UserChoice to repair its ACL.");

                var security = userChoice.GetAccessControl(
                    AccessControlSections.Owner | AccessControlSections.Access);
                security.SetOwner(user);

                var denyRules = new List<RegistryAccessRule>();
                foreach (RegistryAccessRule rule in security.GetAccessRules(
                    true, true, typeof(SecurityIdentifier)))
                {
                    if (rule.AccessControlType == AccessControlType.Deny)
                        denyRules.Add(rule);
                }

                foreach (var rule in denyRules)
                    security.RemoveAccessRule(rule);

                security.AddAccessRule(
                    new RegistryAccessRule(user, RegistryRights.FullControl, AccessControlType.Allow));

                if (!string.IsNullOrEmpty(userSid))
                {
                    try
                    {
                        var actualUser = new SecurityIdentifier(userSid);
                        security.AddAccessRule(new RegistryAccessRule(
                            actualUser, RegistryRights.FullControl, AccessControlType.Allow));
                    }
                    catch (Exception)
                    {
                        // Non-fatal: the caller still has access, the user may not.
                    }
                }

                userChoice.SetAccessControl(security);
            }
        }
    }
}
