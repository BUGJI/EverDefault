using System;
using System.Drawing;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using WinForms = System.Windows.Forms;

namespace EverDefault.App.Tray
{
    public enum TrayProtectionState
    {
        Unavailable,
        Disabled,
        Paused,
        Active,
        DisabledAndPaused,
        Idle
    }

    internal static class TrayFeedback
    {
        internal static TrayProtectionState State(HomeFeedback feedback)
        {
            if (feedback?.Connected != true) return TrayProtectionState.Unavailable;
            if (!feedback.MonitoringEnabled)
                return feedback.Paused ? TrayProtectionState.DisabledAndPaused : TrayProtectionState.Disabled;
            if (feedback.Paused) return TrayProtectionState.Paused;
            return feedback.Automatic ? TrayProtectionState.Active : TrayProtectionState.Idle;
        }

        internal static string Label(TrayProtectionState state)
        {
            switch (state)
            {
                case TrayProtectionState.Unavailable: return "等待连接后台";
                case TrayProtectionState.DisabledAndPaused: return "取消暂停（保护仍关闭）";
                case TrayProtectionState.Disabled: return "开启保护";
                case TrayProtectionState.Paused: return "结束全局暂停";
                default: return "暂停保护 1 小时";
            }
        }
    }

    /// <summary>Tray icon with balloons for blocked changes and a pause shortcut.</summary>
    public sealed class TrayIconHost : IDisposable
    {
        private readonly WinForms.NotifyIcon _icon;
        private readonly WinForms.ContextMenuStrip _menu;
        private readonly Window _window;
        private readonly Action _shutdown;
        private readonly Action _togglePause;
        private readonly Action<int> _pauseFor;
        private readonly Func<Task<bool>> _canExit;
        private readonly Action<Guid?> _notificationActivated;
        private readonly Action _openActivity;
        private readonly Action _openSettings;
        private readonly WinForms.ToolStripMenuItem _pauseItem;
        private readonly WinForms.ToolStripMenuItem _durationMenu;

        private bool _shutdownRequested;
        private bool _exitPending;
        private bool _disposed;
        private Guid? _lastRuleId;
        private bool? _closeToTray;

        public TrayIconHost(
            Window window,
            Action shutdown,
            Action togglePause,
            Action<Guid?> notificationActivated,
            Action openActivity = null,
            Action openSettings = null,
            Action<int> pauseFor = null,
            Func<Task<bool>> canExit = null)
        {
            _window = window;
            _shutdown = shutdown;
            _togglePause = togglePause;
            _notificationActivated = notificationActivated;
            _openActivity = openActivity;
            _openSettings = openSettings;
            _pauseFor = pauseFor;
            _canExit = canExit;

            _icon = new WinForms.NotifyIcon
            {
                Icon = LoadAppIcon(),
                Visible = true,
                Text = "EverDefault - 正在连接后台…"
            };

            _menu = new WinForms.ContextMenuStrip();
            _menu.Items.Add("打开", null, (s, e) => ShowWindow());

            _pauseItem = new WinForms.ToolStripMenuItem("暂停保护 1 小时");
            _pauseItem.Click += (s, e) =>
            {
                var handler = _togglePause;
                if (handler != null)
                    handler();
            };
            _menu.Items.Add(_pauseItem);

            _durationMenu = new WinForms.ToolStripMenuItem("暂停时长");
            _durationMenu.DropDownItems.Add("15 分钟", null, (s, e) => InvokePauseFor(15));
            _durationMenu.DropDownItems.Add("1 小时", null, (s, e) => InvokePauseFor(60));
            _durationMenu.DropDownItems.Add("8 小时", null, (s, e) => InvokePauseFor(480));
            _menu.Items.Add(_durationMenu);
            SetState("正在连接后台…", TrayProtectionState.Unavailable);

            _menu.Items.Add("查看活动", null, (s, e) =>
            {
                ShowWindow();
                var handler = _openActivity;
                if (handler != null)
                    handler();
            });
            _menu.Items.Add("设置", null, (s, e) =>
            {
                ShowWindow();
                var handler = _openSettings;
                if (handler != null)
                    handler();
            });

            _menu.Items.Add(new WinForms.ToolStripSeparator());
            _menu.Items.Add("退出", null, (s, e) => Exit());

            _icon.ContextMenuStrip = _menu;
            _icon.DoubleClick += (s, e) => ShowWindow();
            _icon.BalloonTipClicked += (s, e) =>
            {
                ShowWindow();
                var handler = _notificationActivated;
                if (handler != null)
                    handler(_lastRuleId);
            };

            _window.Closing += (s, e) =>
            {
                if (_shutdownRequested)
                    return;

                e.Cancel = true;
                if (_exitPending) return;

                var behavior = _closeToTray ?? LoadCloseBehavior();
                if (behavior == null)
                {
                    var dialog = new CloseBehaviorDialog
                    {
                        Owner = _window.IsVisible ? _window : null
                    };
                    if (dialog.ShowDialog() != true || !dialog.HideToTray.HasValue)
                        return;

                    behavior = dialog.HideToTray;
                    if (dialog.RememberChoice)
                        CloseToTray = behavior.Value;
                }

                if (behavior.Value)
                {
                    _window.Hide();
                    return;
                }

                Exit();
            };

            SetDarkTheme(ThemeManager.IsDarkEffective);
        }

