using System;
using System.Threading;
using EverDefault.Core.Model;

namespace EverDefault.Service.Hosting
{
    /// <summary>
    /// Counts engine outcomes. Change counters are derived from log result values because
    /// handlers report their outcome through the change log.
    /// </summary>
    public sealed class EngineMetrics
    {
        private int _observed;
        private int _blocked;
        private int _failed;
        private long _logLastId;

        public int ObservedCount
        {
            get { return Volatile.Read(ref _observed); }
        }

        public int BlockedCount
        {
            get { return Volatile.Read(ref _blocked); }
        }

        public int FailedCount
        {
            get { return Volatile.Read(ref _failed); }
        }

        public long LogLastId
        {
            get { return Interlocked.Read(ref _logLastId); }
        }

        public void OnLogAppended(ChangeLogEntry entry)
        {
            if (entry == null)
                return;

            var result = entry.Result ?? string.Empty;
            if (string.Equals(result, "failed", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _failed);
            else if (string.Equals(result, "logged", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _observed);
            else if (string.Equals(result, "restored", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(result, "deleted", StringComparison.OrdinalIgnoreCase)
                     || string.Equals(result, "removed", StringComparison.OrdinalIgnoreCase))
                Interlocked.Increment(ref _blocked);

            // Events may be raised out of order across handler threads; keep the maximum.
            while (true)
            {
                var current = Interlocked.Read(ref _logLastId);
                if (entry.Id <= current)
                    break;
                if (Interlocked.CompareExchange(ref _logLastId, entry.Id, current) == current)
                    break;
            }
        }

        public void SetLogLastId(long id)
        {
            Interlocked.Exchange(ref _logLastId, id);
        }

        public void Reset()
        {
            Interlocked.Exchange(ref _observed, 0);
            Interlocked.Exchange(ref _blocked, 0);
            Interlocked.Exchange(ref _failed, 0);
            Interlocked.Exchange(ref _logLastId, 0);
        }
    }
}
