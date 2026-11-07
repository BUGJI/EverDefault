using System.Collections.Generic;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class RuleConflictDetectorTests
    {
        [Fact]
        public void CustomRules_SameValueDifferentOutcomeConflict()
        {
            var first = new CustomRegistryRule
            {
                Name = "a",
                ValueName = "NoDriveTypeAutoRun",
                KeyPatterns = new List<string> { "HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Policies\\Explorer" },
                ExpectedData = "1"
            };
            var second = new CustomRegistryRule
            {
                Name = "b",
                ValueName = "NoDriveTypeAutoRun",
                KeyPatterns = new List<string> { "HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Policies\\Explorer" },
                ExpectedData = "0"
            };

            var reports = new RuleConflictDetector().Detect(new RuleBase[] { first, second });

            Assert.Single(reports);
            Assert.Same(first, reports[0].First);
            Assert.Same(second, reports[0].Second);
        }

        [Fact]
        public void CustomRules_SameOutcomeDoNotConflict()
        {
            var first = new CustomRegistryRule
            {
                ValueName = "NoDriveTypeAutoRun",
                KeyPatterns = new List<string> { "HKCU\\Software\\Policies\\Explorer" },
                ExpectedData = "1"
            };
            var second = new CustomRegistryRule
            {
                ValueName = "NoDriveTypeAutoRun",
                KeyPatterns = new List<string> { "HKCU\\Software\\Policies\\Explorer" },
                ExpectedData = "1"
            };

            Assert.Empty(new RuleConflictDetector().Detect(new RuleBase[] { first, second }));
        }

        [Fact]
        public void CustomRules_DifferentValuesDoNotConflict()
        {
            var first = new CustomRegistryRule
            {
                ValueName = "A",
                KeyPatterns = new List<string> { "HKCU\\Software\\Policies\\Explorer" },
                ExpectedData = "1"
            };
            var second = new CustomRegistryRule
            {
                ValueName = "B",
                KeyPatterns = new List<string> { "HKCU\\Software\\Policies\\Explorer" },
                ExpectedData = "0"
            };

            Assert.Empty(new RuleConflictDetector().Detect(new RuleBase[] { first, second }));
        }

        [Fact]
        public void CustomRules_DisjointKeyPatternsDoNotConflict()
        {
            var first = new CustomRegistryRule
            {
                ValueName = "V",
                KeyPatterns = new List<string> { "HKCU\\Software\\A" },
                ExpectedData = "1"
            };
            var second = new CustomRegistryRule
            {
                ValueName = "V",
                KeyPatterns = new List<string> { "HKCU\\Software\\B" },
                ExpectedData = "0"
            };

            Assert.Empty(new RuleConflictDetector().Detect(new RuleBase[] { first, second }));
        }

        [Fact]
        public void DefaultAppRules_SameExtensionDifferentProgIdConflict()
        {
            var first = new DefaultAppRule
            {
                Extensions = new List<string> { ".pdf" },
                ProgId = "AcroExch.Document.DC"
            };
            var second = new DefaultAppRule
            {
                Extensions = new List<string> { "PDF" },
                ProgId = "SumatraPDF.pdf"
            };

            var reports = new RuleConflictDetector().Detect(new RuleBase[] { first, second });

            Assert.Single(reports);
        }

        [Fact]
        public void DefaultAppRules_SameExtensionSameProgIdDoNotConflict()
        {
            var first = new DefaultAppRule
            {
                Extensions = new List<string> { ".pdf" },
                ProgId = "AcroExch.Document.DC"
            };
            var second = new DefaultAppRule
            {
                Extensions = new List<string> { ".pdf" },
                ProgId = "acroexch.document.dc"
            };

            Assert.Empty(new RuleConflictDetector().Detect(new RuleBase[] { first, second }));
        }

        [Fact]
        public void NameSpaceRules_NeverConflict()
        {
            var first = new NameSpaceRule
            {
                PathPatterns = new List<string> { "HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\MyComputer\\NameSpace\\*" }
            };
            var second = new NameSpaceRule
            {
                PathPatterns = new List<string> { "HKCU\\Software\\Microsoft\\Windows\\CurrentVersion\\Explorer\\MyComputer\\NameSpace\\*" }
            };

            Assert.Empty(new RuleConflictDetector().Detect(new RuleBase[] { first, second }));
        }

        [Fact]
        public void ConflictingRuleIds_ReturnsBothIds()
        {
            var first = new DefaultAppRule
            {
                Extensions = new List<string> { ".pdf" },
                ProgId = "A"
            };
            var second = new DefaultAppRule
            {
                Extensions = new List<string> { ".pdf" },
                ProgId = "B"
            };

            var ids = new RuleConflictDetector().ConflictingRuleIds(new RuleBase[] { first, second });

            Assert.Equal(2, ids.Count);
            Assert.Contains(first.Id, ids);
            Assert.Contains(second.Id, ids);
        }
    }
}
