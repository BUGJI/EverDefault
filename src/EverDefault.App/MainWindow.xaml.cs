using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using EverDefault.App.Services;
using EverDefault.App.Tray;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App
{
    public partial class MainWindow : Window, IAppHost
    {
        private readonly PipeClient _client = new PipeClient();
        private readonly DispatcherTimer _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        private readonly DispatcherTimer _pauseTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        private readonly Dictionary<string, UIElement> _pages = new Dictionary<string, UIElement>();
        private readonly SettingsPage _settingsPage;
        private readonly ActivityPage _activityPage;
        private readonly ProtectionPage _protectionPage;
        private readonly HomePage _homePage;
        private readonly NotificationCenter _notifications = new NotificationCenter();
        private readonly DateTime _startedUtc = DateTime.UtcNow;
        private readonly StatusPollingService _polling;
        private readonly BackupService _backup;
        private readonly UpdateService _updates;
        private readonly ToastPresenter _toasts;
        private TrayIconHost _tray;

        private bool _refreshing;
        private bool _serviceRunning;
        private bool _settingsLoaded;
        private bool _reloadRequested;
        private bool _onboardingShown;
        private bool _suppressNav;
        private string _currentPageKey = "home";
        private RefreshSnapshot _lastSnapshot;
        private AppSettings _lastSettings;
        private string _guardState = "none";
        private DateTime? _pauseUntilUtc;

        public MainWindow()
        {
            InitializeComponent();
            WindowSizing.Clamp(this);
            WindowPlacement.Restore(this);

            _polling = new StatusPollingService(_client);
            _backup = new BackupService(this, this, () => _timer.Stop(), () => _timer.Start());
            _updates = new UpdateService(this, () => IsVisible, this);
            _toasts = new ToastPresenter(ToastBanner, ToastText, key => TryFindResource(key) as Brush, ToastIcon);

            _homePage = new HomePage(this);
            _protectionPage = new ProtectionPage(this);
            _activityPage = new ActivityPage(this);
            var defaultApp = new RuleModulePage(this, RuleModule.DefaultApp);
            var nameSpace = new RuleModulePage(this, RuleModule.NameSpace);
            var custom = new RuleModulePage(this, RuleModule.CustomRegistry);
            _settingsPage = new SettingsPage(this);
            var about = new AboutPage();

            AddPage("home", _homePage);
            AddPage("protection", _protectionPage);
            AddPage("activity", _activityPage);
            AddPage("rule:DefaultApp", defaultApp);
            AddPage("rule:NameSpace", nameSpace);
            AddPage("rule:CustomRegistry", custom);
            AddPage("settings", _settingsPage);
            AddPage("about", about);

            _notifications.Notify += message =>
            {
                var handler = NotificationRequested;
                if (handler != null)
                    handler(message);
            };

            _timer.Tick += (sender, args) => Refresh();
            _timer.Start();
            _pauseTimer.Tick += (sender, args) => UpdatePauseBannerText();

            IsVisibleChanged += (sender, args) =>
            {
                if (IsVisible)
                    ApplyToCurrentPage(_lastSnapshot);
            };

            NavHome.IsChecked = true;
        }

        /// <summary>Raised when a balloon should be shown; the tray icon handles it.</summary>
        public event Action<NotificationMessage> NotificationRequested;

        /// <summary>Raised with a short status line and the current protection state.</summary>
        public event Action<string, TrayProtectionState> ProtectionStateChanged;

        public bool ServiceRunning
        {
            get { return _serviceRunning; }
        }

        /// <summary>Called once the tray host exists so pages can read and edit the close behavior.</summary>
        public void AttachTray(TrayIconHost tray)
        {
            _tray = tray;
        }

        public bool CloseToTray
        {
            get { return _tray == null || _tray.CloseToTray; }
            set
            {
                if (_tray != null)
                    _tray.CloseToTray = value;
            }
        }

        /// <summary>
        /// Brings the main window back when another launch asks the running instance to show itself
        /// (for example after the window was hidden to the tray).
        /// </summary>
        public void ShowFromTray()
        {
            if (!IsVisible)
                Show();
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;

            Activate();
            if (!IsActive)
            {
                // A brief topmost flip plus AttachThreadInput is the reliable way for a
                // background process to raise its window when Windows blocks activation.
                var wasTopmost = Topmost;
                Topmost = true;
                Topmost = wasTopmost;
                Activate();
                ForceForeground();
            }
        }

        [DllImport("user32.dll")]
        private static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint processId);

        [DllImport("user32.dll")]
        private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool attach);

        [DllImport("user32.dll")]
        private static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentThreadId();

        private void ForceForeground()
        {
            var handle = new WindowInteropHelper(this).Handle;
            if (handle == IntPtr.Zero)
                return;

            var foreground = GetForegroundWindow();
            uint ignored;
            var foregroundThread = foreground == IntPtr.Zero
                ? 0
                : GetWindowThreadProcessId(foreground, out ignored);
            var currentThread = GetCurrentThreadId();
            var attached = false;
            try
            {
                if (foregroundThread != 0 && foregroundThread != currentThread)
                    attached = AttachThreadInput(currentThread, foregroundThread, true);

                SetForegroundWindow(handle);
                Activate();
            }
            finally
            {
                if (attached)
                    AttachThreadInput(currentThread, foregroundThread, false);
            }
        }

        private void AddPage(string key, UIElement page)
        {
            page.Visibility = Visibility.Collapsed;
            _pages[key] = page;
            PageHost.Children.Add(page);
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            Refresh();
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            WindowPlacement.Save(this);
            base.OnClosing(e);
        }

        private void OnMinimize(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState.Minimized;
        }

        private void OnMaximizeRestore(object sender, RoutedEventArgs e)
        {
            WindowState = WindowState == WindowState.Maximized
                ? WindowState.Normal
                : WindowState.Maximized;
        }

        private void OnClose(object sender, RoutedEventArgs e)
        {
            Close();
        }

        private void OnWindowStateChanged(object sender, EventArgs e)
        {
            if (MaximizeButton == null)
                return;

            var maximized = WindowState == WindowState.Maximized;
            MaximizeButton.Content = IconFontSupport.IsAvailable
                ? (maximized ? "\uE923" : "\uE922")
                : (maximized ? "还原" : "最大化");
            MaximizeButton.ToolTip = maximized ? "还原" : "最大化";
            System.Windows.Automation.AutomationProperties.SetName(
                MaximizeButton, maximized ? "还原" : "最大化");

            if (WindowState != WindowState.Minimized && IsVisible)
                ApplyToCurrentPage(_lastSnapshot);
        }



        public void Navigate(string pageKey)
        {
            if (string.IsNullOrWhiteSpace(pageKey))
                return;

            var target = FindNavButton(pageKey);
            if (target != null)
                target.IsChecked = true;
        }

        private RadioButton FindNavButton(string pageKey)
        {
            switch (pageKey)
            {
                case "home": return NavHome;
                case "protection": return NavProtection;
                case "activity": return NavActivity;
                case "settings": return NavSettings;
                case "about": return NavAbout;
                case "rule:DefaultApp": return NavDefaultApp;
                case "rule:NameSpace": return NavNameSpace;
                case "rule:CustomRegistry": return NavCustom;
                default: return null;
            }
        }

        private void OnNavChecked(object sender, RoutedEventArgs e)
        {
            if (_suppressNav)
                return;

            var button = sender as RadioButton;
            if (button == null)
                return;

            var key = button.Tag as string;
            if (key == null || !_pages.ContainsKey(key))
                return;

            if (!string.Equals(key, _currentPageKey, StringComparison.OrdinalIgnoreCase))
            {
                UIElement currentPage;
                INavigationGuard guard = null;
                if (_pages.TryGetValue(_currentPageKey, out currentPage))
                    guard = currentPage as INavigationGuard;

                if (guard != null && guard.HasUnsavedChanges)
                {
                    if (!Confirm("当前页面有未保存的修改，离开前是否放弃这些修改？", "放弃修改", true))
                    {
                        _suppressNav = true;
                        try
                        {
                            var previous = FindNavButton(_currentPageKey);
                            if (previous != null)
                                previous.IsChecked = true;
                        }
                        finally
                        {
                            _suppressNav = false;
                        }
                        return;
                    }

                    guard.DiscardUnsavedChanges();
                }
            }

            foreach (var pair in _pages)
                pair.Value.Visibility = pair.Key == key ? Visibility.Visible : Visibility.Collapsed;

            _currentPageKey = key;

            var appPage = _pages[key] as IAppPage;
            if (appPage != null && _lastSnapshot != null)
                appPage.ApplySnapshot(_lastSnapshot);

            if (key == "settings")
                _settingsPage.OnActivated();
        }

        private IAppPage CurrentPage()
        {
            UIElement page;
            return _pages.TryGetValue(_currentPageKey, out page) ? page as IAppPage : null;
        }

        private void ApplyToCurrentPage(RefreshSnapshot snapshot)
        {
            if (snapshot == null)
                return;

            var page = CurrentPage();
            if (page != null)
                page.ApplySnapshot(snapshot);
        }

        public async void Refresh()
        {
            if (_refreshing)
                return;

            _refreshing = true;
            try
            {
                var snapshot = await Task.Run(() => _polling.Fetch());
                ApplySnapshot(snapshot);
            }
            catch (Exception ex)
            {
                SetStatus("连接后台保护时出错：" + ex.Message, "DangerBrush", true);
            }
            finally
            {
                _refreshing = false;
            }
        }

        private void ApplySnapshot(RefreshSnapshot snapshot)
        {
            _serviceRunning = snapshot.ServiceRunning;
            snapshot.ServiceStarting = !snapshot.ServiceRunning
                                       && (DateTime.UtcNow - _startedUtc).TotalSeconds < 10;
            _lastSnapshot = snapshot;

            ServiceBanner.Visibility = snapshot.ServiceRunning ? Visibility.Collapsed : Visibility.Visible;
            ServiceBannerText.Text = snapshot.ServiceStarting
                ? "正在启动后台保护，请稍候…"
                : "后台保护未运行，保护可能没有生效。以下显示的是上次读取到的数据。";
            ServiceBannerButton.Visibility = snapshot.ServiceStarting
                ? Visibility.Collapsed
                : Visibility.Visible;

            var protectionPaused = false;
            var trayState = TrayProtectionState.Unavailable;

            if (!snapshot.ServiceRunning)
            {
                SetStatus(snapshot.ServiceStarting ? "正在启动后台保护…" : "后台保护未运行",
                    snapshot.ServiceStarting ? "WarningBrush" : "DangerBrush", true);
            }
            else
            {
                var status = snapshot.Status;
                var now = DateTime.UtcNow;
                protectionPaused = status.PauseUntilUtc.HasValue && status.PauseUntilUtc.Value > now;
                var count = snapshot.Rules == null ? 0 : snapshot.Rules.Count;

                if (!status.MonitoringEnabled)
                {
                    SetStatus("保护已关闭", "WarningBrush", true);
                    trayState = TrayProtectionState.Disabled;
                }
                else if (protectionPaused)
                {
                    SetStatus("保护已暂停", "WarningBrush");
                    trayState = TrayProtectionState.Paused;
                }
                else
                {
                    SetStatus(
                        "保护中 · " + count + " 项",
                        "SuccessBrush");
                    trayState = TrayProtectionState.Active;
                }
            }

            var stateHandler = ProtectionStateChanged;
            if (stateHandler != null)
                stateHandler(StatusText.Text, trayState);

            UpdateGuardBanner(snapshot);

            if (IsVisible && WindowState != WindowState.Minimized)
                ApplyToCurrentPage(snapshot);

            if (snapshot.LogsChanged)
                _notifications.Process(snapshot.Logs, _lastSettings);

            if (snapshot.ServiceRunning && !_settingsLoaded)
            {
                _settingsLoaded = true;
                LoadAndApplySettings();
            }

            if (snapshot.ServiceRunning && snapshot.Status != null
                && snapshot.Status.HostMode == ServiceHostMode.Service && !_reloadRequested)
            {
                _reloadRequested = true;
                _ = SendAsync(IpcProtocol.CommandReloadRules);
            }

            if (_lastSettings != null)
                MaybeShowOnboarding(_lastSettings);
        }

        private async void LoadAndApplySettings()
        {
            try
            {
                var response = await SendAsync(IpcProtocol.CommandGetSettings);
                if (!response.Success)
                    return;

                var settings = PipeJson.Deserialize<AppSettings>(response.Payload);
                if (settings != null)
                    ApplyUserSettings(settings);
            }
            catch (Exception)
            {
                // Settings are optional; ignore transient failures.
            }
        }

        public void ApplyUserSettings(AppSettings settings)
        {
            if (settings == null)
                return;

            _lastSettings = settings;

            try
            {
                ThemeManager.Apply(settings.Theme);
            }
            catch (Exception)
            {
                // A theme failure must not block the remaining settings.
            }

            try
            {
                StartupRegistration.Apply(settings.RunAtStartup, settings.HideToTrayOnStartup);
            }
            catch (Exception)
            {
                // Non-fatal.
            }

            ApplyAdvancedMode(settings.AdvancedMode);
            _homePage.ApplySettings(settings);

            if (settings.CheckForUpdates)
                _updates.CheckIfDue(settings.UpdateCheckInterval);

            MaybeShowOnboarding(settings);
        }

        private void ApplyAdvancedMode(bool advanced)
        {
            var visibility = advanced ? Visibility.Visible : Visibility.Collapsed;
            AdvancedHeader.Visibility = visibility;
            NavDefaultApp.Visibility = visibility;
            NavNameSpace.Visibility = visibility;
            NavCustom.Visibility = visibility;
            ExportButton.Visibility = visibility;
            ImportButton.Visibility = visibility;

            if (!advanced && _currentPageKey.StartsWith("rule:", StringComparison.OrdinalIgnoreCase))
                Navigate("home");
        }

        private void MaybeShowOnboarding(AppSettings settings)
        {
            if (_onboardingShown)
                return;

            if (settings.OnboardingCompleted || OnboardingState.IsCompleted)
            {
                OnboardingState.MarkCompleted();
                return;
            }

            if (!_serviceRunning || !IsVisible)
                return;

            _onboardingShown = true;
            ShowWizard(settings);
        }

        public async void ShowOnboarding()
        {
            if (!_serviceRunning)
            {
                ShowInfo("请先启动后台保护，再运行首次设置向导。");
                return;
            }

            var settings = _lastSettings;
            if (settings == null)
            {
                try
                {
                    var response = await SendAsync(IpcProtocol.CommandGetSettings);
                    if (response.Success)
                        settings = PipeJson.Deserialize<AppSettings>(response.Payload);
                }
                catch (Exception)
                {
                    // Reported below; do not fall back to defaults or saving would overwrite settings.
                }
            }

            if (settings == null)
            {
                ShowWarning("暂时无法读取当前设置，请稍后再试。");
                return;
            }

            _onboardingShown = true;
            ShowWizard(settings);
        }

        private void ShowWizard(AppSettings settings)
        {
            var existing = _lastSnapshot == null || _lastSnapshot.Rules == null
                ? new List<RuleBase>()
                : _lastSnapshot.Rules.Select(r => r.Rule).ToList();

            var window = new FirstRunWindow(this, settings, existing) { Owner = this };
            window.ShowDialog();

            // Closing the wizard with the title-bar X means "later", not "already configured".
            if (!window.Completed)
                return;

            OnboardingState.MarkCompleted();

            if (!settings.OnboardingCompleted)
            {
                settings.OnboardingCompleted = true;
                _ = SaveSettingsSilently(settings);
            }

            Refresh();
        }

        private async Task SaveSettingsSilently(AppSettings settings)
        {
            try
            {
                await SendAsync(IpcProtocol.CommandSaveSettings, settings);
                ApplyUserSettings(settings);
            }
            catch (Exception)
            {
                // Onboarding state is best-effort; the wizard can be reopened from Settings.
            }
        }

        public bool ConfirmExit()
        {
            var hasUnsaved = _pages.Values
                .OfType<INavigationGuard>()
                .Any(guard => guard.HasUnsavedChanges);
            return !hasUnsaved
                   || Confirm("当前页面还有未保存的修改，退出后会丢失。\n\n仍要退出吗？", "仍要退出", true);
        }

        public void OpenRuleById(Guid? ruleId)
        {
            if (!ruleId.HasValue)
            {
                Navigate("activity");
                return;
            }

            var row = _lastSnapshot == null || _lastSnapshot.Rules == null
                ? null
                : _lastSnapshot.Rules.FirstOrDefault(r => r.Rule.Id == ruleId.Value);
            if (row == null)
            {
                Navigate("activity");
                _activityPage.Highlight(ruleId);
                return;
            }

            var window = new RuleEditorWindow(this, row.Rule.Module, row.Rule) { Owner = this };
            if (window.ShowDialog() != true || window.Rules == null || window.Rules.Count == 0)
                return;

            SaveRules(window.Rules);
        }

        public async void TogglePause()
        {
            if (_lastSnapshot == null || _lastSnapshot.Status == null)
                return;

            var response = await ProtectionCommands.TogglePauseAsync(this, _lastSnapshot.Status);
            if (!response.Success)
                ShowWarning("操作失败：" + response.Error);

            Refresh();
        }

        public async void PauseFor(int minutes)
        {
            if (_lastSnapshot == null || _lastSnapshot.Status == null)
                return;

            var response = await ProtectionCommands.PauseForAsync(
                this, minutes, _lastSnapshot.Status.MonitoringEnabled);
            if (!response.Success)
                ShowWarning("操作失败：" + response.Error);

            Refresh();
        }

        private void SaveRules(IEnumerable<RuleBase> rules)
        {
            _ = SaveRulesAsync(rules);
        }

        private async Task SaveRulesAsync(IEnumerable<RuleBase> rules)
        {
            var list = (rules ?? Enumerable.Empty<RuleBase>())
                .Where(r => r != null)
                .ToList();
            if (list.Count == 0)
                return;

            await RuleApply.SaveAndRunAsync(this, list);
            Refresh();
        }

        private void OnRefresh(object sender, RoutedEventArgs e)
        {
            Refresh();
        }

        private void OnStartServiceFromBanner(object sender, RoutedEventArgs e)
        {
            ServiceConnector.TryStart(this);
        }

        /// <summary>
        /// Keeps the amber "low guard" banner in sync with the engine state. It is shown on
        /// every page whenever protection is paused or switched off.
        /// </summary>
        private void UpdateGuardBanner(RefreshSnapshot snapshot)
        {
            var state = "none";
            DateTime? pausedUntil = null;
            if (snapshot != null && snapshot.ServiceRunning && snapshot.Status != null)
            {
                if (!snapshot.Status.MonitoringEnabled)
                {
                    state = "disabled";
                }
                else if (snapshot.Status.PauseUntilUtc.HasValue
                         && snapshot.Status.PauseUntilUtc.Value > DateTime.UtcNow)
                {
                    state = "paused";
                    pausedUntil = snapshot.Status.PauseUntilUtc.Value;
                }
            }

            _guardState = state;
            _pauseUntilUtc = pausedUntil;

            if (state == "none")
            {
                GuardBanner.Visibility = Visibility.Collapsed;
                _pauseTimer.Stop();
                return;
            }

            if (state == "disabled")
            {
                GuardBannerGlyph.Text = "\uE7BA";
                GuardBannerText.Text = "保护已关闭：当前不会拦截对默认程序的修改。";
                GuardBannerButton.Content = "去开启保护";
                _pauseTimer.Stop();
            }
            else
            {
                GuardBannerGlyph.Text = "\uE769";
                GuardBannerButton.Content = "立即恢复";
                UpdatePauseBannerText();
                if (!_pauseTimer.IsEnabled)
                    _pauseTimer.Start();
            }

            GuardBanner.Visibility = Visibility.Visible;
        }

        private void UpdatePauseBannerText()
        {
            if (_guardState != "paused" || !_pauseUntilUtc.HasValue)
                return;

            var remaining = _pauseUntilUtc.Value - DateTime.UtcNow;
            if (remaining <= TimeSpan.Zero)
            {
                GuardBannerText.Text = "暂停已到期，正在恢复保护…";
                _pauseTimer.Stop();
                Refresh();
                return;
            }

            GuardBannerText.Text = "保护已暂停：暂停期间默认程序被修改不会自动改回，还剩 "
                                   + FormatRemaining(remaining) + " 自动恢复。";
        }

        private static string FormatRemaining(TimeSpan remaining)
        {
            var total = (int)Math.Ceiling(Math.Max(0, remaining.TotalSeconds));
            var hours = total / 3600;
            var minutes = (total % 3600) / 60;
            var seconds = total % 60;
            return hours > 0
                ? string.Format("{0}:{1:00}:{2:00}", hours, minutes, seconds)
                : string.Format("{0}:{1:00}", minutes, seconds);
        }

        private async void OnGuardBannerAction(object sender, RoutedEventArgs e)
        {
            if (_guardState == "disabled")
            {
                Navigate("settings");
                ShowInfo("在“设置 → 常规”中打开“启用保护”，修改后会立即保存并生效。");
                return;
            }

            if (_guardState != "paused")
                return;

            var response = await ProtectionCommands.PauseForAsync(this, 0, true);
            if (!response.Success)
                ShowWarning("操作失败：" + response.Error);

            Refresh();
        }

        private void OnOpenPalette(object sender, RoutedEventArgs e)
        {
            TogglePalette();
        }

        private void TogglePalette()
        {
            if (Palette.IsOpen)
            {
                Palette.Close();
                return;
            }

            if (IsVisible)
                Palette.Open(BuildPaletteCommands());
        }

        private List<PaletteCommand> BuildPaletteCommands()
        {
            var list = new List<PaletteCommand>();

            if (_lastSnapshot != null && _lastSnapshot.ServiceRunning && _lastSnapshot.Status != null)
            {
                var status = _lastSnapshot.Status;
                var paused = status.PauseUntilUtc.HasValue && status.PauseUntilUtc.Value > DateTime.UtcNow;
                if (!status.MonitoringEnabled)
                {
                    list.Add(Command("\uE768", "开启保护", "恢复拦截对默认程序的修改", () => TogglePause()));
                }
                else if (paused)
                {
                    list.Add(Command("\uE768", "立即恢复保护", "结束暂停，重新开始拦截", () => PauseFor(0)));
                }
                else
                {
                    list.Add(Command("\uE769", "暂停保护 1 小时", "暂停期间不会改回任何修改", () => PauseFor(60)));
                    list.Add(Command("\uE769", "暂停保护 15 分钟", "适合临时切换默认程序", () => PauseFor(15)));
                }

                list.Add(Command("\uE72C", "立即检查并修复", "按当前规则检查一次并改回不一致的设置",
                    () => { var ignored = _homePage.RunNowAsync(); }));
            }

            list.Add(Command("\uE72C", "刷新状态", "重新读取后台保护状态 (F5)", Refresh));
            list.Add(Command("\uE74E", "导出备份", "把全部保护保存为 JSON 备份文件", ExportBackup));
            list.Add(Command("\uE8E5", "导入备份", "从 JSON 备份追加导入保护", ImportBackup));
            list.Add(Command("\uE7BA", "查看需要处理的活动", "跳到活动页并只看失败记录", () => ShowActivity("failed")));
            list.Add(Command("\uE713", "重新运行首次设置向导", "再次挑选要保护的默认程序", ShowOnboarding));

            list.Add(Command("\uE80F", "主页", "页面", () => Navigate("home")));
            list.Add(Command("\uE72E", "我的保护", "页面", () => Navigate("protection")));
            list.Add(Command("\uE81C", "活动", "页面", () => Navigate("activity")));
            list.Add(Command("\uE713", "设置", "页面", () => Navigate("settings")));
            list.Add(Command("\uE946", "关于", "页面", () => Navigate("about")));

            if (_lastSettings != null && _lastSettings.AdvancedMode)
            {
                list.Add(Command("\uE8B7", "规则：默认应用", "高级规则", () => Navigate("rule:DefaultApp")));
                list.Add(Command("\uE8F4", "规则：此电脑", "高级规则", () => Navigate("rule:NameSpace")));
                list.Add(Command("\uE713", "规则：自定义注册表", "高级规则", () => Navigate("rule:CustomRegistry")));
            }

            if (_lastSnapshot != null && _lastSnapshot.Rules != null)
            {
                foreach (var row in _lastSnapshot.Rules)
                {
                    var rule = row == null ? null : row.Rule;
                    if (rule == null)
                        continue;

                    var id = rule.Id;
                    var glyph = rule.Module == RuleModule.DefaultApp ? "\uE8B7"
                        : rule.Module == RuleModule.NameSpace ? "\uE8F4" : "\uE713";
                    list.Add(Command(
                        glyph,
                        string.IsNullOrWhiteSpace(rule.Name) ? "(未命名规则)" : rule.Name,
                        "保护规则 · " + row.Module + (rule.Enabled ? string.Empty : " · 已停用"),
                        () => OpenRuleById(id)));
                }
            }

            return list;
        }

        private static PaletteCommand Command(string glyph, string title, string subtitle, Action invoke)
        {
            return new PaletteCommand { Glyph = glyph, Title = title, Subtitle = subtitle, Invoke = invoke };
        }

        private void OnPreviewKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.K && Keyboard.Modifiers == ModifierKeys.Control)
            {
                TogglePalette();
                e.Handled = true;
                return;
            }

            if (Palette.IsOpen)
            {
                if (e.Key == Key.Escape)
                {
                    Palette.Close();
                    e.Handled = true;
                }

                // Other keys belong to the palette's own search box.
                return;
            }

            if (e.Key == Key.F5)
            {
                Refresh();
                e.Handled = true;
                return;
            }

            if (e.Key == Key.F && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (_currentPageKey == "activity")
                {
                    _activityPage.FocusSearch();
                }
                else if (_currentPageKey.StartsWith("rule:", StringComparison.OrdinalIgnoreCase))
                {
                    var rulePage = _pages[_currentPageKey] as RuleModulePage;
                    if (rulePage != null)
                        rulePage.FocusSearch();
                }
                else if (_currentPageKey == "protection")
                {
                    _protectionPage.FocusSearch();
                }
                else if (_currentPageKey == "home")
                {
                    Navigate("protection");
                    _protectionPage.FocusSearch();
                }
                else
                {
                    // Settings and About do not hold a searchable list; leave Ctrl+F alone.
                    return;
                }

                e.Handled = true;
                return;
            }

            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control
                && _currentPageKey == "settings")
            {
                _ = _settingsPage.SaveNowAsync();
                e.Handled = true;
            }
        }

        public void ShowActivity(string filter)
        {
            Navigate("activity");
            if (_currentPageKey == "activity")
                _activityPage.SetFilter(filter);
        }

        public void ShowActivityForRule(Guid? ruleId)
        {
            Navigate("activity");
            if (_currentPageKey != "activity")
                return;

            _activityPage.SetFilter("all");
            if (ruleId.HasValue)
                _activityPage.Highlight(ruleId);
        }

        public void ExportBackup()
        {
            _backup.Export();
        }

        public void ImportBackup()
        {
            _backup.Import();
        }

        private void OnExport(object sender, RoutedEventArgs e)
        {
            _backup.Export();
        }

        private void OnImport(object sender, RoutedEventArgs e)
        {
            _backup.Import();
        }

        public Task<IpcResponse> SendAsync(string command, object payload = null)
        {
            return Task.Run(() => _client.Send(command, payload));
        }

        public void ShowInfo(string message)
        {
            _toasts.Show(message, false);
        }

        public void ShowWarning(string message)
        {
            _toasts.Show(message, true);
        }

        private void OnToastMouseEnter(object sender, MouseEventArgs e)
        {
            _toasts.Pause();
        }

        private void OnToastMouseLeave(object sender, MouseEventArgs e)
        {
            _toasts.Resume();
        }

        private void OnToastClose(object sender, RoutedEventArgs e)
        {
            _toasts.Hide();
        }

        private void OnToastCopy(object sender, RoutedEventArgs e)
        {
            try
            {
                Clipboard.SetText(_toasts.CurrentText ?? string.Empty);
            }
            catch (Exception)
            {
                // The clipboard can be locked by another process; copying is optional.
            }
        }

        public bool Confirm(string message)
        {
            return Confirm(message, "确定", false);
        }

        public bool Confirm(string message, string confirmText, bool destructive)
        {
            var dialog = new ConfirmDialog(message, confirmText, destructive)
            {
                Owner = IsVisible ? this : null
            };
            return dialog.ShowDialog() == true;
        }

        private void SetStatus(string text, string toneKey, bool colorText = false)
        {
            var tone = TryFindResource(toneKey) as Brush ?? Brushes.Gray;
            StatusText.Text = text;
            StatusText.Foreground = colorText
                ? tone
                : (TryFindResource("TextPrimaryBrush") as Brush ?? Brushes.Gray);

            if (StatusDot != null)
                StatusDot.Fill = tone;
        }
    }
}
