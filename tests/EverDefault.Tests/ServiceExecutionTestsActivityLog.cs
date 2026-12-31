using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using EverDefault.Core.Model;
using EverDefault.Core.Storage;
using EverDefault.Ipc;
using EverDefault.Service.Hosting;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class ServiceExecutionTestsActivityLog
    {
        [Fact]
        public async Task ClearCannotSplitTheStoredRowFromItsCounter()
        {
            var store = new Store();
            using (var log = new ServiceActivityLog(store))
            using (var gap = new Gap())
            {
                store.BeforeNotification = gap.Pause;
                var append = Task.Run(() => log.Append(Row("logged")));
                var clear = gap.Compete(log.Clear);
                await Task.WhenAll(append, clear);

                var cleared = Status(log);
                Assert.Equal(1, cleared.LogGeneration);
                Assert.Equal(0, cleared.LogLastId);
                Assert.Equal(0, cleared.ObservedCount);
                store.BeforeNotification = null;
                log.Append(Row("failed"));
                var next = Status(log);
                Assert.Equal(1, next.LogLastId);
                Assert.Equal(1, next.FailedCount);
                Assert.Equal(0, next.ObservedCount);
            }
        }

        [Fact]
        public async Task PageAndCursorCannotStraddleAnAppend()
        {
            var store = new Store();
            using (var log = new ServiceActivityLog(store))
            using (var gap = new Gap())
            {
                log.Append(Row("logged"));
                store.AfterQuery = gap.Pause;
                var read = Task.Run(() => log.ReadPage(new LogQuery { AfterId = 0 }));
                var append = gap.Compete(() => log.Append(Row("restored")));
                var page = await read;
                await append;

                Assert.Equal(1, Assert.Single(page.Entries).Id);
                Assert.Equal(1, page.LastId);
                Assert.Equal(2, Status(log).LogLastId);
                Assert.Equal(1, Status(log).BlockedCount);
            }
        }

        [Fact]
        public void FilteredAndCappedPagesReportTheStoreCursor()
        {
            using (var log = new ServiceActivityLog(new Store()))
            {
                var first = Row("logged");
                first.RuleId = Guid.NewGuid();
                log.Append(first);
                log.Append(Row("logged"));
                var filtered = log.ReadPage(new LogQuery { RuleId = first.RuleId });
                var capped = log.ReadPage(new LogQuery { AfterId = 0, Max = 1 });
                Assert.Equal(1, Assert.Single(filtered.Entries).Id);
                Assert.Equal(1, Assert.Single(capped.Entries).Id);
                Assert.Equal(2, filtered.LastId);
                Assert.Equal(2, capped.LastId);
            }
        }

        [Fact]
        public void FailedClearPreservesGenerationRowsAndCounters()
        {
            using (var log = new ServiceActivityLog(new Store { FailClear = true }))
            {
                log.Append(Row("failed"));
                Assert.Throws<InvalidOperationException>(log.Clear);
                var status = Status(log);
                Assert.Equal(0, status.LogGeneration);
                Assert.Equal(1, status.LogLastId);
                Assert.Equal(1, status.FailedCount);
            }
        }

        [Fact]
        public async Task NotificationCarriesTheAssignedIdAndDoesNotHoldTheLogGate()
        {
            using (var log = new ServiceActivityLog(new Store()))
            using (var completed = new ManualResetEventSlim())
            {
                Task<ServiceStatus> reader = null;
                var count = 0;
                var input = Row("logged");
                log.Appended += stored =>
                {
                    count++;
                    Assert.NotSame(input, stored);
                    Assert.Equal(input.Id, stored.Id);
                    reader = Task.Run(() =>
                    {
                        var status = Status(log);
                        completed.Set();
                        return status;
                    });
                    Assert.True(completed.Wait(TimeSpan.FromSeconds(10)));
                };
                log.Append(input);
                Assert.Equal(1, count);
                Assert.Equal(1, (await reader).ObservedCount);
            }
        }

        [Fact]
        public void MaintenanceRecoversFromSettingsAndStoreFailuresAndRevisesOnlyAfterRemoval()
        {
            var store = new Store();
            using (var log = new ServiceActivityLog(store))
            {
                var errors = new List<string>();
                log.Maintain(() => throw new InvalidOperationException("settings unavailable"), errors.Add);
                Assert.Empty(store.Cutoffs);
                store.FailMaintenance = true;
                log.Maintain(() => new AppSettings(), errors.Add);
                Assert.Equal(2, errors.Count);
                Assert.Equal(0, Status(log).LogRetentionRevision);
                store.FailMaintenance = false;
                log.Maintain(() => new AppSettings { LogRetentionDays = int.MaxValue }, errors.Add);
                Assert.Equal(DateTime.MinValue, store.Cutoffs.Last());
                Assert.Equal(0, Status(log).LogRetentionRevision);
                log.Append(Row("logged"));
                store.RemoveOldest = true;
                log.Maintain(() => new AppSettings(), errors.Add);
                var status = Status(log);
                Assert.Equal(1, status.LogRetentionRevision);
                Assert.Equal(0, status.LogGeneration);
                Assert.Equal(0, status.LogLastId);
                Assert.Equal(1, status.ObservedCount);
                Assert.Equal(2, errors.Count);
            }
        }

        [Fact]
        public void AStaleTimerCannotShortenRetentionAfterASettingsSave()
        {
            var store = new Store();
            using (var log = new ServiceActivityLog(store))
            {
                var errors = new List<string>();
                log.Maintain(() =>
                {
                    var old = new AppSettings { LogRetentionDays = 1 };
                    // A new settings save finishes before the older read returns.
                    log.Maintain(() => new AppSettings { LogRetentionDays = 365 }, errors.Add);
                    return old;
                }, errors.Add);

                Assert.Empty(errors);
                Assert.True(Assert.Single(store.Cutoffs) < DateTime.UtcNow.AddDays(-300));
            }
        }

        [Fact]
        public void QueuedMaintenanceCannotWriteAfterShutdownOrThrowFromItsDiagnostic()
        {
            var store = new Store();
            var log = new ServiceActivityLog(store);
            log.Maintain(() => throw new InvalidOperationException(), _ => throw new InvalidOperationException());
            log.Maintain(() => { log.Dispose(); return new AppSettings(); }, null);
            var reads = 0;
            log.Maintain(() => { reads++; return new AppSettings(); }, null);
            log.Dispose();
            Assert.Equal(0, reads);
            Assert.Empty(store.Cutoffs);
            Assert.Equal(1, store.Flushes);
        }

        private static ChangeLogEntry Row(string result) => new ChangeLogEntry { Result = result };

        private static ServiceStatus Status(ServiceActivityLog log)
        {
            var status = new ServiceStatus();
            log.FillStatus(status);
            return status;
        }

        // Pause the store between two halves of an operation, then start the
        // competing request. Timeouts only guard against a deadlock in the test.
        private sealed class Gap : IDisposable
        {
            private readonly ManualResetEventSlim _entered = new ManualResetEventSlim();
            private readonly ManualResetEventSlim _release = new ManualResetEventSlim();

            internal void Pause()
            {
                _entered.Set();
                Assert.True(_release.Wait(TimeSpan.FromSeconds(10)));
            }

            internal Task Compete(Action action)
            {
                Assert.True(_entered.Wait(TimeSpan.FromSeconds(10)));
                return Task.Run(() => { _release.Set(); action(); });
            }

            public void Dispose()
            {
                _entered.Dispose();
                _release.Dispose();
            }
        }

        // A memory-only store with the production ordering: persist, assign ID,
        // notify with a copy, then return to the caller.
        private sealed class Store : IChangeLogStore
        {
            private readonly List<ChangeLogEntry> _rows = new List<ChangeLogEntry>();
            internal Action BeforeNotification, AfterQuery;
            internal bool FailClear, FailMaintenance, RemoveOldest;
            internal int Flushes;
            internal readonly List<DateTime> Cutoffs = new List<DateTime>();
            public event Action<ChangeLogEntry> Appended;
            public long LastId => _rows.Count == 0 ? 0 : _rows[_rows.Count - 1].Id;

            public void Append(ChangeLogEntry entry)
            {
                entry.Id = LastId + 1;
                _rows.Add(entry);
                BeforeNotification?.Invoke();
                Appended?.Invoke(new ChangeLogEntry { Id = entry.Id, Result = entry.Result });
            }

            public IReadOnlyList<ChangeLogEntry> Query(int max, Guid? ruleId) =>
                _rows.Where(r => !ruleId.HasValue || r.RuleId == ruleId).Reverse().Take(max).ToArray();

            public IReadOnlyList<ChangeLogEntry> QueryAfter(long afterId, int max)
            {
                var rows = _rows.Where(r => r.Id > afterId).Take(max).ToArray();
                AfterQuery?.Invoke();
                return rows;
            }

            public void Clear()
            {
                if (FailClear) throw new InvalidOperationException("clear failed");
                _rows.Clear();
            }

            public int Maintenance(DateTime cutoffUtc, int maxKeep)
            {
                Cutoffs.Add(cutoffUtc);
                if (FailMaintenance) throw new InvalidOperationException("maintenance failed");
                if (!RemoveOldest) return 0;
                _rows.RemoveAt(0);
                return 1;
            }

            public void Flush() => Flushes++;
        }
    }
}
