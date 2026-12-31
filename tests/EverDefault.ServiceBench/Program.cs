using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Core.Os;
using EverDefault.Core.Storage;
using EverDefault.Persistence;
using EverDefault.Service.Hosting;
using EverDefault.Service.Modules;

namespace EverDefault.ServiceBench
{
    // Run unchanged on both revisions. No EngineHost, external IPC, real watchers
    // or registry handlers. A successful call means the counting handler ran.
    internal static class Program
    {
        private sealed class Settings : ISettingsStore
        {
            private readonly AppSettings _settings = new AppSettings { MonitoringEnabled = true };
            public AppSettings Load() => _settings;
            public void Save(AppSettings settings) => throw new NotSupportedException();
        }

        private sealed class Counter : IRuleModuleHandler
        {
            public int Calls;
            public RuleModule Module => RuleModule.NameSpace;
            public IEnumerable<WatchRegistration> GetWatchTargets(RuleBase rule) => throw new NotSupportedException();
            public void CaptureBaseline(RuleBase rule) => throw new NotSupportedException();

            public RuleRunOutcome Handle(RuleBase rule, ChangeOrigin origin)
            {
                Calls++;
                return RuleRunOutcome.Ok();
            }
        }

        private static void Main()
        {
            var rules = Enumerable.Range(0, 2000).Select(i => new NameSpaceRule
            {
                Name = "Example " + i, Action = RuleAction.LogOnly, Mode = RuleMode.Manual,
                PathPatterns = new List<string> { "Example " + i }
            }).ToList();
            var catalog = new RuleCatalog();
            var handler = new Counter();
            var service = new RuleExecutionService(new Settings(), catalog,
                new Dictionary<RuleModule, IRuleModuleHandler> { { handler.Module, handler } },
                new OsInfo(10, 0, 22621, "Example"), null);
            Measure("Build catalog", 3, rules.Count, () => catalog.Rebuild(rules).RuleCount);
            var ids = rules.Where((r, i) => i % 20 == 19).Select(r => r.Id).ToList();
            Measure("Run last ID", 10, 1, () =>
            {
                handler.Calls = 0;
                var result = service.RunRuleNow(rules[rules.Count - 1].Id);
                return handler.Calls == result.Succeeded ? handler.Calls : -1;
            });
            Measure("Run 100 IDs", 1, ids.Count, () =>
            {
                handler.Calls = 0;
                var result = service.RunRulesNow(ids);
                return handler.Calls == result.Succeeded ? handler.Calls : -1;
            });
            Measure("Run all", 2, rules.Count, () =>
            {
                handler.Calls = 0;
                var result = service.RunAllNow();
                return handler.Calls == result.Succeeded ? handler.Calls : -1;
            });
            MeasureLog(ids);
        }

        private static void MeasureLog(List<Guid> ids)
        {
            var path = Path.GetTempFileName();
            try
            {
                using (var output = new StreamWriter(path))
                {
                    for (var i = 0; i < 10000; i++)
                        output.WriteLine("{\"Id\":" + (i + 1) + ",\"Utc\":\"2025-01-01T00:00:00Z\",\"RuleId\":\"" +
                            ids[i % ids.Count] + "\",\"Result\":\"logged\",\"Message\":\"Example\"}");
                }

                Measure("Read 10000 JSONL rows", 1, 10000, () => new JsonChangeLogStore(path).Count);
                var log = new JsonChangeLogStore(path);
                Measure("Query latest 50 by ID", 100, 50, () => log.Query(50, ids[0]).Count);
                var cutoff = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc);
                Measure("Maintenance, no expiry", 200, 0, () => log.Maintenance(cutoff, 10000));
                MeasureCompaction(path, ids[0]);
            }
            finally { File.Delete(path); }
        }

        private static void MeasureCompaction(string source, Guid id)
        {
            var path = Path.GetTempFileName();
            JsonChangeLogStore log = null;
            var row = new ChangeLogEntry { RuleId = id, Result = "logged", Message = "Example" };
            try
            {
                Measure("Append 1024 rows with compaction", 1, 11024, () =>
                {
                    for (int i = 0; i < 1024; i++) log.Append(row);
                    log.Flush();
                    return checked((int)log.LastId);
                }, () =>
                {
                    File.Copy(source, path, true);
                    log = new JsonChangeLogStore(path);
                    if (log.Count != 10000) throw new InvalidDataException("Incomplete fixture");
                });
                if (new JsonChangeLogStore(path).LastId != 11024)
                    throw new InvalidDataException("Incomplete replay");
            }
            finally
            {
                log?.Flush();
                File.Delete(path);
            }
        }

        private static void Measure(string name, int iterations, int expected, Func<int> run, Action setup = null)
        {
            const int rounds = 5;
            setup?.Invoke();
            if (run() != expected) throw new InvalidOperationException(name);
            var times = new double[rounds];
            var bytes = new long[rounds];
            for (var i = 0; i < rounds; i++)
            {
                setup?.Invoke();
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var timer = new Stopwatch();
                long start = GC.GetAllocatedBytesForCurrentThread();
                timer.Start();
                for (int j = 0; j < iterations; j++)
                    if (run() != expected) throw new InvalidOperationException(name);
                timer.Stop();
                bytes[i] = (GC.GetAllocatedBytesForCurrentThread() - start) / iterations;
                times[i] = timer.Elapsed.TotalMilliseconds / iterations;
            }
            Array.Sort(times);
            Array.Sort(bytes);
            Console.WriteLine("{0} | {1} | {2:F5} ms | {3} B", name, expected, times[rounds / 2], bytes[rounds / 2]);
        }
    }
}
