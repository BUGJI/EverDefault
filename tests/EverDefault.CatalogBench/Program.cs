using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Reflection;
using System.Runtime.CompilerServices;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Service.Hosting;

namespace EverDefault.CatalogBench
{
    // Only RuleCatalog.Rebuild is timed. The fixture never starts a host or executes rules.
    internal static class Program
    {
        private const int Size = 490;
        private const int Rounds = 5;
        private const int Tail = 128;
        private const int Variants = 7;
        private const int AllPairs = Size * (Size - 1) / 2;
        private const int RepeatedPairs = AllPairs - Size * (Size / Variants - 1) / 2;
        private const BindingFlags Members = BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic;
        private static readonly FieldInfo Reports = typeof(RuleCatalogSnapshot).GetField("_reports", Members);
        private static readonly PropertyInfo ConflictCount = typeof(RuleCatalogSnapshot).GetProperty("ConflictCount", Members);

        private static void Main(string[] args)
        {
            Console.WriteLine("# core_mvid=" + typeof(RuleBase).Module.ModuleVersionId);
            Console.WriteLine("# service_mvid=" + typeof(RuleCatalog).Module.ModuleVersionId);
            Console.WriteLine("# process_bits=" + (IntPtr.Size * 8));
            Console.WriteLine("# Retained deltas estimate live managed heap changes after full GC and include runtime noise.");
            Console.WriteLine("scenario,rules,rounds,verified_pairs,verified_conflicting_ids,verified_tail,median_rebuild_ms," +
                "median_thread_allocated_bytes,median_retained_delta_bytes,min_retained_delta_bytes,max_retained_delta_bytes");
            if (args.Length == 1 && args[0] == "--large")
            {
                // Never attempt 50 million materialized pairs on a baseline.
                if (ConflictCount == null) throw new InvalidOperationException("Compact index required.");
                MeasureLarge(false);
                MeasureLarge(true);
                return;
            }
            Measure("custom-distinct", Inputs(Size), AllPairs);
            Measure("custom-same", Inputs(1), 0);
            Measure("custom-repeated", Inputs(Variants), RepeatedPairs);
            Measure("custom-separate-keys", Inputs(Size, separateKeys: true), 0);
            Measure("app-distinct", Inputs(Size, apps: true), AllPairs);
        }

        private static void MeasureLarge(bool apps)
        {
            var small = Inputs(Size, apps: apps);
            Sample(small, AllPairs, out _, out _, out _);
            Sample(small, AllPairs, out _, out long allocated, out _);
            if (allocated > 2 * 1024 * 1024)
                throw new InvalidOperationException("Small run allocated too much for the large case.");
            const int count = 10000;
            Measure(apps ? "app-large" : "custom-large", Inputs(count, apps: apps, count: count),
                count * (count - 1) / 2);
        }

