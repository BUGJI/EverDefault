using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.Linq;
using System.Threading;
using EverDefault.Core.Model;
using EverDefault.Core.Os;
using EverDefault.Persistence;
using EverDefault.Registry.Access;
using EverDefault.Registry.Watching;
using EverDefault.Service.Hosting;
using EverDefault.Service.Modules;
using Microsoft.Win32;
using Xunit;
using Xunit.Abstractions;

namespace EverDefault.Tests
{
    // Real Windows round trip on a disposable GitHub-hosted machine only.
    // Never use a real application preference or create a system service.
    public sealed class WindowsWatchLatencyTests
    {
        private const string Name = "Theme";
        private const string Desired = "mint";
        private readonly ITestOutputHelper _output;
        public WindowsWatchLatencyTests(ITestOutputHelper output) { _output = output; }

        public sealed class HostedWindowsFactAttribute : FactAttribute
        {
            public HostedWindowsFactAttribute()
            {
                if (Environment.GetEnvironmentVariable("EVERDEFAULT_HOSTED_WATCH_TEST") != "1" ||
                    Environment.GetEnvironmentVariable("GITHUB_ACTIONS") != "true" ||
                    Environment.GetEnvironmentVariable("RUNNER_OS") != "Windows" ||
                    Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT") != "github-hosted")
                    Skip = "Reserved for a disposable GitHub-hosted Windows runner.";
            }
        }

        private sealed class Sample
        {
            public long Start, Notice, Dispatch, Restored, Logged;
            public int Writes;
            public static double Ms(long start, long end) => 1000.0 * (end - start) / Stopwatch.Frequency;
        }

        // Delegate to the production implementation but constrain it to one private
        // key and one harmless string, recording completion of the actual write.
        private sealed class Preference : IRegistryAccess
        {
            private readonly RegistryAccess _inner = new RegistryAccess();
            internal readonly string Path;
            internal volatile Sample Current;
            internal Preference(string path) { Path = path; }

            private void Check(string key)
            {
                if (key != Path) throw new InvalidOperationException("Unexpected test key");
            }

            public void WriteValue(string key, string name, string kind, string value)
            {
                Check(key);
                if (name != Name || kind != "String" || value != Desired)
                    throw new InvalidOperationException("Unexpected preference write");
                _inner.WriteValue(key, name, kind, value);
                var sample = Current;
                if (sample == null) return;
                Interlocked.CompareExchange(ref sample.Restored, Stopwatch.GetTimestamp(), 0);
                Interlocked.Increment(ref sample.Writes);
            }
            public RegistryValueData ReadValue(string key, string name)
            {
                Check(key);
                if (name != Name) throw new InvalidOperationException("Unexpected preference read");
                return _inner.ReadValue(key, name);
            }
            public IReadOnlyList<RegistryValueData> EnumerateValues(string key)
            {
                Check(key);
                return _inner.EnumerateValues(key);
            }
            public bool KeyExists(string key) { Check(key); return _inner.KeyExists(key); }
            public void EnsureKey(string key) => throw new NotSupportedException();
            public void DeleteValue(string key, string name) => throw new NotSupportedException();
            public void DeleteKey(string key, bool recursive) => throw new NotSupportedException();
            public IReadOnlyList<string> EnumerateSubKeys(string key, bool recursive) => throw new NotSupportedException();
        }

        [HostedWindowsFact]
        public void NotificationDispatchRestoreAndLog()
        {
            string relative = @"Software\EverDefault.Tests\" + Guid.NewGuid().ToString("N");
            using (var hive = RegistryKey.OpenBaseKey(RegistryHive.CurrentUser, RegistryView.Registry64))
            using (var temp = new TempDirectory())
            {
                using (var previous = hive.OpenSubKey(relative)) Assert.Null(previous);
                try
                {
                    using (var key = hive.CreateSubKey(relative))
                    {
                        key.SetValue(Name, Desired);
                        key.SetValue("Neighbour", "untouched");
                        Run(hive, key, relative, temp);
                    }
                }
                finally { hive.DeleteSubKey(relative, false); }
                using (var removed = hive.OpenSubKey(relative)) Assert.Null(removed);
            }
        }

