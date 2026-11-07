using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Core.Os;

namespace EverDefault.Service.Hosting
{
    /// <summary>Immutable view of the current rule set and its detected conflicts.</summary>
    public sealed class RuleCatalogSnapshot
    {
        public static readonly RuleCatalogSnapshot Empty = new RuleCatalogSnapshot(
            new List<RuleBase>().AsReadOnly(),
            new List<ConflictReport>().AsReadOnly(),
            new HashSet<Guid>());

        public RuleCatalogSnapshot(
            IReadOnlyList<RuleBase> rules,
            IReadOnlyList<ConflictReport> reports,
            HashSet<Guid> conflicting)
        {
            Rules = rules;
            ConflictReports = reports;
            Conflicting = conflicting;
        }

        public IReadOnlyList<RuleBase> Rules { get; private set; }

        public IReadOnlyList<ConflictReport> ConflictReports { get; private set; }

        public HashSet<Guid> Conflicting { get; private set; }
    }

    /// <summary>
    /// Owns the current rule snapshot and conflict detection. Readers always get an
    /// immutable snapshot, so reloads never publish a half-updated list.
    /// </summary>
    public sealed class RuleCatalog
    {
        private readonly object _sync = new object();
        private readonly RuleConflictDetector _detector = new RuleConflictDetector();
        private RuleCatalogSnapshot _snapshot = RuleCatalogSnapshot.Empty;

        public RuleCatalogSnapshot Current
        {
            get
            {
                lock (_sync)
                    return _snapshot;
            }
        }

        public RuleCatalogSnapshot Rebuild(IEnumerable<RuleBase> rules)
        {
            var list = (rules ?? Enumerable.Empty<RuleBase>())
                .Where(r => r != null)
                .ToList();

            var reports = _detector.Detect(list).ToList();
            var conflicting = new HashSet<Guid>();
            foreach (var report in reports)
            {
                if (report.First != null)
                    conflicting.Add(report.First.Id);
                if (report.Second != null)
                    conflicting.Add(report.Second.Id);
            }

            var snapshot = new RuleCatalogSnapshot(list.AsReadOnly(), reports.AsReadOnly(), conflicting);
            lock (_sync)
                _snapshot = snapshot;

            return snapshot;
        }

        public bool IsRunnable(
            RuleBase rule,
            AppSettings settings,
            OsInfo os,
            Func<RuleModule, bool> handlerExists)
        {
            if (rule == null || !rule.Enabled)
                return false;

            var snapshot = Current;
            if (snapshot.Conflicting.Contains(rule.Id))
                return false;

            if (handlerExists != null && !handlerExists(rule.Module))
                return false;

            var family = settings != null && settings.OsOverride != OsFamily.Unknown
                ? settings.OsOverride
                : os.Family;
            return rule.Supports(family);
        }
    }
}