        private static RuleBase[] Inputs(int variants, bool separateKeys = false, bool apps = false, int count = Size)
        {
            var rules = new RuleBase[count];
            var stamp = new DateTime(2025, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            const string key = @"HKCU\Software\EverDefault.Tests\CatalogBench";
            for (int i = 0; i < count; i++)
            {
                var suffix = i.ToString("D3", CultureInfo.InvariantCulture);
                RuleBase rule;
                if (apps)
                    rule = new DefaultAppRule
                    {
                        Extensions = new List<string> { ".catalogbench" },
                        ProgId = "Example.Catalog." + suffix
                    };
                else
                    rule = new CustomRegistryRule
                    {
                        KeyPatterns = new List<string> { separateKeys ? key + "\\" + suffix : key },
                        ValueName = "Theme", MatchType = ValueMatchType.Exact, ExpectedKind = "String",
                        ExpectedData = (i % variants).ToString(CultureInfo.InvariantCulture),
                        OnMismatch = RuleAction.LogOnly
                    };
                rule.Id = new Guid(i + 1, 0, 0, new byte[8]);
                rule.Name = "Example " + suffix;
                rule.CreatedUtc = rule.UpdatedUtc = stamp;
                rule.Enabled = true;
                rule.Mode = RuleMode.Manual;
                rule.Action = RuleAction.LogOnly;
                rules[i] = rule;
            }
            return rules;
        }

        private static void Measure(string name, RuleBase[] rules, int pairs)
        {
            var times = new double[Rounds];
            var allocated = new long[Rounds];
            var retained = new long[Rounds];
            Sample(rules, pairs, out _, out _, out _);
            for (int round = 0; round < Rounds; round++)
                Sample(rules, pairs, out times[round], out allocated[round], out retained[round]);

            Array.Sort(times);
            Array.Sort(allocated);
            Array.Sort(retained);
            const int middle = Rounds / 2;
            Console.WriteLine(string.Format(CultureInfo.InvariantCulture, "{0},{1},{2},{3},{4},{5},{6:F5},{7},{8},{9},{10}",
                name, rules.Length, Rounds, pairs, pairs == 0 ? 0 : rules.Length, Math.Min(Tail, pairs), times[middle],
                allocated[middle], retained[middle], retained[0], retained[Rounds - 1]));
        }

        // Isolate each sample's roots so a previous snapshot cannot survive into the next baseline.
        [MethodImpl(MethodImplOptions.NoInlining)]
        private static void Sample(RuleBase[] rules, int pairs, out double ms, out long allocated, out long retained)
        {
            var catalog = new RuleCatalog();
            var baseline = LiveBytes();
            var startBytes = GC.GetAllocatedBytesForCurrentThread();
            var start = Stopwatch.GetTimestamp();
            var snapshot = catalog.Rebuild(rules);
            var stop = Stopwatch.GetTimestamp();
            allocated = GC.GetAllocatedBytesForCurrentThread() - startBytes;
            ms = (stop - start) * 1000.0 / Stopwatch.Frequency;
            retained = LiveBytes() - baseline;

            if (!ReferenceEquals(catalog.Current, snapshot) || snapshot.RuleCount != rules.Length)
                throw new InvalidOperationException("Unexpected published snapshot or rule count.");
            VerifyReports(snapshot, rules, pairs);

            // In these fixtures either every ID conflicts or none do. Verify the public
            // list and the per-ID lookup independently, including the zero-conflict cases.
            var actual = new HashSet<Guid>(snapshot.Conflicting);
            bool affected = pairs != 0;
            if (actual.Count != (affected ? rules.Length : 0) || actual.Count != snapshot.Conflicting.Count)
                throw new InvalidOperationException("Wrong number of unique conflicting IDs.");
            foreach (var rule in rules)
                if (actual.Contains(rule.Id) != affected || snapshot.IsConflicting(rule.Id) != affected)
                    throw new InvalidOperationException("Wrong conflict membership for " + rule.Id);

            GC.KeepAlive(snapshot);
            GC.KeepAlive(catalog);
            GC.KeepAlive(rules);
        }

        private static long LiveBytes()
        {
            GC.Collect();
            GC.WaitForPendingFinalizers();
            GC.Collect();
            return GC.GetTotalMemory(false);
        }

        // ConflictReports deep-copies every pair. Both representations expose the
        // stored list. Read a bounded tail, including any lazy details, after sampling.
        private static void VerifyReports(RuleCatalogSnapshot snapshot, RuleBase[] rules, int pairs)
        {
            var reports = Reports?.GetValue(snapshot) as IReadOnlyList<ConflictReport>;
            if (reports == null || reports.Count != pairs ||
                (ConflictCount != null && Convert.ToInt64(ConflictCount.GetValue(snapshot, null)) != pairs))
                throw new InvalidOperationException("Unexpected conflict count or unreadable _reports.");

            // For one shared target, pairs are ordered by input row, then partner.
            // Enumerate backwards independently and exclude equal custom outcomes.
            int next = pairs;
            int stop = pairs - Math.Min(Tail, pairs);
            for (int i = rules.Length - 2; i >= 0 && next > stop; i--)
            for (int j = rules.Length - 1; j > i && next > stop; j--)
            {
                if (rules[i] is CustomRegistryRule first && rules[j] is CustomRegistryRule second &&
                    first.ExpectedData == second.ExpectedData)
                    continue;
                var report = reports[--next];
                if (report?.First?.Id != rules[i].Id || report.Second?.Id != rules[j].Id ||
                    string.IsNullOrWhiteSpace(report.Description))
                    throw new InvalidOperationException("Incorrect conflict details at pair " + next);
            }
            if (next != stop) throw new InvalidOperationException("Incomplete conflict tail.");
        }
    }
}
