using System;
using System.Collections.Generic;
using EverDefault.Core.Model;

namespace EverDefault.Ipc
{
    /// <summary>Wire result of a getRules request.</summary>
    public sealed class RuleListResult
    {
        public int RulesRevision { get; set; }

        public DateTime StartedUtc { get; set; }

        public List<RuleBase> Rules { get; set; } = new List<RuleBase>();

        /// <summary>Total pairs. Conflicts is a preview, ConflictingRuleIds remains complete.</summary>
        public int ConflictCount { get; set; }

        public List<string> Conflicts { get; set; } = new List<string>();

        public List<Guid> ConflictingRuleIds { get; set; } = new List<Guid>();
    }

    /// <summary>Optional getConflicts payload. Returns an ordered slice of the same catalog.</summary>
    public sealed class ConflictPageQuery
    {
        public const int PageSize = 128;
        public DateTime StartedUtc { get; set; }
        public int RulesRevision { get; set; }
        public int Offset { get; set; }
        public int Limit { get; set; } = PageSize;
    }
}
