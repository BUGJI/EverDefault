using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Registry.Access;
using EverDefault.Registry.NameSpace;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class NameSpaceScannerTests
    {
        private const string Root =
            @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\MyComputer\NameSpace";

        [Fact]
        public void ThirdPartyShellDelegateEntry_IsCaution()
        {
            using (var temp = new TempDirectory())
            {
                var exe = temp.File("123pan.exe");
                var icon = temp.File("favicon.ico");
                File.WriteAllBytes(exe, new byte[0]);
                File.WriteAllBytes(icon, new byte[0]);

                const string guid = "{D5BE1ADA-C1D3-4DF9-9317-95D61C28F6FA}";
                var clsid = @"HKEY_CURRENT_USER\Software\Classes\CLSID\" + guid;

                var access = new FakeRegistryAccess();
                access.AddValue(Root + "\\" + guid, string.Empty, "123云盘");
                access.AddValue(clsid + @"\InprocServer32", string.Empty, Shell32Path());
                access.AddValue(clsid + @"\DefaultIcon", string.Empty, icon);
                access.AddValue(clsid + @"\Shell\Open\Command", string.Empty, "\"" + exe + "\" \"%1\"");

                var entries = NameSpaceScanner.Scan(access, new[] { Root });

                Assert.Single(entries);
                var entry = entries[0];
                Assert.Equal(NameSpaceRiskLevel.Caution, entry.Risk);
                Assert.True(entry.HasThirdPartyOwner);
                Assert.Contains("第三方", entry.Evidence);
            }
        }

        [Fact]
        public void BuiltInGuid_RemainsProtected()
        {
            const string guid = "{450D8FBA-AD25-11D0-98A8-0800361B1103}";
            var clsid = @"HKEY_LOCAL_MACHINE\SOFTWARE\Classes\CLSID\" + guid;

            var access = new FakeRegistryAccess();
            access.AddValue(Root + "\\" + guid, string.Empty, "Documents");
            access.AddValue(clsid + @"\InprocServer32", string.Empty, Shell32Path());

            var entries = NameSpaceScanner.Scan(access, new[] { Root });

            Assert.Single(entries);
            Assert.Equal(NameSpaceRiskLevel.Protected, entries[0].Risk);
        }

        [Fact]
        public void SystemCommand_RemainsProtected()
        {
            const string guid = "{11111111-1111-1111-1111-111111111111}";
            var clsid = @"HKEY_CURRENT_USER\Software\Classes\CLSID\" + guid;
            var explorer = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe");

            var access = new FakeRegistryAccess();
            access.AddValue(Root + "\\" + guid, string.Empty, "System Folder");
            access.AddValue(clsid + @"\InprocServer32", string.Empty, Shell32Path());
            access.AddValue(clsid + @"\Shell\Open\Command", string.Empty, explorer);

            var entries = NameSpaceScanner.Scan(access, new[] { Root });

            Assert.Single(entries);
            Assert.False(entries[0].HasThirdPartyOwner);
            Assert.Equal(NameSpaceRiskLevel.Protected, entries[0].Risk);
        }

        [Fact]
        public void MissingThirdPartyCommand_IsSafe()
        {
            const string guid = "{22222222-2222-2222-2222-222222222222}";
            var clsid = @"HKEY_CURRENT_USER\Software\Classes\CLSID\" + guid;
            var missing = Path.Combine(
                Path.GetTempPath(), Guid.NewGuid().ToString("N") + ".exe");

            var access = new FakeRegistryAccess();
            access.AddValue(Root + "\\" + guid, string.Empty, "Uninstalled App");
            access.AddValue(clsid + @"\InprocServer32", string.Empty, Shell32Path());
            access.AddValue(clsid + @"\Shell\Open\Command", string.Empty, missing);

            var entries = NameSpaceScanner.Scan(access, new[] { Root });

            Assert.Single(entries);
            Assert.Equal(NameSpaceRiskLevel.Safe, entries[0].Risk);
        }

        private static string Shell32Path()
        {
            return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "System32",
                "shell32.dll");
        }

        private sealed class FakeRegistryAccess : IRegistryAccess
        {
            private readonly HashSet<string> _keys =
                new HashSet<string>(StringComparer.OrdinalIgnoreCase);

            private readonly Dictionary<string, Dictionary<string, string>> _values =
                new Dictionary<string, Dictionary<string, string>>(StringComparer.OrdinalIgnoreCase);

            public void AddValue(string fullKeyPath, string valueName, string data)
            {
                EnsureKey(fullKeyPath);
                Dictionary<string, string> values;
                if (!_values.TryGetValue(Normalize(fullKeyPath), out values))
                {
                    values = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
                    _values[Normalize(fullKeyPath)] = values;
                }

                values[valueName ?? string.Empty] = data;
            }

            public bool KeyExists(string fullKeyPath)
            {
                return _keys.Contains(Normalize(fullKeyPath));
            }

            public RegistryValueData ReadValue(string fullKeyPath, string valueName)
            {
                Dictionary<string, string> values;
                string data;
                if (_values.TryGetValue(Normalize(fullKeyPath), out values)
                    && values.TryGetValue(valueName ?? string.Empty, out data))
                {
                    return new RegistryValueData
                    {
                        KeyPath = fullKeyPath,
                        Name = valueName,
                        Exists = true,
                        Kind = "String",
                        Data = data
                    };
                }

                return RegistryValueData.Missing(fullKeyPath, valueName);
            }

            public void EnsureKey(string fullKeyPath)
            {
                var key = Normalize(fullKeyPath);
                while (!string.IsNullOrEmpty(key))
                {
                    _keys.Add(key);
                    var slash = key.LastIndexOf('\\');
                    if (slash <= 0)
                        break;
                    key = key.Substring(0, slash);
                }
            }

            public void WriteValue(string fullKeyPath, string valueName, string kind, string data)
            {
                AddValue(fullKeyPath, valueName, data);
            }

            public void DeleteValue(string fullKeyPath, string valueName)
            {
                Dictionary<string, string> values;
                if (_values.TryGetValue(Normalize(fullKeyPath), out values))
                    values.Remove(valueName ?? string.Empty);
            }

            public void DeleteKey(string fullKeyPath, bool recursive)
            {
                var key = Normalize(fullKeyPath);
                _keys.Remove(key);
                _values.Remove(key);

                if (!recursive)
                    return;

                var prefix = key + "\\";
                foreach (var child in _keys.Where(k =>
                             k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)).ToList())
                {
                    _keys.Remove(child);
                    _values.Remove(child);
                }
            }

            public IReadOnlyList<RegistryValueData> EnumerateValues(string fullKeyPath)
            {
                Dictionary<string, string> values;
                if (!_values.TryGetValue(Normalize(fullKeyPath), out values))
                    return new List<RegistryValueData>();

                return values.Select(pair => new RegistryValueData
                {
                    KeyPath = fullKeyPath,
                    Name = pair.Key,
                    Exists = true,
                    Kind = "String",
                    Data = pair.Value
                }).ToList();
            }

            public IReadOnlyList<string> EnumerateSubKeys(string fullKeyPath, bool recursive)
            {
                var prefix = Normalize(fullKeyPath) + "\\";
                return _keys
                    .Where(k => k.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)
                                && (recursive || k.IndexOf('\\', prefix.Length) < 0))
                    .OrderBy(k => k, StringComparer.OrdinalIgnoreCase)
                    .ToList();
            }

            public long GetKeyLastWriteTime(string fullKeyPath)
            {
                return 0;
            }

            private static string Normalize(string path)
            {
                return (path ?? string.Empty).TrimEnd('\\');
            }
        }
    }
}
