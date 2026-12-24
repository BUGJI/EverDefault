using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;

namespace EverDefault.Service.Modules
{
    public enum RuleRunStatus
    {
        Succeeded = 0,
        Partial = 1,
        Failed = 2
    }

    public sealed class RuleRunIssue
    {
        public string Sid { get; set; }

        public string Reason { get; set; }
    }

    public sealed class RuleRunCoverage
    {
        public int Targeted { get; set; }

        public int Processed { get; set; }

        public int Skipped { get; set; }

        public int Failed { get; set; }

        public IList<RuleRunIssue> Issues { get; set; } = new List<RuleRunIssue>();

        public string Describe()
        {
            var text = "targeted=" + Targeted + ", processed=" + Processed
                       + ", skipped=" + Skipped + ", failed=" + Failed;
            if (Issues != null && Issues.Count > 0)
            {
                text += " (" + string.Join(", ",
                    Issues.Select(i => i.Sid + ":" + i.Reason)) + ")";
            }

            return text;
        }
    }

    /// <summary>Result of one handler run, so the engine can report real success/failure.</summary>
    public sealed class RuleRunOutcome
    {
        private RuleRunOutcome(RuleRunStatus status, string error, RuleRunCoverage coverage)
        {
            Status = status;
            Error = error;
            Coverage = coverage;
        }

        public RuleRunStatus Status { get; private set; }

        public bool Succeeded
        {
            get { return Status == RuleRunStatus.Succeeded; }
        }

        public bool IsPartial
        {
            get { return Status == RuleRunStatus.Partial; }
        }

        public string Error { get; private set; }

        public RuleRunCoverage Coverage { get; private set; }

        public static RuleRunOutcome Ok()
        {
            return Ok(null);
        }

        public static RuleRunOutcome Ok(RuleRunCoverage coverage)
        {
            return new RuleRunOutcome(RuleRunStatus.Succeeded, null, coverage);
        }

        public static RuleRunOutcome Partial(string error)
        {
            return Partial(error, null);
        }

        public static RuleRunOutcome Partial(string error, RuleRunCoverage coverage)
        {
            return new RuleRunOutcome(RuleRunStatus.Partial, error, coverage);
        }

        public static RuleRunOutcome Failed(string error)
        {
            return Failed(error, null);
        }

        public static RuleRunOutcome Failed(string error, RuleRunCoverage coverage)
        {
            return new RuleRunOutcome(RuleRunStatus.Failed, error, coverage);
        }
    }

    /// <summary>
    /// Per-module logic: where to watch, how to capture a baseline, and what to do when
    /// a change is detected. Handlers are invoked on the watcher/scheduler threads.
    /// </summary>
    public interface IRuleModuleHandler
    {
        RuleModule Module { get; }

        IEnumerable<WatchRegistration> GetWatchTargets(RuleBase rule);

        void CaptureBaseline(RuleBase rule);

        RuleRunOutcome Handle(RuleBase rule, ChangeOrigin origin);
    }
}
