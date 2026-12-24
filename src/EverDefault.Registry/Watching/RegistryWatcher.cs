using System;
using System.Security;
using System.Security.AccessControl;
using System.Threading;
using EverDefault.Registry.Native;
using Microsoft.Win32;
using Microsoft.Win32.SafeHandles;

namespace EverDefault.Registry.Watching
{
    /// <summary>
    /// Event-driven registry watcher built on RegNotifyChangeKeyValue.
    /// No polling: the OS signals a manual-reset event when the watched key (or its
    /// subtree) changes. The API does not report *what* changed, so callers must
    /// re-read the key and diff against their baseline after every notification.
    /// </summary>
    public sealed class RegistryWatcher : IDisposable
    {
        internal delegate int NotifyChangeKey(
            SafeRegistryHandle key, bool watchSubtree, int notifyFilter, IntPtr changeEvent, bool asynchronous);

        private const int ErrorSuccess = 0;
        private const int ErrorFileNotFound = 2;
        private const int ErrorPathNotFound = 3;
        private const int ErrorAccessDenied = 5;
        private const int ErrorInvalidHandle = 6;
        private const int ErrorKeyDeleted = 1018;

        private readonly object _sync = new object();
        private readonly RegistryKey _root;
        private readonly string _displayPath;
        private readonly ManualResetEvent _cancel = new ManualResetEvent(false);
        private readonly NotifyChangeKey _notify;
        private readonly TimeSpan _joinTimeout;

        private Thread _thread;
        private int _started;
        private int _running;
        private int _cleaned;

        public event EventHandler Changed;

        /// <summary>Raised when the native notification registration fails after start.</summary>
        public event EventHandler<RegistryWatchErrorEventArgs> Error;

        public RegistryWatcher(RegistryKey hive, string subKeyPath, int notifyFilter)
            : this(OpenKey(hive, subKeyPath), subKeyPath, notifyFilter,
                NativeMethods.RegNotifyChangeKeyValue, TimeSpan.FromSeconds(2))
        {
        }

        public RegistryWatcher(RegistryKey hive, string subKeyPath)
            : this(
                hive,
                subKeyPath,
                NativeMethods.REG_NOTIFY_CHANGE_LAST_SET | NativeMethods.REG_NOTIFY_CHANGE_NAME)
        {
        }

        internal RegistryWatcher(
            RegistryKey rootKey,
            string displayPath,
            int notifyFilter,
            NotifyChangeKey notify,
            TimeSpan joinTimeout)
        {
            if (rootKey == null) throw new ArgumentNullException(nameof(rootKey));
            if (notify == null) throw new ArgumentNullException(nameof(notify));

            _root = rootKey;
            _displayPath = displayPath ?? string.Empty;
            NotifyFilter = notifyFilter;
            _notify = notify;
            _joinTimeout = joinTimeout < TimeSpan.Zero ? TimeSpan.Zero : joinTimeout;
        }

        public int NotifyFilter { get; private set; }

        public string DisplayPath
        {
            get { return _displayPath; }
        }

        internal bool IsCleanedUp
        {
            get { return Volatile.Read(ref _cleaned) != 0; }
        }

        internal bool WorkerAlive
        {
            get
            {
                var thread = _thread;
                return thread != null && thread.IsAlive;
            }
        }

        public void Start()
        {
            lock (_sync)
            {
                if (Volatile.Read(ref _cleaned) != 0)
                    throw new ObjectDisposedException(nameof(RegistryWatcher));

                if (Interlocked.CompareExchange(ref _started, 1, 0) != 0)
                    return;

                Volatile.Write(ref _running, 1);
                _thread = new Thread(Loop)
                {
                    IsBackground = true,
                    Name = "RegWatch:" + _displayPath
                };
                _thread.Start();
            }
        }

        private void Loop()
        {
            try
            {
                using (var changeEvent = new ManualResetEvent(false))
                {
                    var handles = new WaitHandle[] { changeEvent, _cancel };

                    while (Volatile.Read(ref _running) != 0)
                    {
                        changeEvent.Reset();

                        int rc = _notify(
                            _root.Handle,
                            true,
                            NotifyFilter,
                            changeEvent.SafeWaitHandle.DangerousGetHandle(),
                            true);

                        if (Volatile.Read(ref _running) == 0)
                            break;

                        if (rc != ErrorSuccess)
                        {
                            var failure = MapNotificationFailure(rc, _displayPath);
                            RaiseError(failure);

                            // Key deleted/disabled, access revoked or invalid handle are terminal
                            // for this watch registration; do not spin or broaden silently.
                            if (failure.Kind == RegistryWatchFailureKind.KeyNotFound
                                || failure.Kind == RegistryWatchFailureKind.AccessDenied
                                || failure.Kind == RegistryWatchFailureKind.InvalidHandle)
                            {
                                break;
                            }

                            int retry = WaitHandle.WaitAny(handles, 1000);
                            if (retry == 1)
                                break;
                            continue;
                        }

                        int signaled = WaitHandle.WaitAny(handles);
                        if (signaled == 1)
                            break;

                        OnChanged();
                    }
                }
            }
            catch (ObjectDisposedException)
            {
                // Dispose raced with a native call; cleanup below is idempotent.
            }
            catch (Exception ex)
            {
                RaiseError(new RegistryWatchException(
                    RegistryWatchFailureKind.Other,
                    _displayPath,
                    0,
                    "registry watch loop failed for '" + _displayPath + "': " + ex.Message,
                    ex));
            }
            finally
            {
                Cleanup();
            }
        }

