using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using EverDefault.App.Services;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using EverDefault.Registry.Associations;

namespace EverDefault.App
{
    public sealed class ExtensionOption : ObservableObject
    {
        private bool _selected;

        public ExtensionOption(string extension, string category)
        {
            Extension = extension;
            Category = category;
        }

        public string Extension { get; private set; }

        public string Category { get; private set; }

        public string Label
        {
            get
            {
                return string.IsNullOrEmpty(Category)
                    ? Extension
                    : Extension + "  ·  " + Category;
            }
        }

        public bool IsSelected
        {
            get { return _selected; }
            set { Set(ref _selected, value); }
        }
    }

    public sealed class NameSpaceOption : ObservableObject
    {
        private bool _selected;

        public NameSpaceOption(NameSpaceScanEntry entry)
        {
            Entry = entry;
        }

        public NameSpaceScanEntry Entry { get; private set; }

        public string Title
        {
            get
            {
                if (!string.IsNullOrWhiteSpace(Entry.DisplayName))
                    return Entry.DisplayName;
                return Entry.Guid;
            }
        }

        public string Detail
        {
            get
            {
                var target = string.IsNullOrWhiteSpace(Entry.TargetPath)
                    ? Entry.NameSpaceKeyPath
                    : Entry.TargetPath;
                return (Entry.Location ?? "此电脑") + " · " + target;
            }
        }

        public NameSpaceRiskLevel Risk
        {
            get { return Entry.Risk; }
        }

        public string RiskText
        {
            get
            {
                switch (Entry.Risk)
                {
                    case NameSpaceRiskLevel.Safe:
                        return "安全可清理";
                    case NameSpaceRiskLevel.Optional:
                        return "需确认";
                    case NameSpaceRiskLevel.Caution:
                        return "谨慎";
                    default:
                        return "系统项";
                }
            }
        }

        public string Evidence
        {
            get { return Entry.Evidence; }
        }

        public bool CanRemove
        {
            get { return Entry.Risk != NameSpaceRiskLevel.Protected; }
        }

        public bool IsSelected
        {
            get { return _selected; }
            set
            {
                if (value && !CanRemove)
                    value = false;

                Set(ref _selected, value);
            }
        }
    }

    /// <summary>
    /// The simplified "basic configuration" tab: searchable checklists, current defaults,
    /// and a visual preview. It never exposes raw registry fields.
    /// </summary>
    public partial class BasicConfigView : UserControl
    {
        private IAppHost _host;
        private readonly ObservableCollection<AppInfo> _apps = new ObservableCollection<AppInfo>();
        private readonly DispatcherTimer _previewTimer;
        private readonly List<ExtensionOption> _extensionOptions = new List<ExtensionOption>();
        private List<NameSpaceOption> _nsOptions = new List<NameSpaceOption>();

        private RuleModule _module = RuleModule.DefaultApp;
        private Dictionary<string, string> _appProgIdMap =
            new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        private AppInfo _scannedApp;
        private bool _initialized;

        public BasicConfigView()
            : this(null)
        {
        }

        public BasicConfigView(IAppHost host)
        {
            _host = host;
            InitializeComponent();

            BuildCategories();
            BuildExtensions();
            RefreshExtensionList();

            _previewTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(120) };
            _previewTimer.Tick += (sender, args) =>
            {
                _previewTimer.Stop();
                UpdatePreviewsNow();
            };

            AppBox.ItemsSource = _apps;
            _ = LoadApplicationsAsync();

            _initialized = true;
            UpdateModeVisibility();
            UpdatePreviewsNow();
        }

        private async System.Threading.Tasks.Task LoadApplicationsAsync()
        {
            try
            {
                var apps = await AppScanner.LoadApplicationsAsync();
                if (apps == null || apps.Count == 0)
                    return;

                var text = AppBox.Text;
                var selected = AppBox.SelectedItem as AppInfo;

                _apps.Clear();
                foreach (var app in apps)
                    _apps.Add(app);

                if (!string.IsNullOrWhiteSpace(text))
                    AppBox.Text = text;

                if (selected != null)
                {
                    AppBox.SelectedItem = _apps.FirstOrDefault(
                        a => string.Equals(a.ExePath, selected.ExePath, StringComparison.OrdinalIgnoreCase));
                }
                else if (_scannedApp != null)
                {
                    AppBox.SelectedItem = _apps.FirstOrDefault(
                        a => string.Equals(a.DisplayName, _scannedApp.DisplayName,
                            StringComparison.CurrentCultureIgnoreCase));
                }
            }
            catch (Exception)
            {
                // The list is optional; the user can still browse for an executable.
            }
        }