        private void Run(RegistryKey hive, RegistryKey key, string relative, TempDirectory temp)
        {
            var prefs = new Preference(@"HKEY_CURRENT_USER\" + relative);
            var log = new JsonChangeLogStore(temp.File("changes.jsonl"));
            var settings = new JsonSettingsStore(temp.File("settings.json"));
            settings.Save(new AppSettings { MonitoringEnabled = true });
            var context = new ModuleContext
            {
                Registry = prefs, Baselines = new JsonBaselineStore(temp.File("baseline.json")),
                Log = log, GetSettings = settings.Load, Os = new OsInfo()
            };
            var handler = new CustomRegistryHandler(context);
            var catalog = new RuleCatalog();
            var source = catalog.Rebuild(new[] { new CustomRegistryRule
            {
                KeyPatterns = { prefs.Path }, ValueName = Name, MatchType = ValueMatchType.AnyChange,
                Action = RuleAction.Restore, OnMismatch = RuleAction.Restore, Enabled = true
            } });
            var rule = Assert.Single(source.Rules);
            handler.CaptureBaseline(rule);
            var execution = new RuleExecutionService(settings, catalog,
                new Dictionary<RuleModule, IRuleModuleHandler> { { handler.Module, handler } }, context.Os, null);
            execution.PublishAutomaticPlan(source, new[] { rule });
            using (var ready = new ManualResetEventSlim())
            using (var completed = new ManualResetEventSlim())
            using (var manager = new RegistryWatchManager((r, h) =>
            {
                var s = prefs.Current;
                if (s != null) Interlocked.CompareExchange(ref s.Dispatch, Stopwatch.GetTimestamp(), 0);
                execution.RunAutomatic(r, h, ChangeOrigin.Watcher);
                ready.Set();
            }, null, (root, path) =>
            {
                if (root != RegistryHiveRoot.CurrentUser || path != relative)
                    throw new InvalidOperationException("Unexpected watcher path");
                var native = new RegistryWatcher(hive, path);
                native.Changed += (sender, args) =>
                {
                    var s = prefs.Current;
                    if (s != null) Interlocked.CompareExchange(ref s.Notice, Stopwatch.GetTimestamp(), 0);
                };
                return native;
            }))
            {
                log.Appended += entry =>
                {
                    var s = prefs.Current;
                    if (s != null) Interlocked.CompareExchange(ref s.Logged, Stopwatch.GetTimestamp(), 0);
                    completed.Set();
                };
                try
                {
                    manager.Rebuild(new[] { new WatchPlan
                    {
                        Rule = rule, Handler = handler, Target = Assert.Single(handler.GetWatchTargets(rule))
                    } });
                    Assert.Equal(WatchMode.Exact, Assert.Single(manager.Diagnostics).Mode);
                    // Start returns before native subscription. Warm up via an unrelated
                    // value. Never retry the actual changes being measured.
                    for (int i = 0; i < 4 && !ready.IsSet; i++)
                    {
                        key.SetValue("Ready", i);
                        ready.Wait(1400);
                    }
                    Assert.True(ready.IsSet);
                    Assert.Equal(0, log.Count);

                    var singles = new List<Sample>();
                    for (int i = 0; i < 12; i++)
                    {
                        Thread.Sleep(650); // let self-notifications settle, outside timing
                        int count = log.Count;
                        completed.Reset();
                        var s = new Sample();
                        prefs.Current = s;
                        s.Start = Stopwatch.GetTimestamp();
                        if (i == 10) key.DeleteValue(Name);
                        else if (i == 11)
                        {
                            for (int j = 0; j < 20; j++) key.SetValue(Name, "burst-" + j);
                        }
                        else key.SetValue(Name, "edit-" + i);
                        Assert.True(completed.Wait(5000), "No log after one external preference change");
                        Assert.Equal(Desired, key.GetValue(Name));
                        Assert.Equal("untouched", key.GetValue("Neighbour"));
                        Assert.Equal(count + 1, log.Count);
                        var entry = Assert.Single(log.Query(1));
                        Assert.Equal("restored", entry.Result);
                        Assert.Equal(ChangeOrigin.Watcher, entry.Origin);
                        Assert.Equal(1, s.Writes);
                        Assert.True(s.Start <= s.Notice && s.Notice <= s.Dispatch &&
                                    s.Dispatch <= s.Restored && s.Restored <= s.Logged);
                        if (i < 10) singles.Add(s);
                        _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                            "WATCH {0} notice={1:F3} wait={2:F3} apply={3:F3} log={4:F3} total={5:F3} ms",
                            i < 10 ? "single" : i == 10 ? "delete" : "burst20",
                            Sample.Ms(s.Start, s.Notice), Sample.Ms(s.Notice, s.Dispatch),
                            Sample.Ms(s.Dispatch, s.Restored), Sample.Ms(s.Restored, s.Logged),
                            Sample.Ms(s.Start, s.Restored)));
                        prefs.Current = null;
                    }
                    Thread.Sleep(650);
                    Assert.Equal(12, log.Count);
                    Assert.Equal(Desired, key.GetValue(Name));
                    Assert.Equal(WatchMode.Exact, Assert.Single(manager.Diagnostics).Mode);
                    var times = singles.Select(s => Sample.Ms(s.Start, s.Restored)).OrderBy(t => t).ToList();
                    _output.WriteLine(string.Format(CultureInfo.InvariantCulture,
                        "WATCH completed=12 single-n=10 median={0:F3} min={1:F3} max={2:F3} ms",
                        (times[4] + times[5]) / 2, times[0], times[9]));
                }
                finally
                {
                    execution.StopAutomatic();
                    manager.StopAll();
                    log.Flush();
                }
            }
            Assert.Equal(12, new JsonChangeLogStore(temp.File("changes.jsonl")).Count);
        }
    }
}
