using System;
using System.Diagnostics;
using System.IO;

namespace EverDefault.Registry.NameSpace
{
    /// <summary>Module path normalization, version info, and system-path checks.</summary>
    internal static class NameSpaceModuleInfo
    {
        /// <summary>
        /// InprocServer32 is often a bare file name such as "shell32.dll". Resolve it against
        /// the Windows directories so a system component is never mistaken for a leftover.
        /// </summary>
        public static string ResolveModulePath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return path;

            if (Path.IsPathRooted(path) || path.IndexOf('\\') >= 0 || path.IndexOf('/') >= 0)
                return path;

            var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
            if (string.IsNullOrWhiteSpace(windows))
                return path;

            foreach (var directory in new[]
            {
                Path.Combine(windows, "System32"),
                Path.Combine(windows, "SysWOW64"),
                windows
            })
            {
                var candidate = Path.Combine(directory, path);
                if (File.Exists(candidate))
                    return candidate;
            }

            return path;
        }

        public static string NormalizeModulePath(string raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
                return null;

            var text = Environment.ExpandEnvironmentVariables(raw.Trim());

            if (text.StartsWith("\"", StringComparison.Ordinal))
            {
                var close = text.IndexOf('"', 1);
                return close > 1 ? text.Substring(1, close - 1) : text.Trim('"');
            }

            var exe = text.IndexOf(".exe", StringComparison.OrdinalIgnoreCase);
            var dll = text.IndexOf(".dll", StringComparison.OrdinalIgnoreCase);
            var cut = -1;
            if (exe >= 0 && dll >= 0)
                cut = Math.Min(exe, dll);
            else if (exe >= 0)
                cut = exe;
            else if (dll >= 0)
                cut = dll;

            if (cut >= 0)
                text = text.Substring(0, cut + 4);

            return text.Trim().Trim('"');
        }

        public static string ReadOwnerApp(string serverPath)
        {
            if (string.IsNullOrWhiteSpace(serverPath) || !File.Exists(serverPath))
                return null;

            try
            {
                var info = FileVersionInfo.GetVersionInfo(serverPath);
                return FirstNonEmpty(info.ProductName, info.FileDescription, info.CompanyName);
            }
            catch
            {
                return null;
            }
        }

        public static bool IsSystemPath(string path)
        {
            if (string.IsNullOrWhiteSpace(path))
                return false;

            try
            {
                var windows = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                if (string.IsNullOrWhiteSpace(windows))
                    return false;

                var full = Path.GetFullPath(path);
                var root = Path.GetFullPath(windows).TrimEnd('\\') + "\\";
                return full.StartsWith(root, StringComparison.OrdinalIgnoreCase);
            }
            catch
            {
                return false;
            }
        }

        public static string FirstNonEmpty(params string[] values)
        {
            foreach (var value in values ?? new string[0])
            {
                if (!string.IsNullOrWhiteSpace(value))
                    return value.Trim();
            }

            return null;
        }
    }
}
