using System;
using System.Collections.Generic;
using System.Threading.Tasks;

namespace EverDefault.App
{
    // All transitions run on the editor's dispatcher. The underlying scans may
    // not support cancellation, so only their current owner may publish or unlock.
    internal sealed class BasicScanRequest
    {
        private object _owner;
        internal bool Busy => _owner != null;
        internal event Action<bool> BusyChanged;

        internal void Cancel()
        {
            if (!Busy) return;
            _owner = null;
            BusyChanged?.Invoke(false);
        }

        internal async Task RunAsync<T>(Func<Task<T>> start, Action<T> publish, Action<Exception> failed)
        {
            if (Busy) return;
            var owner = _owner = new object();
            try
            {
                BusyChanged?.Invoke(true);
                var result = await start();
                if (_owner == owner) publish(result);
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                if (_owner == owner) failed(ex);
            }
            finally
            {
                if (_owner == owner) Cancel();
            }
        }
    }

    internal sealed class BasicScanState
    {
        internal readonly BasicScanRequest Applications = new BasicScanRequest();
        internal readonly BasicScanRequest Formats = new BasicScanRequest();
        internal readonly BasicScanRequest Namespaces = new BasicScanRequest();
        internal object Context { get; private set; } = new object();

        internal void Reset()
        {
            Context = new object();
            Applications.Cancel();
            Formats.Cancel();
            Namespaces.Cancel();
        }

        // Preserve manual picks made while the shared catalog was loading.
        // Never modify AppScanner's process-wide list or merge apps by display name.
        internal static List<AppInfo> MergeApplications(List<AppInfo> installed, IEnumerable<AppInfo> existing)
        {
            var result = new List<AppInfo>(installed);
            var paths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var app in installed)
                if (!string.IsNullOrWhiteSpace(app.ExePath)) paths.Add(app.ExePath);
            foreach (var app in existing)
                if (string.IsNullOrWhiteSpace(app.ExePath) || paths.Add(app.ExePath)) result.Add(app);
            return result;
        }
    }

    internal sealed class BasicFormatSelection
    {
        internal readonly Dictionary<string, string> Supported =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        internal readonly List<string> Covered = new List<string>();
        internal readonly List<string> Missing = new List<string>();
        internal string Fallback { get; private set; }

        // Both preview and save resolve an application-wide fallback at most once,
        // and only if a selected extension has no explicit mapping.
        internal BasicFormatSelection(IEnumerable<string> extensions, IDictionary<string, string> mappings,
            Func<string> resolveFallback)
        {
            bool checkedFallback = false;
            foreach (var extension in extensions)
            {
                if (!mappings.TryGetValue(extension, out var id) || string.IsNullOrWhiteSpace(id))
                {
                    if (!checkedFallback)
                    {
                        Fallback = resolveFallback();
                        checkedFallback = true;
                    }
                    id = Fallback;
                }
                if (string.IsNullOrWhiteSpace(id)) Missing.Add(extension);
                else
                {
                    Supported[extension] = id;
                    Covered.Add(extension);
                }
            }
        }
    }
}