        private void OnChanged()
        {
            var handler = Changed;
            if (handler != null)
                handler(this, EventArgs.Empty);
        }

        private void RaiseError(RegistryWatchException failure)
        {
            var handler = Error;
            if (handler != null)
            {
                try
                {
                    handler(this, new RegistryWatchErrorEventArgs(failure));
                }
                catch (Exception)
                {
                    // Error subscribers must never take down the watcher thread.
                }
            }
        }

        /// <summary>
        /// Stops the worker and releases native resources only after the worker has exited.
        /// If the worker does not exit within the bounded timeout, it keeps ownership and
        /// releases the resources itself when it finally exits.
        /// </summary>
        public void Dispose()
        {
            Thread thread;
            lock (_sync)
            {
                if (Interlocked.Exchange(ref _running, 0) == 0 && Volatile.Read(ref _started) == 0)
                {
                    // Never started: safe to release immediately.
                    Cleanup();
                    return;
                }

                thread = _thread;
                if (Volatile.Read(ref _cleaned) == 0)
                {
                    try
                    {
                        _cancel.Set();
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                }
            }

            if (thread == null)
            {
                Cleanup();
                return;
            }

            if (thread == Thread.CurrentThread)
                return;

            try
            {
                if (thread.Join(_joinTimeout))
                    Cleanup();
                // On timeout do not close _root or dispose _cancel: the worker still owns them
                // and will run Cleanup in its finally block when it exits.
            }
            catch (ThreadStateException)
            {
                Cleanup();
            }
        }

        private void Cleanup()
        {
            if (Interlocked.Exchange(ref _cleaned, 1) != 0)
                return;

            try
            {
                _root.Close();
            }
            catch (Exception)
            {
            }

            try
            {
                _cancel.Dispose();
            }
            catch (Exception)
            {
            }
        }

        private static RegistryKey OpenKey(RegistryKey hive, string subKeyPath)
        {
            if (hive == null) throw new ArgumentNullException(nameof(hive));

            try
            {
                var key = hive.OpenSubKey(
                    subKeyPath,
                    RegistryKeyPermissionCheck.ReadSubTree,
                    RegistryRights.Notify | RegistryRights.ReadKey);

                if (key == null)
                {
                    throw new RegistryWatchException(
                        RegistryWatchFailureKind.KeyNotFound,
                        subKeyPath,
                        ErrorFileNotFound,
                        "Registry key not found: " + subKeyPath);
                }

                return key;
            }
            catch (RegistryWatchException)
            {
                throw;
            }
            catch (UnauthorizedAccessException ex)
            {
                throw new RegistryWatchException(
                    RegistryWatchFailureKind.AccessDenied,
                    subKeyPath,
                    ErrorAccessDenied,
                    "Access denied opening registry key: " + subKeyPath,
                    ex);
            }
            catch (SecurityException ex)
            {
                throw new RegistryWatchException(
                    RegistryWatchFailureKind.AccessDenied,
                    subKeyPath,
                    ErrorAccessDenied,
                    "Access denied opening registry key: " + subKeyPath,
                    ex);
            }
            catch (ObjectDisposedException ex)
            {
                throw new RegistryWatchException(
                    RegistryWatchFailureKind.InvalidHandle,
                    subKeyPath,
                    ErrorInvalidHandle,
                    "Invalid registry handle opening key: " + subKeyPath,
                    ex);
            }
            catch (Exception ex)
            {
                throw new RegistryWatchException(
                    RegistryWatchFailureKind.Other,
                    subKeyPath,
                    0,
                    "Failed to open registry key '" + subKeyPath + "': " + ex.Message,
                    ex);
            }
        }

        private static RegistryWatchException MapNotificationFailure(int errorCode, string path)
        {
            switch (errorCode)
            {
                case ErrorFileNotFound:
                case ErrorPathNotFound:
                case ErrorKeyDeleted:
                    return new RegistryWatchException(
                        RegistryWatchFailureKind.KeyNotFound,
                        path,
                        errorCode,
                        "Watched registry key no longer exists: " + path + " (Win32 " + errorCode + ")");
                case ErrorAccessDenied:
                    return new RegistryWatchException(
                        RegistryWatchFailureKind.AccessDenied,
                        path,
                        errorCode,
                        "Access denied while watching registry key: " + path + " (Win32 " + errorCode + ")");
                case ErrorInvalidHandle:
                    return new RegistryWatchException(
                        RegistryWatchFailureKind.InvalidHandle,
                        path,
                        errorCode,
                        "Invalid registry handle while watching key: " + path + " (Win32 " + errorCode + ")");
                default:
                    return new RegistryWatchException(
                        RegistryWatchFailureKind.NotificationFailed,
                        path,
                        errorCode,
                        "RegNotifyChangeKeyValue failed for '" + path + "' (Win32 " + errorCode + ")");
            }
        }
    }

    public sealed class RegistryWatchErrorEventArgs : EventArgs
    {
        public RegistryWatchErrorEventArgs(RegistryWatchException error)
        {
            Error = error;
        }

        public RegistryWatchException Error { get; private set; }
    }
}
