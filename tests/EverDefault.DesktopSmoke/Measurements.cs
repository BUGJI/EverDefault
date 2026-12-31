using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Windows.Controls;
using EverDefault.App;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;

namespace EverDefault.DesktopSmoke
{
    // Opt in with --measure. Use only the same fake host and in-memory controls
    // as the smoke checks. No service, production data, or wall-clock assertions.
    internal static partial class Program
    {
        private static CustomRegistryRule Example(int index) => new CustomRegistryRule
        {
            Name = "Demo " + index,
            Enabled = true,
            Action = RuleAction.LogOnly,
            OnMismatch = RuleAction.LogOnly,
            ValueName = "Theme",
            ExpectedData = "color-" + index % 4,
            KeyPatterns = new List<string> { @"HKCU\Software\Example\Sample" + index }
        };

        private static void RunMeasurements(Host host)
        {
            var detector = new RuleConflictDetector();
            var custom = Enumerable.Range(0, 1600).Select(Example).ToList();
            Measure("1,600 distinct literal paths", 1, 0, () => detector.Detect(custom).Count);

            var apps = Enumerable.Range(0, 320).Select(i => new DefaultAppRule
            {
                Name = "Demo " + i, Enabled = true, ProgId = "Example.A", ProtocolProgId = "Example.P",
                Extensions = new List<string> { "png", ".jpg", ".bmp", ".webp" },
                Protocols = new List<string> { "http", "https" }
            }).ToList();
            Measure("320 matching app choices", 1, 0, () => detector.Detect(apps).Count);
            apps[0].ProgId = "Example.B";
            Measure("320 choices, one disagrees", 1, 319, () => detector.Detect(apps).Count);

            var snapshot = Online();
            snapshot.NewSession = false;
            snapshot.Rules.AddRange(Enumerable.Range(0, 5000).Select(i => new RuleRow(Example(i))));
            var protection = new ProtectionPage(host);
            protection.ApplySnapshot(snapshot);
            Layout(protection);
            var items = (ListBox)protection.FindName("ProtectionList");
            Measure("5,000 unchanged protection items", 25, 5000, () =>
            {
                protection.ApplySnapshot(snapshot);
                return items.Items.Count;
            });

            var page = new RuleModulePage(host, RuleModule.CustomRegistry);
            page.ApplySnapshot(snapshot);
            Layout(page);
            var search = (TextBox)page.FindName("SearchBox");
            var list = (ListBox)page.FindName("RulesList");
            var queries = new[] { "Demo 1", "Demo 15", "Demo 150", "Demo 15", "" };
            Measure("5,000 rows, five search edits + layout", 1, 1111 + 111 + 11 + 111 + 5000, () =>
            {
                int count = 0;
                foreach (var query in queries)
                {
                    search.Text = query;
                    Layout(page);
                    count += list.Items.Count;
                }
                return count;
            });
        }

        private static void Measure(string name, int iterations, int expected, Func<int> run)
        {
            const int rounds = 5;
            var elapsed = new double[rounds];
            var bytes = new long[rounds];
            if (run() != expected) throw new InvalidOperationException(name + " failed warm-up");
            for (int round = 0; round < rounds; round++)
            {
                GC.Collect();
                GC.WaitForPendingFinalizers();
                GC.Collect();
                var timer = new Stopwatch();
                long start = GC.GetAllocatedBytesForCurrentThread();
                timer.Start();
                for (int i = 0; i < iterations; i++)
                    if (run() != expected) throw new InvalidOperationException(name + " changed results");
                timer.Stop();
                bytes[round] = (GC.GetAllocatedBytesForCurrentThread() - start) / iterations;
                elapsed[round] = timer.Elapsed.TotalMilliseconds / iterations;
            }
            Array.Sort(elapsed);
            Array.Sort(bytes);
            Console.WriteLine("{0} | median {1:F4} ms | {2} B allocated on this thread | result {3}",
                name, elapsed[rounds / 2], bytes[rounds / 2], expected);
        }
    }
}
