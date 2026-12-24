using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Service.Hosting;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class RuleCatalogImmutabilityTests
    {
        private static RuleCatalogSnapshot BuildConflictingSnapshot(
            out DefaultAppRule first, out DefaultAppRule second)
        {
            first = new DefaultAppRule
            {
                Name = "First",
                Extensions = new List<string> { ".pdf" },
                ProgId = "Prog.A"
            };
            second = new DefaultAppRule
            {
                Name = "Second",
                Extensions = new List<string> { ".pdf" },
                ProgId = "Prog.B"
            };

            var catalog = new RuleCatalog();
            return catalog.Rebuild(new RuleBase[] { first, second });
        }

        [Fact]
        public void ConflictingCollection_CannotBeMutated()
        {
            DefaultAppRule first, second;
            var snapshot = BuildConflictingSnapshot(out first, out second);

            Assert.Contains(first.Id, snapshot.Conflicting);
            var collection = snapshot.Conflicting as ICollection<Guid>;
            Assert.NotNull(collection);
            Assert.Throws<NotSupportedException>(() => collection.Add(Guid.NewGuid()));
            Assert.Throws<NotSupportedException>(() => collection.Remove(first.Id));
        }

        [Fact]
        public void MutatingInputRulesAfterPublish_DoesNotAffectSnapshot()
        {
            DefaultAppRule first, second;
            var snapshot = BuildConflictingSnapshot(out first, out second);

            first.Name = "Mutated";
            first.ProgId = "Prog.Mutated";
            first.Extensions.Add(".exe");
            second.Name = "Mutated2";

            var rules = snapshot.Rules;
            var publishedFirst = Assert.IsType<DefaultAppRule>(
                rules.Single(r => r.Id == first.Id));
            Assert.Equal("First", publishedFirst.Name);
            Assert.Equal("Prog.A", publishedFirst.ProgId);
            Assert.Equal(new[] { ".pdf" }, publishedFirst.Extensions);
        }

        [Fact]
        public void MutatingReturnedRules_DoesNotAffectSubsequentReads()
        {
            DefaultAppRule first, second;
            var snapshot = BuildConflictingSnapshot(out first, out second);

            var returned = snapshot.Rules;
            var returnedFirst = Assert.IsType<DefaultAppRule>(returned[0]);
            returnedFirst.Name = "Hacked";
            returnedFirst.ProgId = "Prog.Hacked";
            returnedFirst.Extensions.Add(".exe");

            var again = Assert.IsType<DefaultAppRule>(snapshot.Rules[0]);
            Assert.NotEqual("Hacked", again.Name);
            Assert.NotEqual("Prog.Hacked", again.ProgId);
            Assert.DoesNotContain(".exe", again.Extensions);
        }

        [Fact]
        public void MutatingReturnedConflictReport_DoesNotAffectSnapshot()
        {
            DefaultAppRule first, second;
            var snapshot = BuildConflictingSnapshot(out first, out second);

            var report = snapshot.ConflictReports[0];
            report.Description = "tampered";
            ((DefaultAppRule)report.First).Name = "tampered";

            var again = snapshot.ConflictReports[0];
            Assert.NotEqual("tampered", again.Description);
            Assert.NotEqual("tampered", again.First.Name);
        }

        [Fact]
        public void ReturnedLists_AreReadOnly()
        {
            DefaultAppRule first, second;
            var snapshot = BuildConflictingSnapshot(out first, out second);

            Assert.Throws<NotSupportedException>(() => ((IList<RuleBase>)snapshot.Rules)[0] = first);
            Assert.Throws<NotSupportedException>(() => ((IList<ConflictReport>)snapshot.ConflictReports)[0] = null);
        }

        [Fact]
        public void SnapshotRemainsStableAcrossCatalogReads()
        {
            DefaultAppRule first, second;
            var snapshot = BuildConflictingSnapshot(out first, out second);
            var catalog = new RuleCatalog();
            var published = catalog.Rebuild(new RuleBase[] { first, second });

            // Mutating the original input and returned objects leaves Current stable.
            first.Name = "Changed";
            published.Rules[0].Name = "AlsoChanged";

            var current = catalog.Current.Rules;
            Assert.Equal(2, current.Count);
            Assert.DoesNotContain(current, r => r.Name == "Changed" || r.Name == "AlsoChanged");
        }
    }
}
