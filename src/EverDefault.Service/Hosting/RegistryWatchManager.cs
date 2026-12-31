using System;
using System.Collections.Generic;
using System.Linq;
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
        // REG_NOTIFY_CHANGE_LAST_SET (0x4) | REG_NOTIFY_CHANGE_NAME (0x1)
        private const int DefaultNotifyFilter = 0x00000004 | 0x00000001;

        internal delegate RegistryWatcher WatcherFactory(RegistryHiveRoot root, string subKeyPath);

        private readonly object _lifecycleSync = new object();
        private readonly object _sync = new object();
        private readonly List<Registration> _registrations = new List<Registration>();
        private readonly List<WatchDiagnostic> _diagnostics = new List<WatchDiagnostic>();
        private readonly Action<RuleBase, IRuleModuleHandler> _onChanged;
        private readonly Action<string> _trace;
        private readonly WatcherFactory _factory;
        private WatchDispatch _dispatch;
        private long _generation;
        private DateTime? _lastAssociationSignalUtc;
        private bool _disposed;

        public RegistryWatchManager(
            Action<RuleBase, IRuleModuleHandler> onChanged,
            Action<string> trace)
            : this(onChanged, trace, null)
        {
        }

        internal RegistryWatchManager(
            Action<RuleBase, IRuleModuleHandler> onChanged,
            Action<string> trace,
            WatcherFactory factory)
        {
            _onChanged = onChanged;
            _trace = trace;
            _factory = factory ?? DefaultCreateWatcher;
        }

        public int ActiveCount
        {
            get
            {
                lock (_sync)
                    return _registrations.Count;
            }
        }

        internal DateTime? LastAssociationSignalUtc
        {
            get { lock (_sync) return _lastAssociationSignalUtc; }
        }

        // Never attribute a change on a shared ancestor to the requested target.
        // Do not publish paths, values or account identifiers in the status response.
        private void NoteAssociationSignal(long generation)
        {
            lock (_sync)
            {
                if (generation == Interlocked.Read(ref _generation))
                    _lastAssociationSignalUtc = DateTime.UtcNow;
            }
        }

        /// <summary>
        /// Snapshot of this generation's targets, including failures and ancestor
        /// fallbacks. Stopping the manager clears the current snapshot.
        /// </summary>
        public IReadOnlyList<WatchDiagnostic> Diagnostics
        {
            get
            {
                lock (_sync)
                    return _diagnostics.ConvertAll(item => new WatchDiagnostic
                    {
                        RequestedPath = item.RequestedPath,
                        EffectivePath = item.EffectivePath,
                        Mode = item.Mode,
                        Reason = item.Reason,
                        FailureKind = item.FailureKind,
                        Win32Error = item.Win32Error
                    }).AsReadOnly();
            }
        }

        public void Rebuild(IEnumerable<WatchPlan> plans)
        {
            lock (_lifecycleSync)
            {
                if (_disposed) return;
                var generation = Interlocked.Increment(ref _generation);
                var old = DetachRegistrations();
                DisposeRegistrations(old);

                // A trace subscriber can synchronously stop or rebuild the manager.
                // Do not replace a newer generation after returning from a callback.
                if (Interlocked.Read(ref _generation) != generation) return;
                var dispatch = new WatchDispatch((rule, handler) =>
                {
                    if (Interlocked.Read(ref _generation) == generation)
                        _onChanged?.Invoke(rule, handler);
                }, _trace);
                _dispatch = dispatch;
                foreach (var plan in plans ?? new List<WatchPlan>())
                {
                    if (Interlocked.Read(ref _generation) != generation) break;
                    if (plan != null && plan.Rule != null && plan.Target != null)
                        StartWatcher(plan, generation, dispatch);
                }
            }
        }

        public void StopAll()
        {
            lock (_lifecycleSync)
            {
                Interlocked.Increment(ref _generation);
                var old = DetachRegistrations();
                DisposeRegistrations(old);
            }
        }

        private List<Registration> DetachRegistrations()
        {
            _dispatch?.Dispose();
            _dispatch = null;
            lock (_sync)
            {
                var copy = _registrations.ToList();
                _registrations.Clear();
                _lastAssociationSignalUtc = null;
                _diagnostics.Clear();
                return copy;
            }
        }

        private void DisposeRegistrations(List<Registration> registrations)
        {
            foreach (var registration in registrations)
                DisposeRegistration(registration);
        }

        private void DisposeRegistration(Registration registration)
        {
            try { registration.Watcher.Dispose(); }
            catch (Exception ex)
            {
                Raise("watcher teardown for '" + registration.RequestedPath + "': " + ex.Message);
            }
        }

        private void StartWatcher(WatchPlan plan, long generation, WatchDispatch dispatch)
        {
            RegPath path;
            try
            {
                path = RegPath.Parse(plan.Target.KeyPath);
            }
            catch (Exception ex)
            {
                RecordFailure(plan.Target.KeyPath, null, "invalid-watch-path", 0, ex.Message, generation);
                return;
            }

            var requestedSubKey = path.SubKey ?? string.Empty;
            var subKey = requestedSubKey;
            RegistryWatcher watcher = null;

            // If the exact key does not exist yet, walk up to the nearest existing ancestor so
            // that creating the key later still triggers the rule. Only a genuine missing-key
            // failure may fall back; access denied and other errors are registration failures.
            while (watcher == null)
            {
                if (Interlocked.Read(ref _generation) != generation) return;
                try
                {
                    watcher = _factory(path.Hive, subKey);
                    if (watcher == null)
                        throw new InvalidOperationException("Watcher factory returned no watcher.");
                }
                catch (RegistryWatchException ex)
                {
                    if (ex.Kind != RegistryWatchFailureKind.KeyNotFound)
                    {
                        RecordFailure(
                            plan.Target.KeyPath,
                            string.IsNullOrEmpty(subKey) ? null : FullPath(path.Hive, subKey),
                            ex.Kind.ToString(),
                            ex.Win32Error,
                            ex.Message,
                            generation);
                        return;
                    }

                    var slash = subKey.LastIndexOf('\\');
                    if (slash < 0)
                    {
                        RecordFailure(
                            plan.Target.KeyPath,
                            null,
                            ex.Kind.ToString(),
                            ex.Win32Error,
                            "no existing ancestor: " + ex.Message,
                            generation);
                        return;
                    }

                    subKey = subKey.Substring(0, slash);
                }
                catch (Exception ex)
                {
                    RecordFailure(
                        plan.Target.KeyPath,
                        string.IsNullOrEmpty(subKey) ? null : FullPath(path.Hive, subKey),
                        RegistryWatchFailureKind.Other.ToString(),
                        0,
                        ex.Message,
                        generation);
                    return;
                }
            }

            var exact = string.Equals(subKey, requestedSubKey, StringComparison.OrdinalIgnoreCase);
            var effectivePath = FullPath(path.Hive, subKey);
            var diagnostic = new WatchDiagnostic
            {
                RequestedPath = plan.Target.KeyPath,
                EffectivePath = effectivePath,
                Mode = exact ? WatchMode.Exact : WatchMode.AncestorFallback,
                Reason = exact ? "key-found" : "target-missing-nearest-existing-ancestor"
            };

            var registration = new Registration
            {
                Watcher = watcher,
                RequestedPath = plan.Target.KeyPath,
                EffectivePath = effectivePath
            };

            try
            {
                var signal = dispatch.For(plan.Rule, plan.Handler, plan.Target.KeyPath);
                bool exactAssociation = exact && plan.Rule is DefaultAppRule;
                watcher.Changed += (sender, args) =>
                {
                    if (exactAssociation) NoteAssociationSignal(generation);
                    signal();
                };
                watcher.Error += (sender, args) => OnWatcherError(registration, args?.Error, generation);
                watcher.Start();
            }
            catch (Exception ex)
            {
                DisposeRegistration(registration);
                RecordFailure(plan.Target.KeyPath, effectivePath, "start-failed", 0, ex.Message, generation);
                return;
            }

            if (Interlocked.Read(ref _generation) != generation)
            {
                DisposeRegistration(registration);
                return;
            }
            lock (_sync)
            {
                _registrations.Add(registration);
                _diagnostics.Add(diagnostic);
            }

            if (!exact)
                Raise(diagnostic.ToString());
        }

        private void OnWatcherError(Registration registration, RegistryWatchException error, long generation)
        {
            if (error == null)
                return;

            RecordFailure(
                registration.RequestedPath,
                registration.EffectivePath,
                error.Kind.ToString(),
                error.Win32Error,
                error.Message,
                generation);
        }

        private void RecordFailure(
            string requestedPath,
            string effectivePath,
            string failureKind,
            int win32Error,
            string reason,
            long generation)
        {
            var diagnostic = new WatchDiagnostic
            {
                RequestedPath = requestedPath,
                EffectivePath = effectivePath,
                Mode = WatchMode.Failed,
                FailureKind = failureKind,
                Win32Error = win32Error,
                Reason = reason
            };

            lock (_sync)
            {
                if (Interlocked.Read(ref _generation) != generation)
                    return;
                _diagnostics.Add(diagnostic);
            }

            Raise("watch registration failed for '" + requestedPath + "' ("
                  + failureKind + (win32Error != 0 ? ", Win32 " + win32Error : string.Empty)
                  + "): " + reason);
        }

        private void Raise(string message)
        {
            try { _trace?.Invoke(message); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                // Diagnostic observers must not interrupt registration or teardown.
            }
        }

        private static string FullPath(RegistryHiveRoot root, string subKey)
        {
            return RegPath.HiveName(root)
                   + (string.IsNullOrEmpty(subKey) ? string.Empty : "\\" + subKey);
        }

        private static RegistryWatcher DefaultCreateWatcher(RegistryHiveRoot root, string subKeyPath)
        {
            using (var hive = OpenHive(root))
            {
                if (hive == null)
                {
                    throw new RegistryWatchException(
                        RegistryWatchFailureKind.Other,
                        FullPath(root, subKeyPath),
                        0,
                        "failed to open registry hive: " + RegPath.HiveName(root));
                }

                return new RegistryWatcher(hive, subKeyPath, DefaultNotifyFilter);
            }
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
            lock (_lifecycleSync)
            {
                if (_disposed)
                    return;

                _disposed = true;
                Interlocked.Increment(ref _generation);
                var old = DetachRegistrations();
                DisposeRegistrations(old);
            }
        }

        private sealed class Registration
        {
            public RegistryWatcher Watcher;
            public string RequestedPath;
            public string EffectivePath;
        }
    }
}
