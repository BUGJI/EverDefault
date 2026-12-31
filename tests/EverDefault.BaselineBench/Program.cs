using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Persistence;
using Newtonsoft.Json;

namespace EverDefault.BaselineBench
{
    // Build in Release. To compare another checkout, rebuild with
    // -p:BaselineSourceRoot=<absolute checkout path> and check the printed module ID.
    internal static class Program
    {
        private sealed class Timing
        {
            internal double EditMs;
            internal double TotalMs;
        }

        private static void Main()
        {
            var root = Path.Combine(Path.GetTempPath(), "EverDefault.BaselineBench-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                Console.WriteLine("Persistence module ID: " + typeof(JsonBaselineStore).Module.ModuleVersionId);
                Run(root, 256, 1, warmup: true);
                Console.WriteLine("scenario,rules,rounds,edit_median_ms,total_median_ms,verified_rows_per_round");
                foreach (int count in new[] { 1000, 5000, 10000 }) Run(root, count, 3);
            }
            finally { Directory.Delete(root, true); }
        }

        private static BaselineRecord[][] Inputs(int count, string prefix)
        {
            return Enumerable.Range(1, count).Select(i => new[]
            {
                new BaselineRecord
                {
                    RuleId = new Guid(i, 0, 0, new byte[8]),
                    KeyPath = "synthetic/" + i, ValueName = "sample", Exists = true,
                    ValueKind = "String", Data = prefix + i,
                    CapturedUtc = new DateTime(2024, 1, 1, 0, 0, 0, DateTimeKind.Utc)
                }
            }).ToArray();
        }

        private static void Run(string root, int count, int rounds, bool warmup = false)
        {
            var first = Inputs(count, "first-");
            var updated = Inputs(count, "updated-");
            var insert = new Timing[rounds];
            var replace = new Timing[rounds];
            for (int i = 0; i < rounds; i++)
            {
                var path = Path.Combine(root, count + "-" + i + ".json");
                var store = new JsonBaselineStore(path);
                insert[i] = Measure(store, path, first);
                replace[i] = Measure(store, path, updated);
                File.Delete(path);
            }
            if (warmup) return;
            Report("insert", count, insert);
            Report("replace", count, replace);
        }

        private static Timing Measure(JsonBaselineStore store, string path, BaselineRecord[][] inputs)
        {
            var watch = Stopwatch.StartNew();
            store.BeginBatch();
            var opened = watch.Elapsed;
            foreach (var rows in inputs) store.ReplaceForRule(rows[0].RuleId, rows);
            var editMs = (watch.Elapsed - opened).TotalMilliseconds;
            store.EndBatch();
            watch.Stop();

            // Outside the timer, independently check the complete file after each commit.
            var saved = JsonConvert.DeserializeObject<BaselineRecord[]>(File.ReadAllText(path));
            if (saved == null || saved.Length != inputs.Length) throw new InvalidDataException("Incorrect row count.");
            for (int i = 0; i < saved.Length; i++)
            {
                var expected = inputs[i][0];
                var row = saved[i];
                if (row == null || row.RuleId != expected.RuleId || row.Data != expected.Data ||
                    row.KeyPath != expected.KeyPath || row.ValueName != expected.ValueName ||
                    row.ValueKind != expected.ValueKind || row.Exists != expected.Exists ||
                    row.KeyLastWriteTimeUtc != expected.KeyLastWriteTimeUtc || row.CapturedUtc != expected.CapturedUtc)
                    throw new InvalidDataException("Unexpected row at position " + i);
            }
            return new Timing { EditMs = editMs, TotalMs = watch.Elapsed.TotalMilliseconds };
        }

        private static void Report(string scenario, int count, Timing[] timings)
        {
            int middle = timings.Length / 2;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3:F3},{4:F3},{1}",
                scenario, count, timings.Length, timings.OrderBy(t => t.EditMs).ElementAt(middle).EditMs,
                timings.OrderBy(t => t.TotalMs).ElementAt(middle).TotalMs));
        }
    }
}