        public event EventHandler AdvancedRequested;

        public event EventHandler SelectionChanged;

        public void SetHost(IAppHost host)
        {
            _host = host;
        }

        public void Configure(RuleModule module)
        {
            _module = module;
            AppSection.Visibility = module == RuleModule.DefaultApp ? Visibility.Visible : Visibility.Collapsed;
            NameSpaceSection.Visibility = module == RuleModule.NameSpace ? Visibility.Visible : Visibility.Collapsed;
            ExistingHint.Visibility = Visibility.Collapsed;
            UpdatePreviews();
        }

        public void LoadRule(RuleBase rule)
        {
            if (!_initialized)
                return;

            ExistingHint.Visibility = Visibility.Collapsed;

            var app = rule as DefaultAppRule;
            if (app != null)
            {
                // Switching back from the advanced editor replaces the entire selection.
                foreach (var option in _extensionOptions)
                    option.IsSelected = false;
                var hasProtocols = app.Protocols != null && app.Protocols.Count > 0;
                CurrentDefaultRadio.IsChecked = hasProtocols;
                SpecificAppRadio.IsChecked = !hasProtocols;

                _appProgIdMap = app.ProgIdMap != null
                    ? new Dictionary<string, string>(app.ProgIdMap, StringComparer.OrdinalIgnoreCase)
                    : new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);

                foreach (var raw in app.Extensions ?? new List<string>())
                {
                    var ext = DefaultAppRule.NormalizeExtension(raw);
                    if (ext == null)
                        continue;

                    var progId = app.ResolveProgId(ext);
                    if (!string.IsNullOrEmpty(progId))
                        _appProgIdMap[ext] = progId;

                    SelectExtension(ext, true);
                }

                SelectProtocol("http", (app.Protocols ?? new List<string>()).Any(
                    p => string.Equals(DefaultAppRule.NormalizeProtocol(p), "http", StringComparison.OrdinalIgnoreCase)));
                SelectProtocol("https", (app.Protocols ?? new List<string>()).Any(
                    p => string.Equals(DefaultAppRule.NormalizeProtocol(p), "https", StringComparison.OrdinalIgnoreCase)));
                SelectProtocol("mailto", (app.Protocols ?? new List<string>()).Any(
                    p => string.Equals(DefaultAppRule.NormalizeProtocol(p), "mailto", StringComparison.OrdinalIgnoreCase)));

                _scannedApp = new AppInfo
                {
                    DisplayName = string.IsNullOrWhiteSpace(app.AppName)
                        ? (app.ProgId ?? app.ProtocolProgId ?? "当前程序")
                        : app.AppName,
                    ExePath = app.AppPath
                };

                if (_scannedApp != null)
                {
                    AppBox.Text = _scannedApp.DisplayName;
                    var match = _apps.FirstOrDefault(a => string.Equals(
                        a.DisplayName, _scannedApp.DisplayName, StringComparison.OrdinalIgnoreCase));
                    if (match != null)
                        AppBox.SelectedItem = match;
                }

                AppStatusText.Text = "已载入现有保护。修改后保存即可。";
                RefreshExtensionList();
                UpdateModeVisibility();
                UpdatePreviews();
                return;
            }

