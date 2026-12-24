using System;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using EverDefault.App.Tray;
using EverDefault.Core.Model;

namespace EverDefault.App
{
    public partial class App : Application
    {
        private const string MutexName = "EverDefault.App.SingleInstance";
        private const string ActivateEventName = "EverDefault.App.Activate";
        private const int AsfwAny = -1;

        [DllImport("user32.dll")]
        private static extern bool AllowSetForegroundWindow(int processId);

        private TrayIconHost _tray;
        private Mutex _instanceMutex;
        private bool _ownsMutex;
        private EventWaitHandle _activateEvent;
        private volatile bool _activationStop;

        protected override void OnStartup(StartupEventArgs e)
        {
            DispatcherUnhandledException += OnDispatcherUnhandledException;
            AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
            TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

            base.OnStartup(e);
            ShutdownMode = ShutdownMode.OnExplicitShutdown;

            var startHidden = e.Args.Any(
                a => string.Equals(a, "--tray", StringComparison.OrdinalIgnoreCase));

            _instanceMutex = new Mutex(false, MutexName);
            var acquired = false;
            try
            {
                acquired = _instanceMutex.WaitOne(0);
            }
            catch (AbandonedMutexException)
            {
                acquired = true;
            }

            if (!acquired)
            {
                if (!startHidden)
                {
                    // This process was just launched (usually from the Start menu), so it is
                    // allowed to hand foreground rights to the instance that already runs.
                    try
                    {
                        AllowSetForegroundWindow(AsfwAny);
                    }
                    catch (Exception)
                    {
                    }

                    SignalExistingInstance();
                }

                _instanceMutex.Dispose();
                _instanceMutex = null;
                Shutdown();
                return;
            }

            _ownsMutex = true;

            ThemeManager.Initialize();
            ThemeManager.Apply(ThemeMode.System);
            ApplyLegacyIconLabels();

            var window = new MainWindow();
            _tray = new TrayIconHost(
                window,
                Shutdown,
                () => window.Dispatcher.Invoke(new Action(window.TogglePause)),
                id => window.Dispatcher.Invoke(new Action(() => window.OpenRuleById(id))),
                () => window.Dispatcher.Invoke(new Action(() => window.Navigate("activity"))),
                () => window.Dispatcher.Invoke(new Action(() => window.Navigate("settings"))),
                minutes => window.Dispatcher.Invoke(new Action(() => window.PauseFor(minutes))),
                () => (bool)window.Dispatcher.Invoke(new Func<bool>(window.ConfirmExit)));
            window.AttachTray(_tray);

            window.NotificationRequested += message =>
                _tray.ShowNotification(message.Title, message.Text, message.RuleId, message.IsFailure);
            window.ProtectionStateChanged += (text, state) => _tray.SetState(text, state);
            ThemeManager.ThemeChanged += OnThemeChanged;
            SessionEnding += (sender, args) => _tray?.AllowShutdown();

            StartActivationListener(window);

            Task.Run(() => EnsureServiceStarted());

            if (!startHidden)
                window.Show();
        }

        private void OnThemeChanged(bool dark)
        {
            if (_tray != null)
                _tray.SetDarkTheme(dark);
        }

        /// <summary>On Windows 7/8 the MDL2 icon font is missing, so icon-only buttons get text.</summary>
        private void ApplyLegacyIconLabels()
        {
            if (IconFontSupport.IsAvailable)
                return;

            Resources["IconExportContent"] = "导出";
            Resources["IconImportContent"] = "导入";
            Resources["IconRefreshContent"] = "刷新";
            Resources["IconMoreContent"] = "更多";
            Resources["WindowMinimizeContent"] = "最小化";
            Resources["WindowMaximizeContent"] = "最大化";
            Resources["WindowCloseContent"] = "关闭";
        }

        /// <summary>Auto-connects on launch: start the installed service, else a temporary engine.</summary>
        private static void EnsureServiceStarted()
        {
            var client = new EverDefault.Ipc.PipeClient();
            if (client.IsServiceRunning())
                return;

            if (ServiceControl.IsInstalled())
                ServiceControl.TryStartInstalled();
            else
                ServiceControl.StartTemporary();
        }

        /// <summary>
        /// Lets the already-running instance bring its window back itself. Calling Win32
        /// ShowWindow on a WPF window hidden with Window.Hide() leaves it blank because
        /// WPF still treats it as hidden and never renders it.
        /// </summary>
        private void StartActivationListener(MainWindow window)
        {
            try
            {
                _activateEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ActivateEventName);
            }
            catch (Exception)
            {
                _activateEvent = null;
                return;
            }

            var thread = new Thread(() =>
            {
                while (true)
                {
                    try
                    {
                        if (!_activateEvent.WaitOne())
                            break;
                    }
                    catch (Exception)
                    {
                        break;
                    }

                    if (_activationStop)
                        break;

                    try
                    {
                        window.Dispatcher.BeginInvoke(new Action(() =>
                        {
                            if (!_activationStop)
                                window.ShowFromTray();
                        }));
                    }
                    catch (Exception)
                    {
                        break;
                    }
                }
            })
            {
                IsBackground = true,
                Name = "EverDefault activation listener"
            };
            thread.Start();
        }

        /// <summary>Asks the running instance to show and activate its main window.</summary>
        private static void SignalExistingInstance()
        {
            try
            {
                using (var activateEvent = EventWaitHandle.OpenExisting(ActivateEventName))
                    activateEvent.Set();
            }
            catch (Exception)
            {
                // The other instance may still be starting up or shutting down.
            }
        }

        protected override void OnExit(ExitEventArgs e)
        {
            _activationStop = true;
            var activateEvent = _activateEvent;
            _activateEvent = null;
            if (activateEvent != null)
            {
                try
                {
                    activateEvent.Set();
                }
                catch (Exception)
                {
                }
            }

            ThemeManager.ThemeChanged -= OnThemeChanged;
            _tray?.Dispose();

            if (_instanceMutex != null)
            {
                try
                {
                    if (_ownsMutex)
                        _instanceMutex.ReleaseMutex();
                }
                catch (ApplicationException)
                {
                    // The mutex was already released.
                }

                _instanceMutex.Dispose();
                _instanceMutex = null;
            }

            if (activateEvent != null)
                activateEvent.Dispose();

            base.OnExit(e);
        }

        /// <summary>Catches exceptions escaping async void handlers and other UI-thread work.</summary>
        private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
        {
            e.Handled = true;
            ReportUnhandled(e.Exception);
        }

        private static void OnUnobservedTaskException(object sender, UnobservedTaskExceptionEventArgs e)
        {
            e.SetObserved();
            ReportUnhandled(e.Exception);
        }

        private static void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
        {
            ReportUnhandled(e.ExceptionObject as Exception);
        }

        private static void ReportUnhandled(Exception exception)
        {
            try
            {
                System.Diagnostics.Trace.WriteLine("[EverDefault] unhandled: " + exception);
                var dir = System.IO.Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "EverDefault");
                System.IO.Directory.CreateDirectory(dir);
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(dir, "app-error.log"),
                    DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss") + Environment.NewLine
                    + exception + Environment.NewLine + Environment.NewLine);
            }
            catch (Exception)
            {
            }

            var message = exception == null ? "未知错误" : exception.Message;
            MessageBox.Show(
                "EverDefault 遇到未处理的错误：\n\n" + message,
                "EverDefault", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }
}
