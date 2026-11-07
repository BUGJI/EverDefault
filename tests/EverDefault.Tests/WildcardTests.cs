using EverDefault.Core.Util;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class WildcardTests
    {
        [Theory]
        [InlineData("HKCU\\Software\\Foo", "HKCU\\Software\\*", true)]
        [InlineData("HKCU\\Software\\Foo\\Bar", "HKCU\\Software\\*", true)]
        [InlineData("HKCU\\Software\\Foo", "HKCU\\Other\\*", false)]
        [InlineData("HKCU\\Software\\Foo", "hkcu\\software\\foo", true)]
        [InlineData("abc", "a?c", true)]
        [InlineData("abc", "a?d", false)]
        public void IsMatch_HandlesWildcards(string input, string pattern, bool expected)
        {
            Assert.Equal(expected, Wildcard.IsMatch(input, pattern));
        }

        [Fact]
        public void IsMatch_EmptyPatternMatchesEmptyInputOnly()
        {
            Assert.True(Wildcard.IsMatch(null, null));
            Assert.True(Wildcard.IsMatch(string.Empty, string.Empty));
            Assert.False(Wildcard.IsMatch("x", null));
        }

        [Theory]
        [InlineData("HKCU\\Software\\*\\Bar", "HKCU\\Software")]
        [InlineData("HKCU\\Software\\Foo", "HKCU\\Software\\Foo")]
        [InlineData("*.pdf", "")]
        [InlineData(null, "")]
        public void StaticPrefix_ReturnsFixedPrefix(string pattern, string expected)
        {
            Assert.Equal(expected, Wildcard.StaticPrefix(pattern));
        }

        [Theory]
        [InlineData("a*", true)]
        [InlineData("a?c", true)]
        [InlineData("abc", false)]
        [InlineData(null, false)]
        public void HasWildcard_DetectsWildcards(string pattern, bool expected)
        {
            Assert.Equal(expected, Wildcard.HasWildcard(pattern));
        }

        [Fact]
        public void ToRegex_MatchesEquivalentInput()
        {
            Assert.True(Wildcard.IsMatch("HKCU\\Software\\Foo", "HKCU\\*\\Foo"));
            Assert.Equal("^HKCU\\\\Software\\\\.*$", Wildcard.ToRegex("HKCU\\Software\\*"));
        }
    }
}
