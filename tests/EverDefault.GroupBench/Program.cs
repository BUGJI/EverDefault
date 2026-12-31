using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using EverDefault.App;
using EverDefault.App.Services;
using EverDefault.Core.Model;

namespace EverDefault.GroupBench
{
    // Build in Release. Rebuild with -p:GroupSourceRoot=<absolute checkout path>
    // to measure the very same inputs against another version of the app.
    internal static class Program
    {
        private const int Rounds = 3;

        private static void Main()
        {
            Console.WriteLine("App module " + typeof(ProtectionBuilder).Module.ModuleVersionId);
            Console.WriteLine("case,operation,apps,unique_per_app,raw_per_app,iterations,rounds,median_ms,bytes_per_call");
            Run("small", 1, new[] { ".pdf", ".docx", ".xlsx", ".pptx", ".jpg", ".png" }, 1000);
            foreach (var count in new[] { 1000, 5000, 10000 })
                Run("single", 1, Extensions(count), 1);
            Run("many", 100, Extensions(100), 3);
        }

        private static string[] Extensions(int count) =>
            Enumerable.Range(0, count).Select(i => ".sample" + i.ToString("D5", CultureInfo.InvariantCulture)).ToArray();

        private static void Run(string name, int apps, string[] unique, int iterations)
        {
            // Repeats follow the originals so the display must deduplicate across
            // rule boundaries as well as within each 32-target row.
            var files = unique.Concat(unique.Where((_, i) => i % 4 == 0)
                .Select(ext => " " + ext.ToUpperInvariant() + " ")).ToList();
            var links = new List<string> { "http", "https", "mailto", "HTTP" };
            var rows = new List<RuleBase>();
            for (var app = 0; app < apps; app++)
            {
                for (var offset = 0; offset < files.Count; offset += 32)
                {
                    rows.Add(new DefaultAppRule
                    {
                        AppName = "Example " + app, AppPath = null,
                        Extensions = files.GetRange(offset, Math.Min(32, files.Count - offset)),
                        Protocols = links
                    });
                }
            }

            var prefix = string.Join(",", name, "{0}", apps, unique.Length, files.Count, iterations, Rounds);
            var subtitle = "打开 网页链接 和 " + string.Join("、", unique.Take(5)) + " 等 " + unique.Length + " 项";
            Measure(prefix, "BuildItems", iterations, () => ProtectionBuilder.BuildItems(rows),
                items => items.Count == apps && items.All(item => item.Subtitle == subtitle &&
                    item.Rules.Count == rows.Count / apps && !item.HasIcon && item.AppPath == null));
            if (apps != 1) return; // The editor methods each take a single application.

            var protocols = files.Select(ext => ext.Trim().Substring(1) + ":").ToArray();
            var expectedProtocols = unique.Select(ext => ext.Substring(1)).ToArray();
            Measure(prefix, "NormalizeExtensions", iterations,
                () => DefaultAppRuleFactory.NormalizeExtensions(files), result => result.SequenceEqual(unique));
            Measure(prefix, "NormalizeProtocols", iterations,
                () => DefaultAppRuleFactory.NormalizeProtocols(protocols), result => result.SequenceEqual(expectedProtocols));
            var expectedName = unique[0] + " 等 " + (unique.Length + 3) + " 项 → Example";
            Measure(prefix, "RuleNaming", iterations,
                () => RuleNaming.ForDefaultApp(files, null, "Example", links), value => value == expectedName);
        }

        private static void Measure<T>(string prefix, string operation, int iterations, Func<T> run, Func<T, bool> check)
        {
            var times = new double[Rounds];
            var bytes = new long[Rounds];
            var result = run();
            if (!check(result)) throw new InvalidOperationException(operation + " failed warm-up");
            for (var round = 0; round < Rounds; round++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var timer = new Stopwatch();
                var start = GC.GetAllocatedBytesForCurrentThread();
                timer.Start();
                for (var i = 0; i < iterations; i++) result = run();
                timer.Stop();
                bytes[round] = (GC.GetAllocatedBytesForCurrentThread() - start) / iterations;
                times[round] = timer.Elapsed.TotalMilliseconds / iterations;
                if (!check(result)) throw new InvalidOperationException(operation + " changed results");
            }
            Array.Sort(times);
            Array.Sort(bytes);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, prefix + ",{1:F5},{2}",
                operation, times[Rounds / 2], bytes[Rounds / 2]));
        }
    }
}
