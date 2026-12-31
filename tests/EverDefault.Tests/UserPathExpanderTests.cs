using System;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Registry.Users;
using EverDefault.Service.Modules;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class UserPathExpanderTests
    {
        private const string Alice = "S-1-5-21-1-2-3-1001";
        private const string Bob = "S-1-5-21-1-2-3-1002";

        private static UserScope Scope()
        {
            return new UserScope(UserScopeMode.AllUsers, SystemSid,
                () => new[] { Alice, Bob }, _ => true);
        }

        private const string SystemSid = "S-1-5-18";

        [Theory]
        [InlineData(null)]
        [InlineData("")]
        [InlineData("   ")]
        public void Expand_BlankPatternYieldsNothing(string pattern)
        {
            Assert.Empty(UserPathExpander.Expand(Scope(), pattern));
        }

        [Fact]
        public void Expand_WithoutScopePassesPatternThroughUnchanged()
        {
            Assert.Equal(new[] { "hkcu\\Software\\Example" },
                UserPathExpander.Expand(null, "hkcu\\Software\\Example"));
            Assert.Equal(new[] { @"HKCU\Software\*" },
                UserPathExpander.Expand(null, @"HKCU\Software\*"));
        }

        [Fact]
        public void Expand_CurrentUserPathIsExpandedPerTargetSid()
        {
            var expanded = UserPathExpander.Expand(Scope(), @"HKCU\Software\Example").ToArray();

            Assert.Equal(new[]
            {
                @"HKEY_USERS\" + Alice + @"\Software\Example",
                @"HKEY_USERS\" + Bob + @"\Software\Example"
            }, expanded);
        }

        [Fact]
        public void Expand_CurrentUserRootIsExpandedPerTargetSid()
        {
            var expanded = UserPathExpander.Expand(Scope(), "HKCU").ToArray();

            Assert.Equal(new[]
            {
                @"HKEY_USERS\" + Alice,
                @"HKEY_USERS\" + Bob
            }, expanded);
        }

        [Theory]
        [InlineData(@"HKLM\Software\Example", @"HKEY_LOCAL_MACHINE\Software\Example")]
        [InlineData(@"hklm\Software\Example", @"HKEY_LOCAL_MACHINE\Software\Example")]
        [InlineData(@"HKU\S-1-5-21-9-9-9-1001\Software\Example", @"HKEY_USERS\S-1-5-21-9-9-9-1001\Software\Example")]
        public void Expand_NonCurrentUserPathIsCanonicalizedOnce(string pattern, string expected)
        {
            Assert.Equal(new[] { expected }, UserPathExpander.Expand(Scope(), pattern).ToArray());
        }

        [Fact]
        public void Expand_WildcardKeepsSuffixAndExpandsStaticPrefix()
        {
            var expanded = UserPathExpander.Expand(Scope(), @"HKCU\Software\*\Example").ToArray();

            Assert.Equal(new[]
            {
                @"HKEY_USERS\" + Alice + @"\Software\*\Example",
                @"HKEY_USERS\" + Bob + @"\Software\*\Example"
            }, expanded);
        }

        [Fact]
        public void Expand_NonCurrentUserWildcardCanonicalizesPrefixOnly()
        {
            var expanded = UserPathExpander.Expand(Scope(), @"hklm\Software\*\Example").ToArray();

            Assert.Equal(new[] { @"HKEY_LOCAL_MACHINE\Software\*\Example" }, expanded);
        }

        [Fact]
        public void Expand_BareWildcardIsReturnedAsIs()
        {
            Assert.Equal(new[] { "*" }, UserPathExpander.Expand(Scope(), "*").ToArray());
            Assert.Equal(new[] { "?" }, UserPathExpander.Expand(Scope(), "?").ToArray());
        }

        [Fact]
        public void Expand_UnknownHiveFallsBackToOriginalPattern()
        {
            Assert.Equal(new[] { @"BOGUS\Software\Example" },
                UserPathExpander.Expand(Scope(), @"BOGUS\Software\Example").ToArray());
            Assert.Equal(new[] { @"BOGUS\Software\*\Example" },
                UserPathExpander.Expand(Scope(), @"BOGUS\Software\*\Example").ToArray());
        }

        [Fact]
        public void Expand_ScopeWithoutSidsYieldsNothingForCurrentUser()
        {
            var empty = new UserScope(UserScopeMode.AllUsers, SystemSid, () => new string[0], _ => true);

            Assert.Empty(UserPathExpander.Expand(empty, @"HKCU\Software\Example"));
            Assert.Empty(UserPathExpander.Expand(empty, @"HKCU\Software\*"));
        }
    }
}
