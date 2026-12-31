using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.App;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class AppFormatsTests
    {
        [Theory]
        [InlineData(null, null)]
        [InlineData("", null)]
        [InlineData("   ", null)]
        [InlineData("C:\\Tools\\app.exe", "C:\\Tools\\app.exe")]
        [InlineData("C:\\Tools\\app.exe --flag", "C:\\Tools\\app.exe")]
        [InlineData("\"C:\\Program Files\\App\\app.exe\" \"%1\"", "C:\\Program Files\\App\\app.exe")]
        [InlineData("  \"C:\\Program Files\\App\\app.exe\"  ", "C:\\Program Files\\App\\app.exe")]
        public void ExtractExe_HandlesQuotedAndUnquotedCommands(string command, string expected)
        {
            Assert.Equal(expected, AppFormats.ExtractExe(command));
        }

        [Fact]
        public void ExtractExe_ExpandsEnvironmentVariables()
        {
            const string variable = "EVERDEFAULT_EXTRACT_EXE_TEST";
            var previous = Environment.GetEnvironmentVariable(variable);
            try
            {
                Environment.SetEnvironmentVariable(variable, @"C:\Expanded");
                Assert.Equal(@"C:\Expanded\app.exe", AppFormats.ExtractExe("\"%EVERDEFAULT_EXTRACT_EXE_TEST%\\app.exe\""));
                Assert.Equal(@"C:\Expanded\app.exe", AppFormats.ExtractExe("%EVERDEFAULT_EXTRACT_EXE_TEST%\\app.exe --flag"));
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
            }
        }

        [Fact]
        public void ExtractExe_ExpandsOtherEnvironmentVariablesWhenOnlyVarsPresent()
        {
            const string variable = "EVERDEFAULT_EXTRACT_EXE_ONLY";
            var previous = Environment.GetEnvironmentVariable(variable);
            try
            {
                Environment.SetEnvironmentVariable(variable, "app.exe");
                Assert.Equal("app.exe", AppFormats.ExtractExe("\"%EVERDEFAULT_EXTRACT_EXE_ONLY%\" /q"));
            }
            finally
            {
                Environment.SetEnvironmentVariable(variable, previous);
            }
        }

        [Fact]
        public void FlattenByExtension_NormalizesAndUsesCaseInsensitiveKeys()
        {
            var groups = new[]
            {
                new FormatGroup { ProgId = "First", Extensions = new List<string> { ".PDF", "jpg", " txt " } },
                new FormatGroup { ProgId = "Second", Extensions = new List<string> { "JPG", "png", null, "  " } }
            };

            var map = AppFormats.FlattenByExtension(groups);

            Assert.Equal(4, map.Count);
            Assert.Equal("First", map[".pdf"]);
            Assert.Equal("First", map[".txt"]);
            Assert.Equal("Second", map[".jpg"]);
            Assert.Equal("Second", map[".png"]);
            Assert.True(map.ContainsKey(".JPG"));
        }

        [Fact]
        public void FlattenByExtension_NullGroupsReturnEmptyMap()
        {
            Assert.Empty(AppFormats.FlattenByExtension(null));
            Assert.Empty(AppFormats.FlattenByExtension(new FormatGroup[0]));
        }

        [Fact]
        public void FormatGroup_ExtensionsText_EmptyReturnsEmpty()
        {
            Assert.Equal(string.Empty, new FormatGroup().ExtensionsText);
            Assert.Equal(string.Empty, new FormatGroup { Extensions = null }.ExtensionsText);
        }

        [Fact]
        public void FormatGroup_ExtensionsText_JoinsUpToTwentyEntries()
        {
            var extensions = Enumerable.Range(1, 20).Select(i => ".e" + i).ToList();
            var group = new FormatGroup { Extensions = extensions };

            Assert.Equal(string.Join(", ", extensions), group.ExtensionsText);
        }

        [Fact]
        public void FormatGroup_ExtensionsText_TruncatesAfterTwentyEntries()
        {
            var extensions = Enumerable.Range(1, 21).Select(i => ".e" + i).ToList();
            var group = new FormatGroup { Extensions = extensions };

            Assert.Equal(string.Join(", ", extensions.Take(20)) + " 等 21 项", group.ExtensionsText);
        }

        [Fact]
        public void FormatGroupPreset_SummaryUsesNameAsText()
        {
            var small = new FormatGroupPreset("Small", ".a", ".b");
            var large = new FormatGroupPreset("Large",
                Enumerable.Range(1, 17).Select(i => ".e" + i).ToArray());

            Assert.Equal("Small", small.ToString());
            Assert.Equal(".a, .b", small.Summary);
            Assert.Equal(string.Join(", ", large.Extensions.Take(16)) + " …", large.Summary);
        }

        [Fact]
        public void FormatGroups_PresetsAreNormalizedAndUnique()
        {
            var presets = FormatGroups.All;

            Assert.NotEmpty(presets);
            Assert.Equal(presets.Count, presets.Select(p => p.Name).Distinct(StringComparer.Ordinal).Count());
            Assert.All(presets, preset =>
            {
                Assert.NotEmpty(preset.Extensions);
                Assert.All(preset.Extensions, extension =>
                {
                    Assert.False(string.IsNullOrWhiteSpace(extension));
                    Assert.Equal(extension.ToLowerInvariant(), extension);
                    Assert.StartsWith(".", extension);
                    Assert.Equal(1, extension.IndexOf('.', 1) < 0 ? 1 : 0);
                });
                Assert.Equal(preset.Extensions.Count,
                    preset.Extensions.Distinct(StringComparer.OrdinalIgnoreCase).Count());
            });
        }
    }
}
