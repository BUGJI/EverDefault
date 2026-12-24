using System;

namespace EverDefault.Service.Hosting
{
    public enum WatchMode
    {
        Exact = 0,
        AncestorFallback = 1,
        Failed = 2
    }

    /// <summary>
    /// Effective watch target and how it was resolved. Diagnostics distinguish an exact
    /// target watch from an ancestor fallback and from a failed registration.
    /// </summary>
    public sealed class WatchDiagnostic
    {
        public string RequestedPath { get; set; }

        public string EffectivePath { get; set; }

        public WatchMode Mode { get; set; }

        public string Reason { get; set; }

        public string FailureKind { get; set; }

        public int Win32Error { get; set; }

        public override string ToString()
        {
            var text = Mode == WatchMode.Failed
                ? "failed '" + RequestedPath + "': " + Reason
                : "watching '" + EffectivePath + "' (" + Mode + " for '" + RequestedPath + "')";
            return text;
        }
    }
}