        /// <summary>Lets Windows shut the app down without showing the close prompt.</summary>
        public void AllowShutdown()
        {
            _shutdownRequested = true;
        }

        /// <summary>
        /// True to hide the main window to the tray when it is closed, false to exit the app.
        /// Defaults to hiding when the user has not chosen yet (the first close asks).
        /// </summary>
        public bool CloseToTray
        {
            get
            {
                if (_closeToTray.HasValue)
                    return _closeToTray.Value;
                return LoadCloseBehavior() ?? true;
            }
            set
            {
                _closeToTray = value;
                SaveCloseBehavior(value);
            }
        }

        public void SetState(string text, TrayProtectionState state)
        {
            var tooltip = string.IsNullOrWhiteSpace(text) ? "EverDefault" : "EverDefault - " + text;
            if (tooltip.Length > 63)
                tooltip = tooltip.Substring(0, char.IsHighSurrogate(tooltip[62]) ? 62 : 63);
            if (_icon.Text != tooltip)
                _icon.Text = tooltip;

            _pauseItem.Enabled = state != TrayProtectionState.Unavailable;
            _durationMenu.Enabled = state == TrayProtectionState.Active ||
                state == TrayProtectionState.Idle || state == TrayProtectionState.Paused;
            _pauseItem.Text = TrayFeedback.Label(state);
        }

        public void SetDarkTheme(bool dark)
        {
            _menu.Renderer = new WinForms.ToolStripProfessionalRenderer(new TrayColorTable(dark));
            var background = dark ? Color.FromArgb(43, 43, 43) : Color.White;
            var foreground = dark ? Color.FromArgb(240, 240, 240) : Color.FromArgb(26, 26, 26);
            _menu.BackColor = background;
            _menu.ForeColor = foreground;
            ApplyMenuForeColor(_menu.Items, foreground);
            _menu.Invalidate();
        }

        public void ShowNotification(string title, string text, Guid? ruleId, bool failure)
        {
            _lastRuleId = ruleId;

            _icon.BalloonTipTitle = title;
            _icon.BalloonTipText = text;
            _icon.BalloonTipIcon = failure
                ? WinForms.ToolTipIcon.Warning
                : WinForms.ToolTipIcon.Info;
            _icon.ShowBalloonTip(6000);
        }

        private static void ApplyMenuForeColor(WinForms.ToolStripItemCollection items, Color foreground)
        {
            foreach (WinForms.ToolStripItem item in items)
            {
                item.ForeColor = foreground;
                var menuItem = item as WinForms.ToolStripMenuItem;
                if (menuItem != null && menuItem.DropDownItems.Count > 0)
                    ApplyMenuForeColor(menuItem.DropDownItems, foreground);
            }
        }

        private static string CloseBehaviorPath
        {
            get
            {
                return Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                    "EverDefault",
                    "close-behavior.txt");
            }
        }