            ExistingHint.Visibility = Visibility.Visible;
            var nameSpace = rule as NameSpaceRule;
            if (nameSpace != null)
                NsPreview.ShowMessage("\uE8B7", "此电脑保护项",
                    string.IsNullOrWhiteSpace(rule.Name) ? "已在高级配置中设置。" : rule.Name,
                    "基础配置只负责新建保护，修改请用高级配置。");
        }

        public List<RuleBase> BuildRules(out string error)
        {
            error = null;

            if (ExistingHint.Visibility == Visibility.Visible)
            {
                error = "这条保护项包含高级设置，请切换到“高级配置”修改。";
                return null;
            }

            try
            {
                switch (_module)
                {
                    case RuleModule.DefaultApp:
                        return BuildDefaultApp(out error);
                    case RuleModule.NameSpace:
                        return BuildNameSpaces(out error);
                    default:
                        error = "自定义注册表规则请在高级配置中编辑。";
                        return null;
                }
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return null;
            }
        }

        private List<RuleBase> BuildDefaultApp(out string error)
        {
            error = null;
            var extensions = DefaultAppRuleFactory.NormalizeExtensions(SelectedExtensions());
            var protocols = DefaultAppRuleFactory.NormalizeProtocols(SelectedProtocols());

            if (extensions.Count == 0 && protocols.Count == 0)
            {
                error = "请至少勾选一个文件类型或链接类型。";
                return null;
            }

            if (CurrentDefaultRadio.IsChecked == true)
            {
                var current = ProtectionBuilder.BuildCurrentRules(extensions, protocols);
                if (current.Count == 0)
                {
                    error = "所选项目没有可读取的当前默认程序，请换一个项目，或切换到“高级配置”手动指定。";
                    return null;
                }

                foreach (var rule in current)
                    ApplyDefaults(rule);

                return current.Cast<RuleBase>().ToList();
            }

            var app = SelectedApp();
            if (app == null)
            {
                error = "请选择要指定的程序，或点“扫描支持的格式”。";
                return null;
            }

            if (protocols.Count > 0)
            {
                error = "“指定一个程序”模式暂不支持链接类型；请改选“保护当前默认程序”，或到高级配置填写。";
                return null;
            }

            var supported = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var missing = new List<string>();
            var fallbackProgId = AppFormats.ResolveApplicationProgId(app.ExeName, app.ExePath);

            foreach (var ext in extensions)
            {
                string progId;
                if (_appProgIdMap.TryGetValue(ext, out progId) && !string.IsNullOrWhiteSpace(progId))
                {
                    supported[ext] = progId;
                }
                else if (!string.IsNullOrWhiteSpace(fallbackProgId))
                {
                    supported[ext] = fallbackProgId;
                }
                else
                {
                    missing.Add(ext);
                }
            }

            if (missing.Count > 0)
            {
                error = "无法确定以下文件类型的打开方式：" + string.Join(", ", missing)
                        + "。可点“扫描支持的格式”重试，或到“高级配置”手动填写 ProgId。";
                return null;
            }

            var specificRule = DefaultAppRuleFactory.Create(
                null,
                app.DisplayName,
                app.ExePath,
                extensions,
                null,
                null,
                null,
                supported,
                true,
                true);

            ApplyDefaults(specificRule);
            return new List<RuleBase> { specificRule };
        }

        private List<RuleBase> BuildNameSpaces(out string error)
        {
            error = null;
            var selected = _nsOptions.Where(o => o.IsSelected).ToList();
            if (selected.Count == 0)
            {
                error = "请先点“扫描此电脑”，再勾选要清理的项目。";
                return null;
            }

            var rules = new List<RuleBase>();
            foreach (var option in selected)
            {
                var entry = option.Entry;
                var slash = (entry.NameSpaceKeyPath ?? string.Empty).LastIndexOf('\\');
                var root = slash > 0
                    ? entry.NameSpaceKeyPath.Substring(0, slash)
                    : entry.NameSpaceKeyPath;

                rules.Add(new NameSpaceRule
                {
                    Name = "清理「" + (string.IsNullOrWhiteSpace(entry.DisplayName) ? entry.Guid : entry.DisplayName) + "」",
                    Mode = RuleMode.Monitor,
                    Action = RuleAction.Delete,
                    Enabled = true,
                    PathPatterns = new List<string> { root },
                    MatchType = NameSpaceMatchType.Guid,
                    MatchPattern = entry.Guid,
                    DeleteScope = NameSpaceDeleteScope.NameSpaceOnly,
                    RefreshShell = true
                });
            }

            return rules;
        }

        private static void ApplyDefaults(RuleBase rule)
        {
            rule.Mode = RuleMode.Monitor;
            rule.Action = RuleAction.Restore;
            rule.Enabled = true;
        }

        private void BuildCategories()
        {
            foreach (var group in FormatGroups.All)
            {
                var button = new Button
                {
                    Content = group.Name,
                    Tag = group,
                    Margin = new Thickness(0, 0, 6, 6),
                    Padding = new Thickness(10, 5, 10, 5),
                    ToolTip = group.Summary
                };
                button.Click += OnCategoryClick;
                CategoryPanel.Children.Add(button);
            }
        }

        private void BuildExtensions()
        {
            var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var group in FormatGroups.All)
            {
                foreach (var raw in group.Extensions)
                {
                    var ext = DefaultAppRule.NormalizeExtension(raw);
                    if (ext == null || !seen.Add(ext))
                        continue;

                    _extensionOptions.Add(new ExtensionOption(ext, group.Name));
                }
            }

            _extensionOptions.Sort((a, b) => string.Compare(a.Extension, b.Extension, StringComparison.OrdinalIgnoreCase));
        }

        private void OnModeChanged(object sender, RoutedEventArgs e)
        {
            if (!_initialized)
                return;

            UpdateModeVisibility();
            UpdatePreviews();
        }

        private void UpdateModeVisibility()
        {
            SpecificPanel.Visibility = SpecificAppRadio.IsChecked == true
                ? Visibility.Visible
                : Visibility.Collapsed;
            ProtocolPanel.Visibility = CurrentDefaultRadio.IsChecked == true
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        private void OnBrowse(object sender, RoutedEventArgs e)
        {
            var app = AppScanner.Browse(Window.GetWindow(this), _apps);
            if (app == null)
                return;

            AppBox.Items.Refresh();
            AppBox.SelectedItem = app;
            AppBox.Text = app.DisplayName;
            _scannedApp = null;
            _appProgIdMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            AppStatusText.Text = "已选择：" + app.ExePath + "，点“扫描支持的格式”。";
            UpdatePreviews();
        }

        private async void OnScanApp(object sender, RoutedEventArgs e)
        {
            var app = SelectedApp();
            if (app == null)
            {
                AppStatusText.Text = "请先选择一个应用。";
                return;
            }

            ScanAppButton.IsEnabled = false;
            AppStatusText.Text = "正在扫描 " + (app.ExeName ?? app.DisplayName) + " ...";

            try
            {
                var groups = await AppScanner.ScanAsync(app);
                _appProgIdMap = AppFormats.FlattenByExtension(groups);
                _scannedApp = app;
                var fallbackProgId = AppFormats.ResolveApplicationProgId(app.ExeName, app.ExePath);
                if (_appProgIdMap.Count == 0)
                {
                    AppStatusText.Text = fallbackProgId == null
                        ? "没有找到这个应用注册的文件类型，也无法使用应用级打开方式。"
                        : "没有找到单独注册的文件类型；将使用应用级打开方式（" + fallbackProgId + "）覆盖所选格式。";
                }
                else
                {
                    AppStatusText.Text = fallbackProgId == null
                        ? "已找到 " + _appProgIdMap.Count + " 种文件类型。勾选后保存。"
                        : "已找到 " + _appProgIdMap.Count + " 种文件类型；其余勾选格式将使用应用级打开方式（"
                          + fallbackProgId + "）。";
                }
            }
            catch (Exception ex)
            {
                AppStatusText.Text = "扫描失败：" + ex.Message;
            }
            finally
            {
                ScanAppButton.IsEnabled = true;
            }

            RefreshExtensionList();
            UpdatePreviews();
        }

        private AppInfo SelectedApp()
        {
            var app = AppBox.SelectedItem as AppInfo;
            if (app != null)
                return app;

            var text = (AppBox.Text ?? string.Empty).Trim();
            if (text.Length == 0)
                return _scannedApp;

            return _apps.FirstOrDefault(a => string.Equals(
                       a.DisplayName, text, StringComparison.CurrentCultureIgnoreCase))
                   ?? _scannedApp;
        }

        private void OnSearchChanged(object sender, TextChangedEventArgs e)
        {
            if (!_initialized)
                return;
            RefreshExtensionList();
        }

        private void RefreshExtensionList()
        {
            var query = (SearchBox.Text ?? string.Empty).Trim();
            var filtered = _extensionOptions
                .Where(o => query.Length == 0
                            || o.Extension.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0
                            || o.Category.IndexOf(query, StringComparison.OrdinalIgnoreCase) >= 0)
                .ToList();

            ExtensionList.ItemsSource = filtered;
        }

        private void OnCategoryClick(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var group = button == null ? null : button.Tag as FormatGroupPreset;
            if (group == null)
                return;

            var options = _extensionOptions.Where(o => string.Equals(
                o.Category, group.Name, StringComparison.OrdinalIgnoreCase)).ToList();

            var select = options.Any(o => !o.IsSelected);
            foreach (var option in options)
                option.IsSelected = select;

            RefreshExtensionList();
            UpdatePreviews();
        }

        private void OnExtensionClicked(object sender, RoutedEventArgs e)
        {
            UpdatePreviews();
        }

        private void OnProtocolClicked(object sender, RoutedEventArgs e)
        {
            UpdatePreviews();
        }

        private void OnNsClicked(object sender, RoutedEventArgs e)
        {
            var check = sender as CheckBox;
            var option = check == null ? null : check.DataContext as NameSpaceOption;
            if (option == null)
                return;

            if (check.IsChecked == true)
            {
                if (option.Entry.Risk == NameSpaceRiskLevel.Protected)
                {
                    option.IsSelected = false;
                    check.IsChecked = false;
                    if (_host != null)
                        _host.ShowInfo("这是 Windows 系统项，不能在这里清理。");
                }
                else if (option.Entry.Risk == NameSpaceRiskLevel.Optional
                         || option.Entry.Risk == NameSpaceRiskLevel.Caution)
                {
                    var message = "确认移除「" + option.Title + "」？\n\n"
                                  + "风险：" + option.RiskText + "\n"
                                  + "依据：" + option.Evidence + "\n"
                                  + "位置：" + option.Detail + "\n\n"
                                  + "移除后可以在备份中恢复。";
                    if (_host == null || !_host.Confirm(message, "确认移除", true))
                    {
                        option.IsSelected = false;
                        check.IsChecked = false;
                    }
                }
            }

            UpdatePreviews();
        }

        private async void OnScanNameSpace(object sender, RoutedEventArgs e)
        {
            await ScanNameSpacesAsync();
        }

        private async System.Threading.Tasks.Task ScanNameSpacesAsync()
        {
            if (_host == null || !_host.ServiceRunning)
            {
                NsStatusText.Text = "后台服务未运行，无法扫描。";
                return;
            }

            ScanNameSpaceButton.IsEnabled = false;
            NsStatusText.Text = "正在扫描此电脑...";

            try
            {
                var response = await _host.SendAsync(IpcProtocol.CommandScanNamespaces);
                if (!response.Success)
                {
                    NsStatusText.Text = "扫描失败：" + response.Error;
                    return;
                }

                var result = PipeJson.Deserialize<NameSpaceScanResult>(response.Payload);
                var entries = result == null || result.Entries == null
                    ? new List<NameSpaceScanEntry>()
                    : result.Entries;

                _nsOptions = entries.Select(entry => new NameSpaceOption(entry)).ToList();
                RefreshNameSpaceList();

                if (_nsOptions.Count == 0)
                {
                    NsStatusText.Text = "没有发现命名空间项目。";
                }
                else
                {
                    var safe = _nsOptions.Count(o => o.Entry.Risk == NameSpaceRiskLevel.Safe);
                    var optional = _nsOptions.Count(o => o.Entry.Risk == NameSpaceRiskLevel.Optional);
                    var caution = _nsOptions.Count(o => o.Entry.Risk == NameSpaceRiskLevel.Caution);
                    var locked = _nsOptions.Count(o => o.Entry.Risk == NameSpaceRiskLevel.Protected);
                    NsStatusText.Text = "发现 " + _nsOptions.Count + " 个项目：安全可清理 "
                        + safe + "、需确认 " + optional + "、谨慎 " + caution
                        + "、系统项 " + locked + "（已锁定）。";
                }
            }
            catch (Exception ex)
            {
                NsStatusText.Text = "扫描失败：" + ex.Message;
            }
            finally
            {
                ScanNameSpaceButton.IsEnabled = true;
            }

            UpdatePreviews();
        }

        private void OnNsSearchChanged(object sender, TextChangedEventArgs e)
        {
            if (!_initialized)
                return;
            RefreshNameSpaceList();
        }

        private void RefreshNameSpaceList()
        {
            var query = (NsSearchBox.Text ?? string.Empty).Trim();
            var filter = (NsFilterBox.SelectedItem as ComboBoxItem) == null
                ? "all"
                : (NsFilterBox.SelectedItem as ComboBoxItem).Tag as string ?? "all";

            NsList.ItemsSource = _nsOptions
                .Where(o => MatchesNameSpace(o, query, filter))
                .ToList();
        }

        private static bool MatchesNameSpace(NameSpaceOption option, string query, string filter)
        {
            if (filter == "safe" && option.Entry.Risk != NameSpaceRiskLevel.Safe)
                return false;
            if (filter == "nosystem" && option.Entry.Risk == NameSpaceRiskLevel.Protected)
                return false;

            if (query.Length == 0)
                return true;

            return SearchText.Matches(option.Title, query)
                   || SearchText.Matches(option.Detail, query)
                   || SearchText.Matches(option.Evidence, query);
        }

        private void OnNsFilterChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized)
                return;
            RefreshNameSpaceList();
        }

        private void OnNsSelectSafe(object sender, RoutedEventArgs e)
        {
            foreach (var option in _nsOptions)
            {
                if (option.Entry.Risk == NameSpaceRiskLevel.Safe)
                    option.IsSelected = true;
            }

            RefreshNameSpaceList();
            UpdatePreviews();
        }

        private void OnNsSelectNone(object sender, RoutedEventArgs e)
        {
            foreach (var option in _nsOptions)
                option.IsSelected = false;
            RefreshNameSpaceList();
            UpdatePreviews();
        }

        private async void OnRestoreNameSpace(object sender, RoutedEventArgs e)
        {
            if (_host == null || !_host.ServiceRunning)
            {
                NsStatusText.Text = "后台服务未运行，无法恢复。";
                return;
            }

            if (!_host.Confirm(
                "恢复最近一次清理？\n\n"
                + "如果对应的清理规则仍在启用，恢复后可能会被再次移除。",
                "恢复", false))
                return;

            IpcResponse response;
            try
            {
                response = await _host.SendAsync(IpcProtocol.CommandRestoreLatestNameSpaceBackup);
            }
            catch (Exception ex)
            {
                _host.ShowWarning("恢复失败：" + ex.Message);
                return;
            }

            if (!response.Success)
            {
                _host.ShowWarning("恢复失败：" + response.Error);
                return;
            }

            var result = PipeJson.Deserialize<NameSpaceRestoreResult>(response.Payload);
            if (result == null)
            {
                _host.ShowWarning("恢复请求没有返回结果。");
                return;
            }

            if (result.Success)
                _host.ShowInfo(result.Message);
            else
                _host.ShowWarning(result.Message);

            await ScanNameSpacesAsync();
        }

        private void OnGoAdvanced(object sender, RoutedEventArgs e)
        {
            var handler = AdvancedRequested;
            if (handler != null)
                handler(this, EventArgs.Empty);
        }

        private void UpdatePreviews()
        {
            if (!_initialized)
                return;

            _previewTimer.Stop();
            _previewTimer.Start();
        }

        private void UpdatePreviewsNow()
        {
            if (!_initialized)
                return;

            if (_module == RuleModule.DefaultApp)
            {
                var extensions = SelectedExtensions();
                var protocols = SelectedProtocols();
                var targets = new List<string>();
                targets.AddRange(extensions);
                if (protocols.Count > 0)
                    targets.Add(protocols.Count == 1 ? "链接类型" : protocols.Count + " 个链接类型");

                if (CurrentDefaultRadio.IsChecked == true)
                {
                    var names = new List<string>();
                    string path = null;
                    foreach (var ext in extensions)
                    {
                        var entry = AssociationCatalog.Resolve(ext, AssociationKind.FileExtension);
                        AddAppName(names, entry);
                        if (path == null && entry != null)
                            path = entry.AppPath;
                    }

                    foreach (var protocol in protocols)
                    {
                        var entry = AssociationCatalog.Resolve(protocol, AssociationKind.UrlProtocol);
                        AddAppName(names, entry);
                        if (path == null && entry != null)
                            path = entry.AppPath;
                    }

                    var appName = names.Count == 0
                        ? "当前默认程序"
                        : names.Count == 1 ? names[0] : string.Join(" / ", names);

                    Preview.ShowDefaultApp(appName, path, targets, string.Empty);
                }
                else
                {
                    var app = SelectedApp();
                    var fallbackProgId = app == null
                        ? null
                        : AppFormats.ResolveApplicationProgId(app.ExeName, app.ExePath);
                    var covered = new List<string>();
                    var missing = new List<string>();
                    var usedFallback = false;
                    foreach (var ext in extensions)
                    {
                        string progId;
                        if (_appProgIdMap.TryGetValue(ext, out progId) && !string.IsNullOrWhiteSpace(progId))
                        {
                            covered.Add(ext);
                        }
                        else if (!string.IsNullOrWhiteSpace(fallbackProgId))
                        {
                            covered.Add(ext);
                            usedFallback = true;
                        }
                        else
                        {
                            missing.Add(ext);
                        }
                    }

                    string hint;
                    if (app == null)
                        hint = "先选择程序并点“扫描支持的格式”。";
                    else if (extensions.Count == 0)
                        hint = "还没有勾选文件类型。";
                    else if (covered.Count == 0)
                        hint = "没有可用的打开方式，请点“扫描支持的格式”或换一个程序。";
                    else if (missing.Count > 0)
                        hint = "将保护 " + covered.Count + " 个文件类型；以下格式缺少 ProgId："
                               + string.Join(", ", missing) + "。";
                    else if (usedFallback)
                        hint = "将保护 " + covered.Count + " 个文件类型；未单独注册的格式使用应用级打开方式（"
                               + fallbackProgId + "）。";
                    else
                        hint = "将保护 " + covered.Count + " 个已勾选的文件类型。";

                    Preview.ShowDefaultApp(
                        app == null ? "请选择程序" : app.DisplayName,
                        app == null ? null : app.ExePath,
                        covered,
                        hint);
                }
            }
            else if (_module == RuleModule.NameSpace)
            {
                var selected = _nsOptions.Where(o => o.IsSelected).ToList();
                var safe = selected.Count(o => o.Entry.Risk == NameSpaceRiskLevel.Safe);
                var needsCheck = selected.Count - safe;
                var detail = selected.Count == 0
                    ? "还没有勾选要清理的项目。"
                    : "将移除选中的 " + selected.Count + " 个项目（安全 " + safe
                      + (needsCheck > 0 ? "、需确认 " + needsCheck : string.Empty) + "）。";
                NsPreview.ShowMessage("\uE8B7", "整理此电脑", detail, string.Empty);
            }

            var handler = SelectionChanged;
            if (handler != null)
                handler(this, EventArgs.Empty);
        }

        private static void AddAppName(List<string> names, AssociationEntry entry)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.AppName))
                return;
            if (!names.Contains(entry.AppName, StringComparer.OrdinalIgnoreCase))
                names.Add(entry.AppName);
        }

        private List<string> SelectedExtensions()
        {
            return _extensionOptions
                .Where(o => o.IsSelected)
                .Select(o => o.Extension)
                .Distinct(StringComparer.OrdinalIgnoreCase)
                .ToList();
        }

        private List<string> SelectedProtocols()
        {
            var list = new List<string>();
            if (HttpCheck.IsChecked == true)
            {
                list.Add("http");
                list.Add("https");
            }
            if (MailtoCheck.IsChecked == true)
                list.Add("mailto");
            return list;
        }

        private void SelectExtension(string extension, bool selected)
        {
            var option = _extensionOptions.FirstOrDefault(o => string.Equals(
                o.Extension, extension, StringComparison.OrdinalIgnoreCase));
            if (option == null)
            {
                option = new ExtensionOption(extension, "其他");
                _extensionOptions.Add(option);
            }

            option.IsSelected = selected;
        }

        private void SelectProtocol(string protocol, bool selected)
        {
            if (string.Equals(protocol, "http", StringComparison.OrdinalIgnoreCase)
                || string.Equals(protocol, "https", StringComparison.OrdinalIgnoreCase))
            {
                if (selected)
                    HttpCheck.IsChecked = true;
                return;
            }

            if (string.Equals(protocol, "mailto", StringComparison.OrdinalIgnoreCase))
                MailtoCheck.IsChecked = selected;
        }
    }
}
