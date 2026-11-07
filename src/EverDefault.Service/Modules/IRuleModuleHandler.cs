using System.Collections.Generic;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;

namespace EverDefault.Service.Modules
{
    /// <summary>Result of one handler run, so the engine can report real success/failure.</summary>
    public sealed class RuleRunOutcome
    {
        private RuleRunOutcome(bool succeeded, string error)
        {
            Succeeded = succeeded;
            Error = error;
        }

        public bool Succeeded { get; private set; }

        public string Error { get; private set; }

        public static RuleRunOutcome Ok()
        {
            return new RuleRunOutcome(true, null);
        }

        public static RuleRunOutcome Failed(string error)
        {
            return new RuleRunOutcome(false, error);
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
