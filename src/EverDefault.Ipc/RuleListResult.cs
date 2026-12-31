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

        public List<string> Conflicts { get; set; } = new List<string>();

        public List<Guid> ConflictingRuleIds { get; set; } = new List<Guid>();
    }
}
