using System;
using System.Collections.Generic;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Core.Os;
using EverDefault.Ipc;

namespace EverDefault.Service.Hosting
{
    /// <summary>
    /// Immutable view of the current rule set and its detected conflicts.
    ///
    /// Mutability contract:
    /// - The snapshot owns a private canonical copy of every rule and conflict report.
    /// - Collection properties return read-only views backed by private copies.
    /// - Rule and conflict properties return defensive deep copies on each access, so a
    ///   consumer mutation cannot alter the published snapshot or any later snapshot read.
    /// - RuleBase itself remains mutable for editing/serialization at the IPC/UI boundary.
    /// </summary>
    public sealed class RuleCatalogSnapshot
    {
        private readonly List<RuleBase> _rules;
        private readonly Dictionary<Guid, RuleBase> _byId;
        private readonly HashSet<Guid> _ambiguous;
        private readonly IReadOnlyList<ConflictReport> _reports;
        private readonly HashSet<Guid> _conflictingIds;
        private readonly IReadOnlyCollection<Guid> _conflictingView;

        // Status polling needs only the count. Reading Rules clones every nested collection.
        public int RuleCount => _rules.Count;
        public int ConflictCount => _reports.Count;

        public static readonly RuleCatalogSnapshot Empty = new RuleCatalogSnapshot(
            new List<RuleBase>(),
            new List<ConflictReport>(),
            new HashSet<Guid>());

        public RuleCatalogSnapshot(
            IReadOnlyList<RuleBase> rules,
            IReadOnlyList<ConflictReport> reports,
            HashSet<Guid> conflicting)
            : this(RuleClone.CloneAll(rules), reports, conflicting)
        {
        }

        internal static RuleCatalogSnapshot Build(IEnumerable<RuleBase> source, RuleConflictDetector detector)
        {
            // Detect against the private copy. Only this class can take ownership
            // of a list without cloning its mutable rules a second time.
            var owned = RuleClone.CloneAll(source);
            var reports = detector.Detect(owned, out var affected);
            return new RuleCatalogSnapshot(owned, reports, affected, true);
        }

        private RuleCatalogSnapshot(List<RuleBase> owned, IReadOnlyList<ConflictReport> reports,
            HashSet<Guid> conflicting, bool ownsIndex = false)
        {
            _rules = owned;
            _byId = new Dictionary<Guid, RuleBase>(_rules.Count);
            foreach (var rule in _rules)
            {
                if (!_byId.ContainsKey(rule.Id))
                    _byId.Add(rule.Id, rule);
                else
                {
                    // Legacy files may contain two definitions of one ID. Never let a
                    // conditional edit compare one of them and overwrite the other.
                    if (_ambiguous == null) _ambiguous = new HashSet<Guid>();
                    _ambiguous.Add(rule.Id);
                }
            }

            // Detection already used the private copies. Avoid enumerating all
            // pairs here: large indexes construct only the requested reports.
            if (ownsIndex)
            {
                _reports = reports;
                _conflictingIds = conflicting;
                _conflictingView = new List<Guid>(conflicting).AsReadOnly();
                return;
            }

            var copies = new List<ConflictReport>(reports?.Count ?? 0);
            _reports = copies;
            if (reports != null)
            {
                foreach (var report in reports)
                {
                    if (report == null)
                        continue;

                    var first = ResolveRule(report.First, _byId);
                    var second = ResolveRule(report.Second, _byId);
                    copies.Add(new ConflictReport
                    {
                        First = first,
                        Second = second,
                        Description = report.Description
                    });
                }
            }

            _conflictingIds = new HashSet<Guid>();
            if (conflicting != null)
            {
                foreach (var id in conflicting)
                    _conflictingIds.Add(id);
            }

            // Conflict reports are part of the snapshot contract too: include any rule ids
            // carried by report objects even if a caller forgot to list them in the set.
            foreach (var report in _reports)
            {
                if (report.First != null)
                    _conflictingIds.Add(report.First.Id);
                if (report.Second != null)
                    _conflictingIds.Add(report.Second.Id);
            }

            _conflictingView = new List<Guid>(_conflictingIds).AsReadOnly();
        }

        /// <summary>
        /// Defensive deep copies of the snapshot rules. Mutating the returned list or any
        /// returned rule cannot affect the catalog snapshot.
        /// </summary>
        public IReadOnlyList<RuleBase> Rules
        {
            get { return RuleClone.CloneAll(_rules).AsReadOnly(); }
        }

        // Preserve FirstOrDefault's first-match semantics even on older stores
        // with duplicate IDs. Only requested records cross the ownership boundary.
        internal RuleBase CopyRule(Guid id) =>
            _byId.TryGetValue(id, out var rule) ? RuleClone.Clone(rule) : null;

        internal bool IsAmbiguous(Guid id) => _ambiguous != null && _ambiguous.Contains(id);

        internal List<RuleBase> CopyRules() => RuleClone.CloneAll(_rules);