        /// <summary>Returns true to hide to tray, false to exit, null when not remembered.</summary>
        private static bool? LoadCloseBehavior()
        {
            try
            {
                if (!File.Exists(CloseBehaviorPath))
                    return null;

                var text = File.ReadAllText(CloseBehaviorPath).Trim();
                if (string.Equals(text, "hide", StringComparison.OrdinalIgnoreCase))
                    return true;
                if (string.Equals(text, "exit", StringComparison.OrdinalIgnoreCase))
                    return false;
            }
            catch (Exception)
            {
                // A broken preference file falls back to asking again.
            }

            return null;
        }

        private static void SaveCloseBehavior(bool hideToTray)
        {
            try
            {
                var directory = Path.GetDirectoryName(CloseBehaviorPath);
                if (!string.IsNullOrEmpty(directory))
                    Directory.CreateDirectory(directory);
                File.WriteAllText(CloseBehaviorPath, hideToTray ? "hide" : "exit");
            }
            catch (Exception)
            {
                // Preference persistence is optional.
            }
        }

        private static Icon LoadAppIcon()
        {
            try
            {
                var uri = new Uri("pack://application:,,,/EverDefault.App;component/Assets/logo.ico");
                var resource = Application.GetResourceStream(uri);
                if (resource != null)
                {
                    using (var stream = resource.Stream)
                    using (var icon = new Icon(stream))
                        return (Icon)icon.Clone();
                }
            }
            catch (Exception)
            {
                // Fall back to a system icon below.
            }

            return (Icon)SystemIcons.Shield.Clone();
        }

        private void ShowWindow()
        {
            _window.Show();
            if (_window.WindowState == WindowState.Minimized)
                _window.WindowState = WindowState.Normal;
            _window.Activate();
        }

        private void InvokePauseFor(int minutes)
        {
            var handler = _pauseFor;
            if (handler != null)
                handler(minutes);
        }

        private async void Exit()
        {
            if (_shutdownRequested || _exitPending)
                return;

            _exitPending = true;
            try
            {
                // Leave Window.Closing before invoking Shutdown, even if no save is pending.
                await Dispatcher.Yield(DispatcherPriority.Background);
                if (_shutdownRequested)
                    return;
                if (_canExit != null && !await _canExit())
                    return;
                if (_shutdownRequested)
                    return;

                _shutdownRequested = true;
                _shutdown?.Invoke();
            }
            finally
            {
                _exitPending = false;
            }
        }

        public void Dispose()
        {
            if (_disposed) return;
            _disposed = true;
            _shutdownRequested = true;
            var icon = _icon.Icon;
            _icon.Visible = false;
            _icon.Dispose();
            icon?.Dispose();
            _menu.Dispose();
        }

        private sealed class TrayColorTable : WinForms.ProfessionalColorTable
        {
            private readonly bool _dark;

            public TrayColorTable(bool dark)
            {
                _dark = dark;
            }

            public override Color MenuBorder
            {
                get { return _dark ? Color.FromArgb(63, 63, 63) : Color.FromArgb(225, 225, 225); }
            }

            public override Color ToolStripDropDownBackground
            {
                get { return _dark ? Color.FromArgb(43, 43, 43) : Color.White; }
            }

            public override Color ImageMarginGradientBegin
            {
                get { return ToolStripDropDownBackground; }
            }

            public override Color ImageMarginGradientMiddle
            {
                get { return ToolStripDropDownBackground; }
            }

            public override Color ImageMarginGradientEnd
            {
                get { return ToolStripDropDownBackground; }
            }

            public override Color MenuItemSelected
            {
                get { return _dark ? Color.FromArgb(56, 56, 56) : Color.FromArgb(226, 226, 226); }
            }

            public override Color MenuItemSelectedGradientBegin
            {
                get { return MenuItemSelected; }
            }

            public override Color MenuItemSelectedGradientEnd
            {
                get { return MenuItemSelected; }
            }

            public override Color MenuItemBorder
            {
                get { return _dark ? Color.FromArgb(76, 158, 232) : Color.FromArgb(45, 125, 210); }
            }

            public override Color SeparatorDark
            {
                get { return _dark ? Color.FromArgb(58, 58, 58) : Color.FromArgb(220, 220, 220); }
            }

            public override Color SeparatorLight
            {
                get { return SeparatorDark; }
            }
        }
    }
}
