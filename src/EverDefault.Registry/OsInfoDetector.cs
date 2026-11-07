using System;
using System.Runtime.InteropServices;
using EverDefault.Core.Os;
using Win32Registry = Microsoft.Win32.Registry;

namespace EverDefault.Registry
{
    /// <summary>Platform probe for the current Windows version (ntdll + registry).</summary>
    public static class OsInfoDetector
    {
        public static OsInfo Detect()
        {
            var info = new RtlOsVersionInfo();
            info.Size = (uint)Marshal.SizeOf(typeof(RtlOsVersionInfo));

            try
            {
                RtlGetVersion(ref info);
            }
            catch (DllNotFoundException)
            {
            }

            return new OsInfo(
                (int)info.MajorVersion,
                (int)info.MinorVersion,
                (int)info.BuildNumber,
                ReadProductName());
        }

        private static string ReadProductName()
        {
            try
            {
                using (var key = Win32Registry.LocalMachine.OpenSubKey(
                    @"SOFTWARE\Microsoft\Windows NT\CurrentVersion", false))
                {
                    if (key != null)
                        return key.GetValue("ProductName") as string;
                }
            }
            catch
            {
                // Product name is informational only.
            }

            return null;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RtlOsVersionInfo
        {
            public uint Size;
            public uint MajorVersion;
            public uint MinorVersion;
            public uint BuildNumber;
            public uint PlatformId;

            [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
            public string CsdVersion;
        }

        [DllImport("ntdll.dll", CharSet = CharSet.Unicode)]
        private static extern int RtlGetVersion(ref RtlOsVersionInfo versionInformation);
    }
}
