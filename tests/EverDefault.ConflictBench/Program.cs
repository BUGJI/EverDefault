using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;

namespace EverDefault.ConflictBench
{
    // Compare Release builds with -p:ConflictSourceRoot=<absolute checkout path>.
    // All targets are inert strings. Both versions must produce the same ordered
    // pairs on these workloads. Semantic changes are tested separately in xUnit.
    internal static class Program
    {
        private static void Main()
        {
            Console.WriteLine("Core module ID " + typeof(RuleConflictDetector).Module.ModuleVersionId);
            Measure("warmup", 32, 4, 1);
            Console.WriteLine("scenario,rules,wildcards,rounds,median_ms,verified_pairs_per_round");
            Measure("mixed", 512, 8, 3);
            Measure("disjoint-patterns", 384, 1, 3);
            Measure("large-sparse", 10000, 2500, 3);
            Measure("large-literals", 10000, 0, 3);
        }

        private static void Measure(string scenario, int count, int stride, int rounds)
        {
            var detector = new RuleConflictDetector();
            var rows = new CustomRegistryRule[count];
            for (int i = 0; i < count; i++)
            {
                bool pattern = stride > 0 && i % stride == 0;
                bool matched = stride > 1 && i % stride == 1;
                int folder = matched ? i - 1 : i;
                var prefix = @"HKCU\Software\Example\P" + folder.ToString("D5", CultureInfo.InvariantCulture);
                rows[i] = new CustomRegistryRule
                {
                    ValueName = "Theme", Action = RuleAction.LogOnly, Mode = RuleMode.Manual,
                    ExpectedData = i % 2 == 0 ? "A" : "B",
                    KeyPatterns = new List<string> { prefix + (pattern ? @"\Profile?\*" : @"\Profile1\Theme") }
                };
            }

            int patterns = stride == 0 ? 0 : count / stride;
            int expected = stride > 1 ? patterns : 0;
            var elapsed = new double[rounds];
            for (int i = 0; i < rounds; i++)
            {
                var timer = Stopwatch.StartNew();
                var reports = detector.Detect(rows);
                timer.Stop();
                elapsed[i] = timer.Elapsed.TotalMilliseconds;
                if (reports.Count != expected)
                    throw new InvalidOperationException("Unexpected conflict count in " + scenario);
                for (int j = 0; j < expected; j++)
                    if (reports[j].First != rows[j * stride] || reports[j].Second != rows[j * stride + 1])
                        throw new InvalidOperationException("Unexpected conflict pair in " + scenario);
            }
            if (scenario == "warmup") return;
            Array.Sort(elapsed);
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3},{4:F4},{5}",
                scenario, count, patterns, rounds, elapsed[rounds / 2], expected));
        }
    }
}
