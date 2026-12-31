using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App
{
    public partial class SettingsPage : UserControl, IAppPage, INavigationGuard
    {
        private readonly IAppHost _host;
        private bool _loaded;
        private bool _loading;
        private bool _installed;
        private bool _installedKnown;
        private bool _serviceRunning;
        private bool _dirty;
        private bool _suppressDirty;
        private Task<bool> _saveInFlight = Task.FromResult(true);
        private bool _clearing;
        private int _modeReadVersion;
        private bool _modeBusy;
        private bool _closeBehaviorSync;
        private ServiceHostMode _hostMode;
        private AppSettings _current;
        private AppSettings _formBaseline;
        private readonly DispatcherTimer _saveTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        private int _changeVersion;
        private bool _saveFailed;
        private bool _invalidRetention;

        public SettingsPage(IAppHost host)
        {
            _host = host;
            InitializeComponent();
            SetFormReady(false);
            UpdateModeButtons();

            _saveTimer.Tick += async (s, e) =>
            {
                _saveTimer.Stop();
                await SaveAsync();
            };

            ThemeBox.ItemsSource = Display.Options<ThemeMode>(Display.Theme);
            OsBox.ItemsSource = Display.Options<OsFamily>(Display.Os);
            UserScopeBox.ItemsSource = Display.Options<UserScopeMode>(Display.UserScope);
            UpdateIntervalBox.ItemsSource = Display.Options<UpdateInterval>(Display.UpdateIntervalText);
            CloseBehaviorBox.ItemsSource = new List<EnumOption>
            {
                new EnumOption { Value = "hide", Text = "隐藏到托盘（继续保护）" },
                new EnumOption { Value = "exit", Text = "退出程序" }
            };
            SyncCloseBehavior();

            MonitoringBox.Checked += OnSettingChanged;
            MonitoringBox.Unchecked += OnSettingChanged;
            StartupBox.Checked += OnSettingChanged;
            StartupBox.Unchecked += OnSettingChanged;
            HideToTrayBox.Checked += OnSettingChanged;
            HideToTrayBox.Unchecked += OnSettingChanged;
            NotificationsBox.Checked += OnSettingChanged;
            NotificationsBox.Unchecked += OnSettingChanged;
            NotifyFailureBox.Checked += OnSettingChanged;
            NotifyFailureBox.Unchecked += OnSettingChanged;
            AdvancedModeBox.Checked += OnSettingChanged;
            AdvancedModeBox.Unchecked += OnSettingChanged;
            CheckUpdatesBox.Checked += OnSettingChanged;
            CheckUpdatesBox.Unchecked += OnSettingChanged;
            ThemeBox.SelectionChanged += OnSettingChanged;
            ThemeBox.SelectionChanged += OnThemePreview;
            UpdateIntervalBox.SelectionChanged += OnSettingChanged;
            OsBox.SelectionChanged += OnSettingChanged;
            UserScopeBox.SelectionChanged += OnSettingChanged;
            RetentionBox.TextChanged += OnSettingChanged;

            CurrentVersionText.Text = "当前版本 " + UpdateChecker.CurrentVersion();
        }

        public void OnActivated()
        {
            _ = RefreshModeSectionAsync(forceCheck: true);
            SyncCloseBehavior();

            // Reload when there is nothing pending so changes made elsewhere (for example
            // re-enabling protection from the home page) are reflected before the next save.
            if (!_loaded || (!_dirty && _saveInFlight.IsCompleted))
                LoadAsync();
        }

        private void SyncCloseBehavior()
        {
            _closeBehaviorSync = true;
            try
            {
                CloseBehaviorBox.SelectedValue = _host.CloseToTray ? "hide" : "exit";
            }
            finally
            {
                _closeBehaviorSync = false;
            }
        }

        private void OnCloseBehaviorChanged(object sender, SelectionChangedEventArgs e)
        {
            var selected = CloseBehaviorBox.SelectedValue as string;
            if (_closeBehaviorSync || selected == null)
                return;

            var hideToTray = string.Equals(selected, "hide", StringComparison.OrdinalIgnoreCase);
            _host.CloseToTray = hideToTray;
            if (_loaded && !_dirty)
                StatusText.Text = hideToTray
                    ? "已设置：关闭主窗口时隐藏到托盘。"
                    : "已设置：关闭主窗口时退出程序。";
        }

        public void ApplySnapshot(RefreshSnapshot snapshot)
        {
            if (snapshot.NewSession && !_dirty && _saveInFlight.IsCompleted)
            {
                // Ignore a delayed read from the previous service instance.
                _changeVersion++;
                _loaded = false;
                SetFormReady(false);
            }

            _serviceRunning = snapshot.ServiceRunning;
            if (_serviceRunning && snapshot.Status != null)
                _hostMode = snapshot.Status.HostMode;

            UpdateModeText();

            ClearLogButton.IsEnabled = _serviceRunning && !_clearing;
            ReloadButton.IsEnabled = _serviceRunning && !_loading && _saveInFlight.IsCompleted;
            RetryButton.IsEnabled = _serviceRunning && !_loading && _saveInFlight.IsCompleted;

            if (!snapshot.ServiceRunning)
            {
                _saveTimer.Stop();
                if (_dirty) _saveFailed = true;
                Hint.Text = _dirty ? "服务已断开，保留了未保存的修改。连接后可点击「立即保存」。"
                    : "后台服务未运行，暂时无法读取或保存设置。";
                return;
            }

            Hint.Text = string.Empty;

            if (!_loaded)
                LoadAsync();
        }

        /// <summary>
        /// True only when leaving would actually lose work: an invalid value or a failed save.
        /// A change that is merely waiting for the auto-save debounce keeps saving in the
        /// background after navigation, so it never triggers the "discard changes?" prompt.
        /// </summary>
        public bool HasUnsavedChanges
        {
            get { return _dirty && (_saveFailed || _invalidRetention); }
        }

        public void DiscardUnsavedChanges()
        {
            if (!_dirty)
                return;

            _saveTimer.Stop();
            _changeVersion++;
            var saved = _current ?? new AppSettings();
            ApplyToUi(saved);
            StatusText.Text = "已还原为上次保存的设置。";
            _host.ApplyUserSettings(saved);
        }

        private static AppSettings CopySettings(AppSettings source)
        {
            source = source ?? new AppSettings();
            return new AppSettings
            {
                MonitoringEnabled = source.MonitoringEnabled,
                OnboardingCompleted = source.OnboardingCompleted,
                ShowNotifications = source.ShowNotifications,
                NotifyOnFailure = source.NotifyOnFailure,
                AdvancedMode = source.AdvancedMode,
                PauseUntilUtc = source.PauseUntilUtc,
                RunAtStartup = source.RunAtStartup,
                HideToTrayOnStartup = source.HideToTrayOnStartup,
                CheckForUpdates = source.CheckForUpdates,
                UpdateCheckInterval = source.UpdateCheckInterval,
                Theme = source.Theme,
                OsOverride = source.OsOverride,
                LogRetentionDays = source.LogRetentionDays,
                TargetUserScope = source.TargetUserScope,
                ServiceAuthorizedSids = source.ServiceAuthorizedSids == null
                    ? null
                    : new List<string>(source.ServiceAuthorizedSids)
            };
        }

        // A wizard, tray command or another client may have changed the service settings
        // since this form was shown. Only the controls actually edited here take precedence.
        internal static AppSettings MergeEdits(AppSettings baseline, AppSettings edited, AppSettings latest)
        {
            if (baseline == null || edited == null || latest == null)
                throw new InvalidDataException("无法读取完整的设置，未写入更改。");
            var result = CopySettings(latest);
            if (edited.MonitoringEnabled != baseline.MonitoringEnabled) result.MonitoringEnabled = edited.MonitoringEnabled;
            if (edited.RunAtStartup != baseline.RunAtStartup) result.RunAtStartup = edited.RunAtStartup;
            if (edited.HideToTrayOnStartup != baseline.HideToTrayOnStartup) result.HideToTrayOnStartup = edited.HideToTrayOnStartup;
            if (edited.ShowNotifications != baseline.ShowNotifications) result.ShowNotifications = edited.ShowNotifications;
            if (edited.NotifyOnFailure != baseline.NotifyOnFailure) result.NotifyOnFailure = edited.NotifyOnFailure;
            if (edited.AdvancedMode != baseline.AdvancedMode) result.AdvancedMode = edited.AdvancedMode;
            if (edited.Theme != baseline.Theme) result.Theme = edited.Theme;
            if (edited.OsOverride != baseline.OsOverride) result.OsOverride = edited.OsOverride;
            if (edited.LogRetentionDays != baseline.LogRetentionDays) result.LogRetentionDays = edited.LogRetentionDays;
            if (edited.TargetUserScope != baseline.TargetUserScope) result.TargetUserScope = edited.TargetUserScope;
            if (edited.CheckForUpdates != baseline.CheckForUpdates) result.CheckForUpdates = edited.CheckForUpdates;
            if (edited.UpdateCheckInterval != baseline.UpdateCheckInterval) result.UpdateCheckInterval = edited.UpdateCheckInterval;
            return result;
        }

        private void OnThemePreview(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressDirty || !_loaded)
                return;

            if (ThemeBox.SelectedValue is ThemeMode)
                ThemeManager.Apply((ThemeMode)ThemeBox.SelectedValue);
        }

        private async Task RefreshModeSectionAsync(bool forceCheck = false)
        {
            var version = ++_modeReadVersion;
            if (forceCheck || !_installedKnown)
            {
                var installed = await Task.Run(() => ServiceControl.IsInstalled());
                if (version != _modeReadVersion) return;
                _installed = installed;
                _installedKnown = true;
            }

            UpdateModeButtons();
        }

        private void UpdateModeButtons()
        {
            var ready = _installedKnown && !_modeBusy;
            InstallServiceButton.IsEnabled = ready && !_installed;
            RestartServiceButton.IsEnabled = ready;
            UninstallServiceButton.IsEnabled = ready && _installed;
            UpdateModeText();
        }

        private void OnSettingChanged(object sender, RoutedEventArgs e)
        {
            if (!_suppressDirty) UpdateDependencies();
            MarkDirty();
        }

        private void UpdateDependencies()
        {
            HideToTrayBox.IsEnabled = StartupBox.IsEnabled && StartupBox.IsChecked == true;
            NotifyFailureBox.IsEnabled = NotificationsBox.IsEnabled && NotificationsBox.IsChecked == true;
            UpdateIntervalBox.IsEnabled = CheckUpdatesBox.IsEnabled && CheckUpdatesBox.IsChecked == true;
        }

        private bool ValidateRetention(out int retention)
        {
            var valid = DesktopPageTools.TryRetention(RetentionBox.Text, DateTime.UtcNow, out retention);
            _invalidRetention = !valid;
            RetentionError.Text = valid ? string.Empty : "请输入正整数，保留期不能超过可用的日期范围。";
            RetentionError.Visibility = valid ? Visibility.Collapsed : Visibility.Visible;
            if (valid)
                RetentionBox.ClearValue(Control.BorderBrushProperty);
            else
                RetentionBox.BorderBrush = TryFindResource("DangerBrush") as System.Windows.Media.Brush;
            return valid;
        }

        private void MarkDirty()
        {
            if (_suppressDirty || !_loaded)
                return;

            _dirty = true;
            _changeVersion++;

            if (!ValidateRetention(out _))
            {
                _saveTimer.Stop();
                StatusText.Text = "请先修正标红的设置项，修正后会自动保存。";
                return;
            }

            if (!_serviceRunning)
            {
                _saveTimer.Stop();
                _saveFailed = true;
                StatusText.Text = "后台服务未运行，连接后点击「立即保存」重试。";
                return;
            }

            // Debounce rapid edits (checkbox clicks, typing in the retention box) into one save.
            StatusText.Text = "正在保存…";
            _saveTimer.Stop();
            _saveTimer.Start();
        }

        private void UpdateModeText()
        {
            if (_serviceRunning)
            {
                ModeStatusText.Text = _hostMode == ServiceHostMode.Service
                    ? "当前：服务模式（运行中）"
                    : "当前：用户模式（运行中）";
            }
            else
            {
                ModeStatusText.Text = _installed ? "当前：服务模式（未运行）" : "当前：用户模式（未运行）";
            }
        }

        private void OnInstallService(object sender, RoutedEventArgs e)
        {
            if (_modeBusy)
                return;

            if (!_host.Confirm(
                    "将安装为 Windows 服务：开机自启，可守护系统级(HKLM)与所有用户。\n需要管理员权限，确定继续？",
                    "安装服务", false))
                return;

            if (ServiceControl.InstallAsService())
            {
                _installedKnown = false;
                _modeBusy = true;
                UpdateModeButtons();
                ModeActionStatus.Text = "正在安装服务，完成后将以服务模式运行…";
                ScheduleModeRefresh();
                _host.Refresh();
            }
            else
            {
                ModeActionStatus.Text = ServiceControl.LastError ?? "未能启动安装程序。";
            }
        }

        private void OnRestartService(object sender, RoutedEventArgs e)
        {
            if (_modeBusy)
                return;

            if (_installed)
            {
                var started = ServiceControl.RestartInstalled();
                ModeActionStatus.Text = started
                    ? "正在重启服务（需要管理员权限）…"
                    : (ServiceControl.LastError ?? "重启被取消或失败。");
                if (started)
                {
                    _modeBusy = true;
                    UpdateModeButtons();
                    ScheduleModeRefresh();
                }
            }
            else
            {
                var started = ServiceControl.RestartTemporary();
                ModeActionStatus.Text = started
                    ? "正在重启用户模式服务…"
                    : (ServiceControl.LastError ?? "未能重启用户模式服务。");
                if (started)
                {
                    _modeBusy = true;
                    UpdateModeButtons();
                    ScheduleReconnect();
                }
            }

            _host.Refresh();
        }

        private void ScheduleReconnect()
        {
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            timer.Tick += (sender, args) =>
            {
                timer.Stop();
                _modeBusy = false;
                UpdateModeButtons();
                _host.Refresh();
            };
            timer.Start();
        }

        private void OnUninstallService(object sender, RoutedEventArgs e)
        {
            if (_modeBusy)
                return;

            if (!_host.Confirm("确定卸载 Windows 服务？\n卸载后将回退为用户模式（随登录运行，仅守护当前用户）。",
                    "卸载服务", false))
                return;

            if (ServiceControl.UninstallService())
            {
                _installedKnown = false;
                _modeBusy = true;
                UpdateModeButtons();
                ModeActionStatus.Text = "正在卸载服务；完成后将以用户模式运行…";
                ScheduleModeRefresh();
                StartTemporaryAfterDelay();
                _host.Refresh();
            }
            else
            {
                ModeActionStatus.Text = ServiceControl.LastError ?? "未能卸载服务。";
            }
        }

        /// <summary>Re-checks installed state now and once more shortly after (the script runs async).</summary>
        private void ScheduleModeRefresh()
        {
            _ = RefreshModeSectionAsync(forceCheck: true);

            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(4) };
            timer.Tick += (sender, args) =>
            {
                timer.Stop();
                _modeBusy = false;
                _ = RefreshModeSectionAsync(forceCheck: true);
                _host.Refresh();
            };
            timer.Start();
        }

        private void StartTemporaryAfterDelay()
        {
            var timer = new System.Windows.Threading.DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
            timer.Tick += (sender, args) =>
            {
                timer.Stop();
                if (!_host.ServiceRunning)
                    ServiceControl.StartTemporary();
            };
            timer.Start();
        }

        private void SetFormReady(bool ready)
        {
            foreach (var field in new Control[] { MonitoringBox, StartupBox, NotificationsBox,
                ThemeBox, AdvancedModeBox, CheckUpdatesBox, RetentionBox, OsBox, UserScopeBox })
                field.IsEnabled = ready;
            UpdateDependencies();
        }

        private async void LoadAsync()
        {
            if (_loading || !_saveInFlight.IsCompleted)
                return;

            ReloadButton.IsEnabled = RetryButton.IsEnabled = false;
            _loading = true;
            var versionAtStart = _changeVersion;
            IpcResponse response;
            try
            {
                response = await _host.SendAsync(IpcProtocol.CommandGetSettings);
            }
            catch (Exception ex)
            {
                if (_changeVersion == versionAtStart)
                    StatusText.Text = "无法读取设置。" + ex.Message;
                return;
            }
            finally
            {
                _loading = false;
                ReloadButton.IsEnabled = RetryButton.IsEnabled = _serviceRunning && _saveInFlight.IsCompleted;
            }

            if (_changeVersion != versionAtStart || !_saveInFlight.IsCompleted)
                return; // The user edited a field while the reload was in flight; keep their edits.

            if (response?.Success != true)
            {
                StatusText.Text = "无法读取设置：" + (response?.Error ?? "未收到后台响应。");
                return;
            }

            AppSettings settings;
            try
            {
                settings = PipeJson.Deserialize<AppSettings>(response.Payload);
                if (settings == null)
                    throw new InvalidDataException("后台返回了空设置。");
            }
            catch (Exception ex)
            {
                StatusText.Text = "设置解析失败：" + ex.Message;
                return;
            }

            SetFormReady(true);
            ApplyToUi(settings);

            _loaded = true;
            StatusText.Text = "已载入当前设置。";

            _host.ApplyUserSettings(settings);
        }

        private void ApplyToUi(AppSettings settings)
        {
            _saveTimer.Stop();
            _suppressDirty = true;
            try
            {
                // The host can pass its own copy to the first-run wizard, which edits it in place.
                _formBaseline = _current = CopySettings(settings);
                MonitoringBox.IsChecked = settings.MonitoringEnabled;
                StartupBox.IsChecked = settings.RunAtStartup;
                HideToTrayBox.IsChecked = settings.HideToTrayOnStartup;
                NotificationsBox.IsChecked = settings.ShowNotifications;
                NotifyFailureBox.IsChecked = settings.NotifyOnFailure;
                AdvancedModeBox.IsChecked = settings.AdvancedMode;
                ThemeBox.SelectedValue = settings.Theme;
                OsBox.SelectedValue = settings.OsOverride;
                RetentionBox.Text = settings.LogRetentionDays.ToString();
                UserScopeBox.SelectedValue = settings.TargetUserScope;
                CheckUpdatesBox.IsChecked = settings.CheckForUpdates;
                UpdateIntervalBox.SelectedValue = settings.UpdateCheckInterval;
            }
            finally
            {
                _suppressDirty = false;
            }

            _dirty = false;
            _saveFailed = false;
            UpdateDependencies();
            ValidateRetention(out _);
        }

        public async Task<bool> SaveNowAsync()
        {
            while (_dirty || !_saveInFlight.IsCompleted)
            {
                _saveTimer.Stop();
                if (!await SaveAsync()) return false;
            }
            return true;
        }

        private Task<bool> SaveAsync()
        {
            if (!_saveInFlight.IsCompleted) return _saveInFlight;
            if (!_dirty) return Task.FromResult(true);
            _saveInFlight = SaveOnceAsync();
            return _saveInFlight;
        }

        private async Task<bool> SaveOnceAsync()
        {
            if (!_loaded || !_host.ServiceRunning)
            {
                _saveFailed = true;
                StatusText.Text = "服务未连接，修改尚未保存。";
                return false;
            }

            int retention;
            if (!ValidateRetention(out retention))
            {
                StatusText.Text = "请先修正标红的设置项，修正后会自动保存。";
                if (IsVisible) RetentionBox.Focus();
                return false;
            }

            if (!(ThemeBox.SelectedValue is ThemeMode) || !(OsBox.SelectedValue is OsFamily)
                || !(UserScopeBox.SelectedValue is UserScopeMode) || !(UpdateIntervalBox.SelectedValue is UpdateInterval))
            {
                _saveFailed = true;
                StatusText.Text = "请检查主题、系统、用户范围和更新频率选项。";
                return false;
            }

            var baseline = _formBaseline;
            var settings = CopySettings(baseline);
            settings.MonitoringEnabled = MonitoringBox.IsChecked == true;
            settings.RunAtStartup = StartupBox.IsChecked == true;
            settings.HideToTrayOnStartup = HideToTrayBox.IsChecked == true;
            settings.ShowNotifications = NotificationsBox.IsChecked == true;
            settings.NotifyOnFailure = NotifyFailureBox.IsChecked == true;
            settings.AdvancedMode = AdvancedModeBox.IsChecked == true;
            settings.Theme = (ThemeMode)ThemeBox.SelectedValue;
            settings.OsOverride = (OsFamily)OsBox.SelectedValue;
            settings.LogRetentionDays = retention;
            settings.TargetUserScope = (UserScopeMode)UserScopeBox.SelectedValue;
            settings.CheckForUpdates = CheckUpdatesBox.IsChecked == true;
            settings.UpdateCheckInterval = (UpdateInterval)UpdateIntervalBox.SelectedValue;

            var version = _changeVersion;
            ReloadButton.IsEnabled = RetryButton.IsEnabled = false;
            StatusText.Text = "正在保存…";
            IpcResponse response;
            AppSettings merged;
            try
            {
                var latest = await _host.SendAsync(IpcProtocol.CommandGetSettings);
                if (_changeVersion != version || !_dirty)
                    return true; // Debounced edits or SaveNowAsync will submit the newer form.
                if (latest?.Success != true)
                    throw new InvalidDataException(latest?.Error ?? "无法获取最新设置。");
                var expected = SettingsWrite.ReadCurrent(latest.Payload);
                merged = MergeEdits(baseline, settings, expected);
                response = await _host.SendAsync(IpcProtocol.CommandSaveSettings,
                    SettingsWrite.Create(merged, expected));
            }
            catch (Exception ex)
            {
                _saveFailed = true;
                StatusText.Text = "保存失败，修改已保留。" + ex.Message;
                return false;
            }
            finally
            {
                ReloadButton.IsEnabled = RetryButton.IsEnabled = _serviceRunning && !_loading;
                // A newer edit can arrive even when this request fails.
                if (_dirty && _changeVersion != version && !_invalidRetention && _serviceRunning)
                {
                    _saveTimer.Stop();
                    _saveTimer.Start();
                }
            }

            if (response?.Success != true)
            {
                _saveFailed = true;
                // A later edit may have armed the debounce while the save was in flight.
                // A conflict must remain visible until the user chooses how to proceed.
                if (string.Equals(response?.Error, SettingsWrite.ConflictMessage, StringComparison.Ordinal))
                    _saveTimer.Stop();
                StatusText.Text = "保存失败：" + (response?.Error ?? "未收到后台响应。") + "（修改尚未保存，下次改动时会重试）";
                return false;
            }

            _saveFailed = false;
            if (_changeVersion == version || !_dirty)
            {
                ApplyToUi(merged);
                _host.ApplyUserSettings(merged);
                StatusText.Text = "设置已保存。";
            }
            else
            {
                // The next edit is relative to the submitted controls, while discarding it
                // must restore the actual state the service acknowledged, including its edits.
                _formBaseline = settings;
                _current = merged;
            }
            _host.Refresh();
            return true;
        }

        private async void OnRunWizard(object sender, RoutedEventArgs e)
        {
            if (_dirty && !await SaveNowAsync())
                return;

            _host.ShowOnboarding();
        }

        private async void OnSaveNow(object sender, RoutedEventArgs e)
        {
            await SaveNowAsync();
        }

        private void OnReload(object sender, RoutedEventArgs e)
        {
            if (_loading || !_saveInFlight.IsCompleted) return;
            // A modal confirmation still pumps dispatcher ticks.
            var pending = _saveTimer.IsEnabled;
            _saveTimer.Stop();
            if (_dirty && !_host.Confirm("放弃当前未保存的修改并重新载入？", "放弃修改", true))
            {
                if (pending && _dirty && _serviceRunning && !_invalidRetention)
                    _saveTimer.Start();
                return;
            }
            // Ctrl+S and the exit guard can run while GetSettings is pending. Neither
            // should save the changes the user has just explicitly discarded.
            if (_dirty) DiscardUnsavedChanges();
            LoadAsync();
        }

        private async void OnCheckUpdates(object sender, RoutedEventArgs e)
        {
            CheckNowButton.IsEnabled = false;
            UpdateStatusText.Text = "正在检查...";

            try
            {
                var info = await UpdateChecker.CheckAsync();
                if (info != null && info.Available)
                {
                    UpdateStatusText.Text = "发现新版本 " + info.LatestTag;
                    if (_host.Confirm("发现新版本 " + info.LatestTag + "（当前 "
                                      + UpdateChecker.CurrentVersion() + "）。\n\n是否打开发布页面？",
                            "打开发布页", false)
                        && !string.IsNullOrEmpty(info.ReleaseUrl))
                    {
                        Process.Start(info.ReleaseUrl);
                    }
                }
                else
                {
                    UpdateStatusText.Text = "已是最新版本（" + UpdateChecker.CurrentVersion() + "）。";
                }
            }
            catch (Exception ex)
            {
                UpdateStatusText.Text = "检查失败：" + ex.Message;
            }
            finally
            {
                CheckNowButton.IsEnabled = true;
            }
        }

        private void OnBackup(object sender, RoutedEventArgs e)
        {
            _host.ExportBackup();
        }

        private void OnRestore(object sender, RoutedEventArgs e)
        {
            _host.ImportBackup();
        }

        private void OnOpenDataFolder(object sender, RoutedEventArgs e)
        {
            try
            {
                var path = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData),
                    "EverDefault");
                Directory.CreateDirectory(path);
                Process.Start("explorer.exe", path);
            }
            catch (Exception ex)
            {
                StatusText.Text = "无法打开数据目录：" + ex.Message;
            }
        }

        private async void OnClearLog(object sender, RoutedEventArgs e)
        {
            if (!_host.Confirm("清空全部活动记录？此操作不可恢复。\n这不会影响正在生效的保护规则。",
                    "清空记录", true))
                return;

            if (_clearing || !_serviceRunning) return;
            _clearing = true;
            ClearLogButton.IsEnabled = false;
            try
            {
                var response = await _host.SendAsync(IpcProtocol.CommandClearLog);
                StatusText.Text = response.Success ? "已清空活动记录。" : "清空失败。" + response.Error;
                if (response.Success) _host.Refresh();
            }
            catch (Exception ex) { StatusText.Text = "无法确认清空结果，请刷新。" + ex.Message; }
            finally
            {
                _clearing = false;
                ClearLogButton.IsEnabled = _serviceRunning;
            }
        }
    }
}
