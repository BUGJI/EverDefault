using System;
using System.Collections.Generic;
using EverDefault.Core.Model;
using EverDefault.Core.Storage;
using EverDefault.Ipc;

namespace EverDefault.Service.Hosting
{
    /// <summary>Keep the engine's counters and cursors in the same generation as the stored rows.</summary>
    internal sealed class ServiceActivityLog : IChangeLogStore, IDisposable
    {
        private const int MaxLogEntries = 5000;
        private readonly object _gate = new object();
        private readonly IChangeLogStore _store;
        private readonly EngineMetrics _metrics = new EngineMetrics();
        private int _generation;
        private int _retentionRevision;
        private int _maintenanceRequest;
        private bool _disposed;
        private ChangeLogEntry _notification;

        internal ServiceActivityLog(IChangeLogStore store)
        {
            _store = store;
            _store.Appended += OnStored;
        }

        // The store publishes its assigned ID after releasing its own lock but
        // before Append returns. Do not let Clear split that operation in two.
        private void OnStored(ChangeLogEntry entry)
        {
            _metrics.OnLogAppended(entry);
            if (Appended != null) _notification = entry;
        }

        public event Action<ChangeLogEntry> Appended;

        public void Append(ChangeLogEntry entry)
        {
            ChangeLogEntry notification;
            lock (_gate)
            {
                try
                {
                    _store.Append(entry);
                    notification = _notification;
                }
                finally { _notification = null; }
            }
            // Observers may read the log, clear it or schedule their own work.
            if (notification != null) Appended?.Invoke(notification);
        }

        public void Clear()
        {
            lock (_gate)
            {
                _store.Clear();
                _metrics.Reset();
                _generation++;
            }
        }

        internal void FillStatus(ServiceStatus status)
        {
            lock (_gate)
            {
                status.ObservedCount = _metrics.ObservedCount;
                status.BlockedCount = _metrics.BlockedCount;
                status.FailedCount = _metrics.FailedCount;
                status.LogGeneration = _generation;
                status.LogRetentionRevision = _retentionRevision;
                status.LogLastId = _store.LastId;
            }
        }

        internal LogPage ReadPage(LogQuery query)
        {
            lock (_gate)
            {
                var rows = query.AfterId.HasValue
                    ? _store.QueryAfter(query.AfterId.Value, query.Max)
                    : _store.Query(query.Max, query.RuleId);
                return new LogPage { Entries = new List<ChangeLogEntry>(rows), LastId = _store.LastId };
            }
        }

        // Read settings and report failures outside the log gate. A timer may
        // already be queued when shutdown disposes its handle.
        internal void Maintain(Func<AppSettings> load, Action<string> trace)
        {
            int request;
            lock (_gate)
            {
                if (_disposed) return;
                request = ++_maintenanceRequest;
            }
            try
            {
                var days = load()?.LogRetentionDays ?? 30;
                if (days <= 0) days = 30;
                var now = DateTime.UtcNow;
                var cutoff = days > now.Ticks / TimeSpan.TicksPerDay
                    ? DateTime.SpecifyKind(DateTime.MinValue, DateTimeKind.Utc)
                    : now.AddDays(-days);
                lock (_gate)
                {
                    // A settings save may have increased retention during this read.
                    // Never apply an older, shorter cutoff on top of the new one.
                    if (!_disposed && request == _maintenanceRequest)
                        Trim(cutoff, MaxLogEntries);
                }
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                try { trace?.Invoke("log maintenance: " + ex.Message); }
                catch (Exception error) when (!(error is OutOfMemoryException))
                {
                    // A failed diagnostic must not terminate the timer thread.
                }
            }
        }

        public int Maintenance(DateTime cutoffUtc, int maxKeep)
        {
            lock (_gate)
            {
                if (_disposed) return 0;
                _maintenanceRequest++;
                return Trim(cutoffUtc, maxKeep);
            }
        }

        private int Trim(DateTime cutoffUtc, int maxKeep)
        {
            var removed = _store.Maintenance(cutoffUtc, maxKeep);
            if (removed > 0) _retentionRevision++;
            return removed;
        }

        public long LastId => _store.LastId;
        public IReadOnlyList<ChangeLogEntry> Query(int max, Guid? ruleId) => _store.Query(max, ruleId);
        public IReadOnlyList<ChangeLogEntry> QueryAfter(long afterId, int max) => _store.QueryAfter(afterId, max);
        public void Flush() => _store.Flush();

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed) return;
                _disposed = true;
                _store.Appended -= OnStored;
                _store.Flush();
            }
        }
    }
}