        // The desktop uses all affected IDs, not one formatted string per pair.
        // Bound the preview before allocating strings, even for very long rule names.
        internal RuleListResult RuleList(DateTime startedUtc, int revision, bool previewConflicts)
        {
            var result = new RuleListResult
            {
                RulesRevision = revision, StartedUtc = startedUtc, Rules = CopyRules(),
                ConflictCount = _reports.Count, ConflictingRuleIds = new List<Guid>(_conflictingView)
            };
            // Older desktop versions use Conflicts.Count as the exact pair count.
            if (!previewConflicts)
            {
                result.Conflicts = ConflictMessages();
                return result;
            }

            int remaining = 64 * 1024;
            for (int i = 0; i < Math.Min(_reports.Count, ConflictPageQuery.PageSize); i++)
            {
                var report = _reports[i];
                long length = MessageLength(report);
                if (length > remaining) break;
                result.Conflicts.Add(report.ToString());
                remaining -= (int)length;
            }
            return result;
        }

        // Separators in ConflictReport.ToString are " <-> " and ": ".
        private static long MessageLength(ConflictReport report) =>
            7L + (report.First == null ? 1 : report.First.Name?.Length ?? 0)
               + (report.Second == null ? 1 : report.Second.Name?.Length ?? 0)
               + (report.Description?.Length ?? 0);

        internal List<string> ConflictMessages(int offset = 0, int limit = int.MaxValue)
        {
            if (offset < 0 || offset > _reports.Count || limit < 1)
                throw new ArgumentOutOfRangeException(nameof(offset));
            int count = Math.Min(limit, _reports.Count - offset);
            // UTF-16 length is a lower bound on UTF-8 bytes. Avoid constructing
            // a huge list for legacy callers if even that cannot fit in a frame.
            long length = 0;
            for (int i = 0; i < count; i++)
            {
                length += MessageLength(_reports[offset + i]);
                if (length > IpcProtocol.MaxFrameBytes)
                    throw new InvalidOperationException("冲突明细过多，请升级客户端或使用分页查询。");
            }
            var messages = new List<string>(count);
            for (int i = 0; i < count; i++) messages.Add(_reports[offset + i].ToString());
            return messages;
        }

        /// <summary>Defensive copies of the detected conflict reports.</summary>
        public IReadOnlyList<ConflictReport> ConflictReports
        {
            get
            {
                var copies = new List<ConflictReport>(_reports.Count);
                foreach (var report in _reports)
                {
                    copies.Add(new ConflictReport
                    {
                        First = RuleClone.Clone(report.First),
                        Second = RuleClone.Clone(report.Second),
                        Description = report.Description
                    });
                }

                return copies.AsReadOnly();
            }
        }

        /// <summary>Ids involved in any conflict; the returned collection is read-only.</summary>
        public IReadOnlyCollection<Guid> Conflicting
        {
            get { return _conflictingView; }
        }

        public bool IsConflicting(Guid ruleId)
        {
            return _conflictingIds.Contains(ruleId);
        }

        private static RuleBase ResolveRule(RuleBase reportRule, Dictionary<Guid, RuleBase> canonical)
        {
            if (reportRule == null)
                return null;

            RuleBase match;
            return canonical.TryGetValue(reportRule.Id, out match)
                ? match
                : RuleClone.Clone(reportRule);
        }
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
        private int _revision = 1;

        internal RuleCatalogSnapshot Read(out int revision)
        {
            lock (_sync)
            {
                revision = _revision;
                return _snapshot;
            }
        }

        internal List<string> ReadConflicts(ConflictPageQuery page, DateTime startedUtc)
        {
            var snapshot = Read(out int revision);
            if (page == null) return snapshot.ConflictMessages(); // existing unpaged callers
            if (page.StartedUtc.Kind != DateTimeKind.Utc || page.StartedUtc != startedUtc ||
                page.RulesRevision != revision)
                throw new InvalidOperationException(RuleChange.ConflictMessage);
            if (page.Limit < 1 || page.Limit > ConflictPageQuery.PageSize || page.Offset < 0)
                throw new ArgumentOutOfRangeException(nameof(page));
            return snapshot.ConflictMessages(page.Offset, page.Limit);
        }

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
            var snapshot = Prepare(rules);
            Publish(snapshot);
            return snapshot;
        }

        internal RuleCatalogSnapshot Prepare(IEnumerable<RuleBase> rules) =>
            RuleCatalogSnapshot.Build(rules, _detector);

        internal void Publish(RuleCatalogSnapshot snapshot, Action publishScope = null)
        {
            lock (_sync)
            {
                // Only swap prepared references here. A dispatch that observes the new
                // handlers must also observe the new snapshot at its final validity check.
                publishScope?.Invoke();
                _snapshot = snapshot;
                _revision = _revision == int.MaxValue ? 1 : _revision + 1;
            }
        }

        public bool IsRunnable(
            RuleBase rule,
            AppSettings settings,
            OsInfo os,
            Func<RuleModule, bool> handlerExists)
        {
            return IsRunnable(Current, rule, settings, os, handlerExists);
        }

        internal static bool IsRunnable(RuleCatalogSnapshot snapshot, RuleBase rule,
            AppSettings settings, OsInfo os, Func<RuleModule, bool> handlerExists)
        {
            if (rule == null || !rule.Enabled || snapshot.IsConflicting(rule.Id))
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
