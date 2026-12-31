using System;
using EverDefault.App;
using EverDefault.Core.Model;
using EverDefault.Registry.Associations;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class DesktopHomeRecommendationTests
    {
        // Synthetic handlers share one app. Web protocols also share one ProgID.
        private static AssociationEntry Resolve(string name, AssociationKind kind)
        {
            if (name == ".absent") return null;
            return new AssociationEntry
            {
                Name = name,
                Kind = kind,
                AppName = "Example",
                ProgId = kind == AssociationKind.FileExtension ? "Example" + name : "Example.Web"
            };
        }

        [Fact]
        public void SameAppDocumentGroupOnlyAddsMissingFormatsAndTheirMappings()
        {
            var prior = new DefaultAppRule { Extensions = { " DOC " }, AppName = "Other" };
            var rules = ProtectionBuilder.BuildCurrentRules(new[] { ".doc", ".docx", ".xls", ".docx" },
                null, new RuleBase[] { prior }, Resolve);

            var added = Assert.Single(rules);
            Assert.Equal(new[] { ".docx", ".xls" }, added.Extensions);
            Assert.Equal(2, added.ProgIdMap.Count);
            Assert.Equal("Example.docx", added.ProgIdMap[".docx"]);
            Assert.Equal("Example.xls", added.ProgIdMap[".xls"]);
            Assert.Equal(RuleNaming.ForDefaultApp(added.Extensions, null, "Example"), added.Name);
            Assert.Equal(" DOC ", Assert.Single(prior.Extensions));
        }

        [Fact]
        public void SharedBrowserHandlerDoesNotRecreateCoveredProtocol()
        {
            var prior = new DefaultAppRule { Protocols = { "HTTP:" } };
            var rules = ProtectionBuilder.BuildCurrentRules(null, new[] { "http", "https" },
                new RuleBase[] { prior }, Resolve);

            var added = Assert.Single(rules);
            Assert.Equal("https", Assert.Single(added.Protocols));
            Assert.Equal("Example.Web", added.ProtocolProgId);
            Assert.Equal(RuleNaming.ForDefaultApp(null, null, "Example", added.Protocols), added.Name);
        }

        [Fact]
        public void RepeatingRecommendationAddsNothingEvenIfExistingRulesAreDisabled()
        {
            var files = new[] { ".doc", ".absent" };
            var links = new[] { "http", "https" };
            var first = ProtectionBuilder.BuildCurrentRules(files, links, null, Resolve);
            Assert.Equal(2, first.Count);
            foreach (var rule in first) rule.Enabled = false;

            Assert.Empty(ProtectionBuilder.BuildCurrentRules(files, links, first, Resolve));
        }

        [Fact]
        public void ResolvesEachUncoveredTargetOnlyOnce()
        {
            int lookups = 0;
            var prior = new DefaultAppRule { Protocols = { "http" }, Extensions = { ".doc" } };
            var rules = ProtectionBuilder.BuildCurrentRules(new[] { "DOC", ".docx", "DOCX" },
                new[] { "HTTP:", "https", "HTTPS" }, new[] { prior }, (name, kind) =>
                {
                    lookups++;
                    return Resolve(name, kind);
                });
            Assert.Equal(2, lookups);
            Assert.Equal(2, rules.Count);
        }

        [Fact]
        public void FileAndProtocolTargetsStayIndependent()
        {
            var prior = new DefaultAppRule { Extensions = { ".http" } };
            var rules = ProtectionBuilder.BuildCurrentRules(Array.Empty<string>(), new[] { "http" },
                new RuleBase[] { prior }, Resolve);

            Assert.Equal("http", Assert.Single(Assert.Single(rules).Protocols));
        }
    }
}
