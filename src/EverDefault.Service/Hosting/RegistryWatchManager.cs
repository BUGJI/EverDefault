using System;
using System.Collections.Generic;
using System.Threading;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Registry.Access;
using EverDefault.Registry.Watching;
using EverDefault.Service.Modules;
using Win32 = Microsoft.Win32;

namespace EverDefault.Service.Hosting
{
    public sealed class WatchPlan
    {
        public RuleBase Rule { get; set; }

        public IRuleModuleHandler Handler { get; set; }

        public WatchRegistration Target { get; set; }
    }

    /// <summary>
    /// Owns registry watcher lifetimes. Rebuilds replace all watchers atomically and
    /// invalidate callbacks queued against the previous generation.
    /// </summary>
    public sealed class RegistryWatchManager : IDisposable
    {
        private readonly object _sync = new object();
        private readonly List<Registration> _registrations = new List<Registration>();
        private readonly Action<RuleBase, IRuleModuleHandler> _onChanged;
        private readonly Action<string> _trace;
        private long _generation;
        private bool _disposed;

        public RegistryWatchManager(
            Action<RuleBase, IRuleModuleHandler> onChanged,
            Action<string> trace)
        {
            _onChanged = onChanged;
            _trace = trace;
        }

        public int ActiveCount
        {
            get
            {
                lock (_sync)
                    return _registrations.Count;
            }
        }

        public void Rebuild(IEnumerable<WatchPlan> plans)
        {
            lock (_sync)
            {
                StopAllLocked();
                if (_disposed)
                    return;

                var generation = Interlocked.Increment(ref _generation);
                foreach (var plan in plans ?? new List<WatchPlan>())
                {
                    if (plan != null && plan.Rule != null && plan.Target != null)
                        StartWatcher(plan, generation);
                }
            }
        }

        public void StopAll()
        {
            lock (_sync)
                StopAllLocked();
        }

        private void StopAllLocked()
        {
            Interlocked.Increment(ref _generation);
            foreach (var registration in _registrations)
            {
                try
                {
                    registration.Watcher.Dispose();
                }
                catch
                {
                    // watcher teardown is best-effort
                }
            }

            _registrations.Clear();
        }

        private void StartWatcher(WatchPlan plan, long generation)
        {
            RegPath path;
            try
            {
                path = RegPath.Parse(plan.Target.KeyPath);
            }
            catch (Exception ex)
            {
                Raise("invalid watch path '" + plan.Target.KeyPath + "': " + ex.Message);
                return;
            }

            var subKey = path.SubKey;
            RegistryWatcher watcher = null;

            // If the exact key does not exist yet, walk up to the nearest existing ancestor so
            // that creating the key later still triggers the rule.
            while (watcher == null)
            {
                using (var hive = OpenHive(path.Hive))
                {
                    if (hive == null)
                        return;

                    try
                    {
                        watcher = new RegistryWatcher(hive, subKey);
                    }
                    catch (Exception)
                    {
                        watcher = null;
                    }
                }

                if (watcher != null)
                    break;

                var slash = subKey.LastIndexOf('\\');
                if (slash < 0)
                {
                    Raise("cannot watch '" + plan.Target.KeyPath + "': no existing ancestor");
                    return;
                }

                subKey = subKey.Substring(0, slash);
            }

            if (!string.Equals(subKey, path.SubKey, StringComparison.OrdinalIgnoreCase))
                Raise("watching closest existing ancestor: " + subKey + " (for " + plan.Target.KeyPath + ")");

            var registration = new Registration
            {
                Rule = plan.Rule,
                Handler = plan.Handler,
                Watcher = watcher
            };

            watcher.Changed += (sender, args) => OnWatcherChanged(registration, generation);
            watcher.Start();
            _registrations.Add(registration);
        }

        private void OnWatcherChanged(Registration registration, long generation)
        {
            if (Interlocked.CompareExchange(ref registration.Pending, 1, 0) != 0)
                return;

            ThreadPool.QueueUserWorkItem(_ =>
            {
                Thread.Sleep(500); // debounce
                Interlocked.Exchange(ref registration.Pending, 0);

                if (Interlocked.Read(ref _generation) != generation)
                    return; // watcher was replaced while this callback was queued

                var handler = _onChanged;
                if (handler != null)
                    handler(registration.Rule, registration.Handler);
            });
        }

        private void Raise(string message)
        {
            var handler = _trace;
            if (handler != null)
                handler(message);
        }

        private static Win32.RegistryKey OpenHive(RegistryHiveRoot root)
        {
            var view = Win32.RegistryView.Registry64;
            switch (root)
            {
                case RegistryHiveRoot.CurrentUser:
                    return Win32.RegistryKey.OpenBaseKey(Win32.RegistryHive.CurrentUser, view);
                case RegistryHiveRoot.LocalMachine:
                    return Win32.RegistryKey.OpenBaseKey(Win32.RegistryHive.LocalMachine, view);
                case RegistryHiveRoot.Users:
                    return Win32.RegistryKey.OpenBaseKey(Win32.RegistryHive.Users, view);
                case RegistryHiveRoot.ClassesRoot:
                    return Win32.RegistryKey.OpenBaseKey(Win32.RegistryHive.ClassesRoot, view);
                case RegistryHiveRoot.CurrentConfig:
                    return Win32.RegistryKey.OpenBaseKey(Win32.RegistryHive.CurrentConfig, view);
                default:
                    return null;
            }
        }

        public void Dispose()
        {
            lock (_sync)
            {
                _disposed = true;
                StopAllLocked();
            }
        }

        private sealed class Registration
        {
            public RuleBase Rule;
            public IRuleModuleHandler Handler;
            public RegistryWatcher Watcher;
            public int Pending;
        }
    }
}
