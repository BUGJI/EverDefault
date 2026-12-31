using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App
{
    /// <summary>One rule category: the list on the left and an inline editor on the right.</summary>
    public partial class RuleModulePage : UserControl, IAppPage, INavigationGuard
    {
        private readonly IAppHost _host;
        private readonly RuleModule _module;
        private readonly ObservableCollection<RuleRow> _viewRows = new ObservableCollection<RuleRow>();
        private bool _serviceRunning;
        private Guid? _selectedId;
        private bool _suppressSelection;
        private bool _suppressFilter;
        private bool _busy;
        private bool _externalChange;
        private List<RuleRow> _allRows = new List<RuleRow>();
        private List<RuleRow> _lastRules;

        public RuleModulePage(IAppHost host, RuleModule module)
        {
            _host = host;
            _module = module;
            InitializeComponent();
            RulesList.ItemsSource = _viewRows;

            TitleText.Text = Display.Module(module);
            TestRuleMenuItem.Visibility = module == RuleModule.CustomRegistry
                ? Visibility.Visible
                : Visibility.Collapsed;
            ImportFormatsMenuItem.Visibility = module == RuleModule.DefaultApp
                ? Visibility.Visible
                : Visibility.Collapsed;
            GroupApplyMenuItem.Visibility = module == RuleModule.DefaultApp
                ? Visibility.Visible
                : Visibility.Collapsed;
            ChangeAppMenuItem.Visibility = module == RuleModule.DefaultApp
                ? Visibility.Visible
                : Visibility.Collapsed;
            MoreButton.Visibility = module == RuleModule.DefaultApp
                                    || module == RuleModule.CustomRegistry
                ? Visibility.Visible
                : Visibility.Collapsed;

            _suppressFilter = true;
            FilterBox.SelectedIndex = 0;
            _suppressFilter = false;

            Editor.Configure(module);
            Editor.SetInlineMode(true);
            Editor.SaveRequested += OnEditorSave;
            Editor.ResetRequested += OnEditorReset;

            UpdateButtons();
        }

        public void ApplySnapshot(RefreshSnapshot snapshot)
        {
            var serviceChanged = _serviceRunning != snapshot.ServiceRunning;
            _serviceRunning = snapshot.ServiceRunning;

            if (snapshot.Rules != null && !ReferenceEquals(snapshot.Rules, _lastRules))
            {
                _lastRules = snapshot.Rules;
                _allRows = snapshot.Rules.Where(r => r.Rule.Module == _module).ToList();

                if (_selectedId.HasValue)
                {
                    var current = CurrentRule();
                    _externalChange = current == null || !Editor.BasedOn(current.Rule);
                    if (_externalChange && Editor.IsDirty)
                    {
                        Editor.ShowError(current == null
                            ? "后台已删除此规则。已保留草稿，保存前会询问是否重建。"
                            : "后台已更新此规则。已保留草稿，点击重置可载入最新内容。");
                    }
                    else if (_externalChange)
                    {
                        if (current == null) _selectedId = null;
                        Editor.LoadRule(current?.Rule);
                        _externalChange = false;
                    }
                }

                RebuildView();
            }
            else if (snapshot.Rules == null && serviceChanged)
            {
                RebuildView();
            }

            OfflinePanel.Visibility = _serviceRunning ? Visibility.Collapsed : Visibility.Visible;
            UpdateButtons();
        }

        private void RebuildView()
        {
            var text = SearchBox.Text.Trim();
            var item = FilterBox.SelectedItem as ComboBoxItem;
            var tag = item == null ? null : item.Tag as string;
            var filtered = _allRows.Where(r => Matches(r, text, tag)).ToList();

            _suppressSelection = true;
            try
            {
                if (_viewRows.Count != filtered.Count ||
                    !_viewRows.Select(r => r.Rule.Id).SequenceEqual(filtered.Select(r => r.Rule.Id)))
                {
                    _viewRows.Clear();
                    foreach (var row in filtered)
                        _viewRows.Add(row);
                }
                else
                {
                    for (var i = 0; i < filtered.Count; i++)
                    {
                        if (!ReferenceEquals(_viewRows[i].Rule, filtered[i].Rule))
                            _viewRows[i].Update(filtered[i].Rule);
                    }
                }

                RulesList.SelectedItem = RuleDraft.FindRow(_viewRows, _selectedId);
            }
            finally
            {
                _suppressSelection = false;
            }

            CountText.Text = filtered.Count == _allRows.Count
                ? "共 " + _allRows.Count + " 条"
                : "显示 " + filtered.Count + " / " + _allRows.Count + " 条";

            if (!_serviceRunning)
                EmptyHint.Text = "后台服务未运行。";
            else if (_allRows.Count == 0)
                EmptyHint.Text = "还没有规则。";
            else if (filtered.Count == 0)
                EmptyHint.Text = "没有匹配的规则。";
            else
                EmptyHint.Text = string.Empty;

            EmptyHint.Visibility = string.IsNullOrEmpty(EmptyHint.Text)
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private static bool Matches(RuleRow row, string text, string tag)
        {
            if (text.Length > 0
                && !SearchText.Matches(row.Name, text)
                && !SearchText.Matches(row.Target, text)
                && !SearchText.Matches(row.Summary, text)
                && !SearchText.Matches((row.Rule as CustomRegistryRule)?.ValueName ?? "", text)
                && row.Rule.Id.ToString("D").IndexOf(text, StringComparison.OrdinalIgnoreCase) < 0)
            {
                return false;
            }

            if (string.Equals(tag, "enabled", StringComparison.OrdinalIgnoreCase))
                return row.Rule.Enabled;
            if (string.Equals(tag, "disabled", StringComparison.OrdinalIgnoreCase))
                return !row.Rule.Enabled;

            return true;
        }

        private RuleRow CurrentRule()
        {
            return RuleDraft.FindRow(_allRows, _selectedId);
        }

        private void SyncSelection()
        {
            _suppressSelection = true;
            try { RulesList.SelectedItem = RuleDraft.FindRow(_viewRows, _selectedId); }
            finally { _suppressSelection = false; }
            UpdateButtons();
        }

        private bool CheckTarget(RuleBase expected)
        {
            if (RuleDraft.StillCurrent(expected, CurrentRule()?.Rule, _serviceRunning))
                return true;
            _host.ShowWarning("连接或规则在确认期间发生变化，本次操作已取消。请核对后重试。");
            return false;
        }

        private void UpdateButtons()
        {
            var current = RulesList.SelectedItem as RuleRow;
            bool available = _serviceRunning && !_busy;
            bool selected = available && current != null && _selectedId == current.Rule.Id;
            RulesList.IsEnabled = !_busy;
            Editor.IsEnabled = available;
            NewButton.IsEnabled = MoreButton.IsEnabled = available;
            DeleteButton.IsEnabled = selected;
            RunRuleButton.IsEnabled = selected && current.Rule.Enabled;
            ChangeAppMenuItem.IsEnabled = selected && current.Rule is DefaultAppRule;
            GroupApplyMenuItem.IsEnabled = ImportFormatsMenuItem.IsEnabled = TestRuleMenuItem.IsEnabled = available;
            Editor.CanSave = available;
        }

        private async Task RunExclusive(Func<Task> operation)
        {
            if (_busy || !_serviceRunning) return;
            _busy = true;
            UpdateButtons();
            try { await operation(); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _host.ShowWarning("未能确认操作结果，请刷新后核对。\n" + ex.Message);
            }
            finally
            {
                _busy = false;
                UpdateButtons();
            }
        }

        public bool HasUnsavedChanges
        {
            get { return Editor != null && Editor.IsDirty; }
        }

        public void DiscardUnsavedChanges()
        {
            if (Editor.IsNewDraft && !_selectedId.HasValue)
            {
                Editor.Clear();
                UpdateButtons();
                return;
            }

            ResetEditorToSaved();
        }

        private bool ConfirmDiscard(string action)
        {
            if (!Editor.IsDirty)
                return true;

            return _host.Confirm("当前规则有未保存的修改，" + action + "将丢失这些修改。是否继续？",
                "放弃修改", true);
        }

        private void ResetEditorToSaved()
        {
            _externalChange = false;
            var row = CurrentRule();
            if (row != null)
                Editor.LoadRule(row.Rule);
            else if (Editor.IsNewDraft)
                Editor.BeginNew();
            else
            {
                _selectedId = null;
                Editor.Clear();
            }

            UpdateButtons();
        }

        private void OnSelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressSelection)
                return;

            var row = RulesList.SelectedItem as RuleRow;
            if (row == null)
                return;

            if (_selectedId.HasValue && _selectedId.Value == row.Rule.Id)
            {
                UpdateButtons();
                return;
            }

            var requestedId = row.Rule.Id;
            var accepted = ConfirmDiscard("切换到其他规则");
            var latest = accepted ? RuleDraft.FindRow(_viewRows, requestedId) : null;
            if (latest == null)
            {
                SyncSelection();
                if (accepted)
                    _host.ShowWarning("目标规则已删除或不再符合筛选条件。当前编辑内容已保留。");
                return;
            }

            _selectedId = requestedId;
            _externalChange = false;
            Editor.LoadRule(latest.Rule);
            SyncSelection();
        }

        private void OnNew(object sender, RoutedEventArgs e)
        {
            if (!_serviceRunning || _busy)
                return;

            if (!ConfirmDiscard("新建规则"))
                return;

            _suppressSelection = true;
            RulesList.SelectedItem = null;
            _selectedId = null;
            _externalChange = false;
            _suppressSelection = false;

            Editor.BeginNew();
            UpdateButtons();
        }

        private async void OnDelete(object sender, RoutedEventArgs e) =>
            await RunExclusive(DeleteAsync);

        private async Task DeleteAsync()
        {
            var current = CurrentRule();
            if (current == null)
            {
                _host.ShowInfo("请先选择要删除的规则。");
                return;
            }

            var target = current.Rule;
            if (!_host.Confirm("删除规则「" + current.Name + "」？删除后不再保护它的目标。" +
                    (Editor.IsDirty ? "\n当前未保存的修改也会丢失。" : ""),
                    "删除规则", true) || !CheckTarget(target))
                return;

            var response = await _host.SendAsync(IpcProtocol.CommandDeleteRule, target.Id.ToString());
            if (!response.Success)
            {
                _host.ShowWarning("未能确认规则已删除。\n" + response.Error);
                return;
            }

            _selectedId = null;
            Editor.Clear();
            _host.Refresh();
        }

        private async void OnRunSelected(object sender, RoutedEventArgs e) =>
            await RunExclusive(RunSelectedAsync);

        private async Task RunSelectedAsync()
        {
            var current = CurrentRule();
            if (current == null)
            {
                _host.ShowInfo("请先选择要执行的规则。");
                return;
            }

            var target = current.Rule;
            if (Editor.IsDirty && !_host.Confirm(
                "有未保存的修改。是否继续执行上次保存的版本？", "执行已保存版本", false))
                return;
            if (RuleApply.IsDestructive(target) && !_host.Confirm(
                "执行规则「" + current.Name + "」可能移除匹配的注册表项。是否继续？", "立即执行", true))
                return;
            if (!CheckTarget(target)) return;

            var response = await _host.SendAsync(
                IpcProtocol.CommandRunRule, target.Id.ToString());
            if (!response.Success)
            {
                _host.ShowWarning("执行失败：" + response.Error);
                return;
            }

            var result = PipeJson.Deserialize<RunNowResult>(response.Payload);
            if (RuleApply.FullyApplied(result))
                _host.ShowInfo(RuleApply.DescribeResult(result));
            else
                _host.ShowWarning(RuleApply.DescribeResult(result));

            _host.Refresh();
        }

        private async void OnEditorSave(object sender, EventArgs e) =>
            await RunExclusive(EditorSaveAsync);

        private async Task EditorSaveAsync()
        {
            if (_externalChange)
            {
                var target = CurrentRule()?.Rule;
                if (!_host.Confirm("后台已更新或删除此规则。保存会覆盖最新内容或重新创建规则，是否继续？",
                    "仍然保存", true) || !CheckTarget(target))
                    return;
            }
            string error;
            var rule = Editor.BuildRule(out error);
            if (rule == null)
            {
                Editor.ShowError(error);
                return;
            }

            var version = Editor.DraftVersion;
            var creating = Editor.NewDraft;
            if (creating != null)
            {
                Func<Task<IpcResponse>> read = () => _host.SendAsync(IpcProtocol.CommandGetRules);
                var saved = await creating.PrepareSaveAsync(rule, read);
                if (Editor.DraftVersion != version || !_serviceRunning) return;
                if (saved != null)
                {
                    if (RuleDraft.SameContent(saved, rule))
                    {
                        _selectedId = saved.Id;
                        Editor.AcceptSaved(saved);
                        Editor.ShowStatus("已核实上次保存成功，未重复提交。执行结果请查看活动记录。");
                        SyncSelection();
                        _host.Refresh();
                        return;
                    }
                    if (!_host.Confirm("上次保存的规则已存在，内容与当前草稿不同。是否用当前草稿覆盖？",
                        "覆盖规则", true)) return;
                    var latest = await creating.PrepareSaveAsync(rule, read);
                    if (Editor.DraftVersion != version) return;
                    if (!RuleDraft.StillCurrent(saved, latest, _serviceRunning))
                    {
                        Editor.ShowError("规则再次发生变化。未覆盖，请重新核对。");
                        return;
                    }
                }
            }

            var outcome = await RuleApply.SaveAndRunAsync(
                _host, new[] { rule }, showMessages: false);
            if (Editor.DraftVersion != version)
            {
                _host.Refresh();
                return;
            }
            if (!outcome.Saved)
            {
                Editor.ShowError("未能确认规则已保存，请核对规则列表。\n" + outcome.Error);
                _host.Refresh();
                return;
            }

            _externalChange = false;
            Editor.AcceptSaved(rule);
            ShowSaveOutcome(outcome);
            _selectedId = rule.Id;
            SyncSelection();
            _host.Refresh();
        }

        private void ShowSaveOutcome(SaveApplyOutcome outcome)
        {
            if (outcome.Declined)
                Editor.ShowStatus("已保存，未立即应用");
            else if (RuleApply.FullyApplied(outcome.Result))
                Editor.ShowStatus("已保存并应用");
            else
                Editor.ShowError("规则已保存。" + RuleApply.DescribeResult(outcome.Result));
        }

        private void OnEditorReset(object sender, EventArgs e)
        {
            if (Editor.IsDirty
                && !_host.Confirm("放弃当前未保存的修改并恢复为已保存内容？", "放弃修改", true))
                return;

            ResetEditorToSaved();
        }

        private async void OnChangeApp(object sender, RoutedEventArgs e) =>
            await RunExclusive(ChangeAppAsync);

        private async Task ChangeAppAsync()
        {
            var current = CurrentRule();
            var primary = current == null ? null : current.Rule as DefaultAppRule;
            if (primary == null)
            {
                _host.ShowInfo("请先选择一条默认应用规则。");
                return;
            }

            var extensions = new List<string>();
            foreach (var extension in primary.Extensions)
            {
                var ext = DefaultAppRule.NormalizeExtension(extension);
                if (ext != null && !extensions.Contains(ext))
                    extensions.Add(ext);
            }

            if (extensions.Count == 0)
            {
                _host.ShowInfo("该规则没有可换的扩展名。");
                return;
            }

            if (!ConfirmDiscard("更换应用")) return;
            var window = new ChangeAppWindow(extensions, primary.AppName ?? primary.ProgId)
            {
                Owner = Window.GetWindow(this)
            };
            if (window.ShowDialog() != true || !CheckTarget(primary))
                return;

            var updated = new DefaultAppRule
            {
                Id = primary.Id,
                Name = RuleNaming.ForDefaultApp(window.Extensions, null, window.AppName),
                Enabled = primary.Enabled,
                Mode = primary.Mode,
                Action = primary.Action,
                IntervalSeconds = primary.IntervalSeconds,
                Priority = primary.Priority,
                MinOs = primary.MinOs,
                MaxOs = primary.MaxOs,
                CreatedUtc = primary.CreatedUtc,
                PausedUntilUtc = primary.PausedUntilUtc,
                UpdatedUtc = DateTime.UtcNow,
                AppName = window.AppName,
                AppPath = window.AppPath,
                Extensions = window.Extensions,
                ProgIdMap = window.ProgIdMap,
                Protocols = primary.Protocols,
                ProtocolProgId = primary.ProtocolProgId,
                ManageOpenWith = primary.ManageOpenWith,
                ManageFileAssociation = primary.ManageFileAssociation
            };

            var outcome = await RuleApply.SaveAndRunAsync(
                _host, new[] { updated }, "已换应用。", showMessages: false);
            if (!outcome.Saved)
            {
                _host.ShowWarning("保存失败：\n" + outcome.Error);
                return;
            }

            _externalChange = false;
            _selectedId = updated.Id;
            Editor.LoadRule(updated);
            ShowSaveOutcome(outcome);
            _host.Refresh();
            UpdateButtons();
        }

        private async void OnImportFormats(object sender, RoutedEventArgs e) =>
            await RunExclusive(ImportFormatsAsync);

        private async Task ImportFormatsAsync()
        {
            var window = new ApplicationFormatsWindow { Owner = Window.GetWindow(this) };
            if (window.ShowDialog() != true || window.Rules == null || window.Rules.Count == 0)
                return;

            await SaveRules(window.Rules);
        }

        private async void OnGroupApply(object sender, RoutedEventArgs e) =>
            await RunExclusive(GroupApplyAsync);

        private async Task GroupApplyAsync()
        {
            var window = new FormatGroupWindow { Owner = Window.GetWindow(this) };
            if (window.ShowDialog() != true || window.Rules == null || window.Rules.Count == 0)
                return;

            await SaveRules(window.Rules);
        }

        private async Task SaveRules(IEnumerable<DefaultAppRule> rules)
        {
            var list = (rules ?? Enumerable.Empty<DefaultAppRule>())
                .Where(r => r != null)
                .ToList();
            if (list.Count == 0)
                return;

            await RuleApply.SaveAndRunAsync(_host, list, "已生成 " + list.Count + " 条规则。");
            _host.Refresh();
        }

        private async void OnTestRule(object sender, RoutedEventArgs e) =>
            await RunExclusive(TestRuleAsync);

        private async Task TestRuleAsync()
        {
            if (!ConfirmDiscard("创建测试规则")) return;
            var rule = new CustomRegistryRule
            {
                Name = "测试规则(仅记录)",
                Mode = RuleMode.Monitor,
                Enabled = true,
                Action = RuleAction.LogOnly,
                OnMismatch = RuleAction.LogOnly,
                MatchType = ValueMatchType.AnyChange,
                KeyPatterns = new List<string> { @"HKEY_CURRENT_USER\Software\EverDefaultTest" }
            };

            var response = await _host.SendAsync(IpcProtocol.CommandSaveRule, RuleCodec.Serialize(rule));
            if (!response.Success)
            {
                _host.ShowWarning("无法确认测试规则已创建。\n" + response.Error);
                return;
            }

            _host.ShowInfo(
                "已创建测试规则（仅记录，不改动）。\n\n" +
                "用 regedit 或命令行在下面这个键下新建/修改任意值，几秒后即可在“活动”页看到：\n" +
                @"HKEY_CURRENT_USER\Software\EverDefaultTest\");

            _externalChange = false;
            _selectedId = rule.Id;
            Editor.LoadRule(rule);
            SyncSelection();
            _host.Refresh();
        }

        private void OnSearchChanged(object sender, TextChangedEventArgs e)
        {
            var empty = string.IsNullOrEmpty(SearchBox.Text);
            SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            ClearSearchButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            RebuildView();
            UpdateButtons();
        }

        private void OnClearSearch(object sender, RoutedEventArgs e)
        {
            SearchBox.Text = string.Empty;
            SearchBox.Focus();
        }

        public void FocusSearch()
        {
            SearchBox.Focus();
            SearchBox.SelectAll();
        }

        private void OnFilterChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_suppressFilter)
                return;

            RebuildView();
            UpdateButtons();
        }

        private void OnMoreClick(object sender, RoutedEventArgs e)
        {
            var menu = MoreButton.ContextMenu;
            if (menu == null)
                return;

            menu.PlacementTarget = MoreButton;
            menu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            menu.IsOpen = true;
        }

        private void OnListDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (CurrentRule() != null)
                Editor.FocusName();
        }

        private void OnPageKeyDown(object sender, KeyEventArgs e)
        {
            if (_busy) return;
            if (e.Key == Key.N && Keyboard.Modifiers == ModifierKeys.Control)
            {
                OnNew(this, new RoutedEventArgs());
                e.Handled = true;
                return;
            }

            if (e.Key == Key.S && Keyboard.Modifiers == ModifierKeys.Control)
            {
                if (Editor.CanSave && Editor.HasDraft)
                    OnEditorSave(this, EventArgs.Empty);
                e.Handled = true;
                return;
            }

            if (e.Key == Key.Delete
                && RulesList.IsKeyboardFocusWithin
                && DeleteButton.IsEnabled)
            {
                OnDelete(this, new RoutedEventArgs());
                e.Handled = true;
            }
        }

        private void OnOpenSettings(object sender, RoutedEventArgs e)
        {
            _host.Navigate("settings");
        }

        private void OnStartService(object sender, RoutedEventArgs e)
        {
            ServiceConnector.TryStart(_host);
        }
    }
}
