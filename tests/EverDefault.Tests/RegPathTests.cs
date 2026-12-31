using System;
using EverDefault.Registry.Access;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class RegPathTests
    {
        [Theory]
        [InlineData("HKCU\\Software\\Foo", RegistryHiveRoot.CurrentUser, "Software\\Foo", "HKEY_CURRENT_USER\\Software\\Foo")]
        [InlineData("HKLM\\SOFTWARE\\Bar", RegistryHiveRoot.LocalMachine, "SOFTWARE\\Bar", "HKEY_LOCAL_MACHINE\\SOFTWARE\\Bar")]
        [InlineData("HKU\\S-1-5-21-1", RegistryHiveRoot.Users, "S-1-5-21-1", "HKEY_USERS\\S-1-5-21-1")]
        [InlineData("HKCR\\.pdf", RegistryHiveRoot.ClassesRoot, ".pdf", "HKEY_CLASSES_ROOT\\.pdf")]
        [InlineData("HKCC\\System", RegistryHiveRoot.CurrentConfig, "System", "HKEY_CURRENT_CONFIG\\System")]
        [InlineData("HKEY_CURRENT_USER\\Software\\Foo", RegistryHiveRoot.CurrentUser, "Software\\Foo", "HKEY_CURRENT_USER\\Software\\Foo")]
        [InlineData("  hkcu  \\Software\\Foo  ", RegistryHiveRoot.CurrentUser, "Software\\Foo", "HKEY_CURRENT_USER\\Software\\Foo")]
        [InlineData("HKCU", RegistryHiveRoot.CurrentUser, "", "HKEY_CURRENT_USER")]
        [InlineData("HKLM\\", RegistryHiveRoot.LocalMachine, "", "HKEY_LOCAL_MACHINE")]
        public void Parse_RecognizesAliasesAndCanonicalizesHive(
            string input, RegistryHiveRoot hive, string subKey, string canonical)
        {
            var path = RegPath.Parse(input);

            Assert.Equal(hive, path.Hive);
            Assert.Equal(subKey, path.SubKey);
            Assert.Equal(canonical, path.Canonical);
            Assert.Equal(canonical, path.ToString());
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void Parse_RejectsMissingPath(string input)
        {
            var error = Assert.Throws<ArgumentException>(() => RegPath.Parse(input));
            Assert.Equal("fullPath", error.ParamName);
        }

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        [InlineData("HKEY_BOGUS")]
        [InlineData("HKCU2")]
        public void ParseHive_RejectsUnknownOrEmptyHive(string root)
        {
            var error = Assert.Throws<ArgumentException>(() => RegPath.ParseHive(root));
            Assert.Equal("root", error.ParamName);
        }

        [Fact]
        public void Parse_RejectsUnknownHiveInFullPath()
        {
            var error = Assert.Throws<ArgumentException>(() => RegPath.Parse("BOGUS\\Software"));
            Assert.Equal("root", error.ParamName);
        }

        [Theory]
        [InlineData(RegistryHiveRoot.CurrentUser, "HKEY_CURRENT_USER")]
        [InlineData(RegistryHiveRoot.LocalMachine, "HKEY_LOCAL_MACHINE")]
        [InlineData(RegistryHiveRoot.Users, "HKEY_USERS")]
        [InlineData(RegistryHiveRoot.ClassesRoot, "HKEY_CLASSES_ROOT")]
        [InlineData(RegistryHiveRoot.CurrentConfig, "HKEY_CURRENT_CONFIG")]
        public void HiveName_MapsEveryKnownHive(RegistryHiveRoot hive, string expected)
        {
            Assert.Equal(expected, RegPath.HiveName(hive));
        }

        [Fact]
        public void HiveName_FallsBackToCurrentUserForUnknownEnumValue()
        {
            Assert.Equal("HKEY_CURRENT_USER", RegPath.HiveName((RegistryHiveRoot)42));
        }

        [Fact]
        public void Constructor_NormalizesNullSubKeyToEmpty()
        {
            var path = new RegPath(RegistryHiveRoot.Users, null);

            Assert.Equal(string.Empty, path.SubKey);
            Assert.Equal("HKEY_USERS", path.Canonical);
        }
    }
}
