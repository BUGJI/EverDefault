using System;
using System.ComponentModel;
using EverDefault.Registry.Native;
using Microsoft.Win32;

namespace EverDefault.Registry.UserChoice
{
    /// <summary>Native key metadata (LastWriteTime) used by the UserChoice hash.</summary>
    public static class UserChoiceKeyMetadata
    {
        public static long ReadLastWriteTime(RegistryKey key)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));

            long lastWriteTime;
            int rc = NativeMethods.RegQueryInfoKey(
                key.Handle,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                IntPtr.Zero, IntPtr.Zero, IntPtr.Zero, IntPtr.Zero,
                out lastWriteTime);

            if (rc != NativeMethods.ERROR_SUCCESS)
                throw new Win32Exception(rc, "RegQueryInfoKey failed");

            return lastWriteTime;
        }

        public static bool SetLastWriteTime(RegistryKey key, long fileTime)
        {
            if (key == null)
                throw new ArgumentNullException(nameof(key));

            long ft = fileTime;
            int status = NativeMethods.NtSetInformationKey(
                key.Handle,
                NativeMethods.KEY_WRITE_TIME_INFORMATION,
                ref ft,
                sizeof(long));

            return status == 0;
        }
    }
}
