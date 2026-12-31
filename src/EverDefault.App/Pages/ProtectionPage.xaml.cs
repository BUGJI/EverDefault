using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using EverDefault.App.Services;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App
{
    /// <summary>The friendly "my protections" list, grouped by application.</summary>
    public partial class ProtectionPage : UserControl, IAppPage
    {
        private readonly IAppHost _host;
        private List<ProtectionItem> _allItems = new List<ProtectionItem>();
        private List<RuleRow> _lastRules;
        private bool _serviceRunning;
        private string _filterTag = "all";

        public ProtectionPage(IAppHost host)
        {
            _host = host;
            InitializeComponent();
            FilterAll.IsChecked = true;
        }

        public void ApplySnapshot(RefreshSnapshot snapshot)
        {
            _serviceRunning = snapshot.ServiceRunning;

            if (snapshot.Rules != null && !ReferenceEquals(snapshot.Rules, _lastRules))
            {
                _lastRules = snapshot.Rules;
                _allItems = ProtectionBuilder.BuildItems(snapshot.Rules.Select(r => r.Rule));
                ApplyFilter();
            }
            else if (_allItems.Count > 0)
            {
                // Pause deadlines expire without the rule list changing; refresh the chips/buttons.
                var before = string.Join("|", _allItems.Select(i =>
                    i.Enabled + ":" + i.Paused + ":" + i.StatusShort));
                foreach (var item in _allItems)
                    ProtectionBuilder.ApplyStatus(item);
                var after = string.Join("|", _allItems.Select(i =>
                    i.Enabled + ":" + i.Paused + ":" + i.StatusShort));
                if (!string.Equals(before, after, StringComparison.Ordinal))
                    ApplyFilter();
            }

            ProtectCurrentButton.IsEnabled = _serviceRunning;
            AddMenuButton.IsEnabled = _serviceRunning;
            AddAppMenuItem.IsEnabled = _serviceRunning;
            AddFileTypeMenuItem.IsEnabled = _serviceRunning;
            AddNameSpaceMenuItem.IsEnabled = _serviceRunning;
            ProtectionList.IsEnabled = _serviceRunning;
            SearchBox.IsEnabled = _serviceRunning;
            FilterAll.IsEnabled = _serviceRunning;
            FilterActive.IsEnabled = _serviceRunning;
            FilterPaused.IsEnabled = _serviceRunning;
            FilterDisabled.IsEnabled = _serviceRunning;
            UpdateActionButtons();
        }

        private void UpdateActionButtons()
        {
            var canPause = _serviceRunning && _allItems.Any(i => i.Enabled);
            PauseAllButton.IsEnabled = canPause;
            PauseAllMenuButton.IsEnabled = canPause;
            ResumeAllButton.IsEnabled = _serviceRunning && _allItems.Any(i => i.Paused);
        }

        private void OnSearchChanged(object sender, TextChangedEventArgs e)
        {
            var empty = string.IsNullOrEmpty(SearchBox.Text);
            SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            ClearSearchButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            ApplyFilter();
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

        private void OnFilterClick(object sender, RoutedEventArgs e)
        {
            var chip = sender as FrameworkElement;
            _filterTag = chip == null ? "all" : (chip.Tag as string ?? "all");
            ApplyFilter();
        }

        private void OnAddMenu(object sender, RoutedEventArgs e)
        {
            var button = sender as FrameworkElement;
            if (button == null || button.ContextMenu == null || !button.IsEnabled)
                return;

            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            button.ContextMenu.IsOpen = true;
        }

        private void ApplyFilter()
        {
            var query = (SearchBox.Text ?? string.Empty).Trim();
            var tag = _filterTag ?? "all";

            // Keep the chip counts in sync with the live list, independent of the current filter.
            var activeCount = _allItems.Count(i => i.Enabled && !i.Paused);
            var pausedCount = _allItems.Count(i => i.Enabled && i.Paused);
            var disabledCount = _allItems.Count(i => !i.Enabled);
            FilterAll.Content = "全部 " + _allItems.Count;
            FilterActive.Content = "保护中 " + activeCount;
            FilterPaused.Content = "已暂停 " + pausedCount;
            FilterDisabled.Content = "已停用 " + disabledCount;

            var filtered = _allItems.Where(x => Matches(x, query, tag)).ToList();
            ProtectionList.ItemsSource = filtered;

            string hintText;
            if (_allItems.Count == 0)
                hintText = "还没有保护项。";
            else if (filtered.Count == 0)
                hintText = "没有匹配的保护项。";
            else
                hintText = string.Empty;

            EmptyHint.Text = hintText;
            EmptyHint.Visibility = string.IsNullOrEmpty(hintText) ? Visibility.Collapsed : Visibility.Visible;

            UpdateActionButtons();
        }

        private static bool Matches(ProtectionItem item, string query, string tag)
        {
            if (query.Length > 0
                && !SearchText.Matches(item.Title, query)
                && !SearchText.Matches(item.Subtitle, query)
                && !SearchText.Matches(item.ModuleText, query))
                return false;

            if (tag == "active")
                return item.Enabled && !item.Paused;
            if (tag == "paused")
                return item.Enabled && item.Paused;
            if (tag == "disabled")
                return !item.Enabled;
            return true;
        }

        private async void OnProtectCurrent(object sender, RoutedEventArgs e)
        {
            if (!_serviceRunning)
                return;

            var window = new AdoptDefaultsWindow(CurrentRules())
            {
                Owner = Window.GetWindow(this)
            };

            if (window.ShowDialog() != true || window.Rules == null || window.Rules.Count == 0)
                return;

            await SaveRules(window.Rules, "已保护当前默认程序。", apply: true);
        }

        private async void OnAddDefaultApp(object sender, RoutedEventArgs e)
        {
            await AddViaEditor(RuleModule.DefaultApp);
        }

        private async void OnAddFileType(object sender, RoutedEventArgs e)
        {
            if (!_serviceRunning)
                return;

            var window = new ProtectFileTypeWindow { Owner = Window.GetWindow(this) };
            if (window.ShowDialog() != true || window.Rules == null || window.Rules.Count == 0)
                return;

            await SaveRules(window.Rules, "已保护这个文件类型。", apply: true);
        }

        private async void OnAddNameSpace(object sender, RoutedEventArgs e)
        {
            await AddViaEditor(RuleModule.NameSpace);
        }

        private async System.Threading.Tasks.Task AddViaEditor(RuleModule module)
        {
            if (!_serviceRunning)
                return;

            var window = new RuleEditorWindow(_host, module)
            {
                Owner = Window.GetWindow(this)
            };

            if (window.ShowDialog() != true || window.Rules == null || window.Rules.Count == 0)
                return;

            await SaveRules(window.Rules, "已添加保护。", apply: true);
        }

        private async void OnToggle(object sender, RoutedEventArgs e)
        {
            var check = sender as CheckBox;
            var item = check == null ? null : check.DataContext as ProtectionItem;
            if (item == null)
                return;

            if (!check.IsEnabled)
                return;

            var enabled = check.IsChecked == true;
            check.IsEnabled = false;
            try
            {
                var changed = RuleClone.CloneAll(item.Rules);
                foreach (var rule in changed)
                    rule.Enabled = enabled;

                await SaveRules(changed, enabled ? "已启用保护。" : "已停用保护。");
            }
            finally
            {
                // Keep the binding alive on failure. A successful poll supplies the new state.
                check.GetBindingExpression(CheckBox.IsCheckedProperty)?.UpdateTarget();
                check.IsEnabled = true;
            }
        }

        private void OnMore(object sender, RoutedEventArgs e)
        {
            var button = sender as FrameworkElement;
            if (button == null || button.ContextMenu == null)
                return;

            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            button.ContextMenu.DataContext = button.DataContext;
            button.ContextMenu.IsOpen = true;
        }

        private void OnPauseAllMenu(object sender, RoutedEventArgs e)
        {
            var button = sender as FrameworkElement;
            if (button == null || button.ContextMenu == null || !button.IsEnabled)
                return;

            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            button.ContextMenu.IsOpen = true;
        }

        private async void OnResumeItem(object sender, RoutedEventArgs e)
        {
            var item = GetItem(sender);
            if (item == null)
                return;

            var rules = ProtectionCommands.ResumeRules(item.Rules);
            if (rules.Count == 0)
                return;

            await SaveRules(rules, "已恢复保护。");
        }

        private async void OnEdit(object sender, RoutedEventArgs e)
        {
            var item = GetItem(sender);
            if (item == null || item.Rules.Count == 0)
                return;

            var target = item.Rules[0];
            var window = new RuleEditorWindow(_host, item.Module, target)
            {
                Owner = Window.GetWindow(this),
                ExistingStillCurrent = () => IsCurrent(target)
            };

            if (window.ShowDialog() != true || window.Rules == null || window.Rules.Count == 0)
                return;

            await SaveRules(window.Rules, "已更新保护。", apply: true);
        }

        private bool IsCurrent(RuleBase target)
        {
            return RuleDraft.StillCurrent(target, RuleDraft.FindRow(_lastRules, target.Id)?.Rule, _serviceRunning);
        }

        private async void OnPauseItemFor(object sender, RoutedEventArgs e)
        {
            var item = GetItem(sender);
            if (item == null)
                return;

            var minutes = MinutesFrom(sender);
            var until = minutes > 0 ? DateTime.UtcNow.AddMinutes(minutes) : (DateTime?)null;
            var changed = RuleClone.CloneAll(item.Rules);
            foreach (var rule in changed)
                rule.PausedUntilUtc = until;

            var message = minutes > 0
                ? "已暂停 " + DescribeDuration(minutes) + "，到时会自动恢复。"
                : "已恢复保护。";
            await SaveRules(changed, message);
        }

        private async void OnPauseAll(object sender, RoutedEventArgs e)
        {
            await PauseAll(60);
        }

        private async void OnPauseAllFor(object sender, RoutedEventArgs e)
        {
            await PauseAll(MinutesFrom(sender));
        }

        private async System.Threading.Tasks.Task PauseAll(int minutes)
        {
            if (_allItems.Count == 0 || minutes <= 0)
                return;

            var until = DateTime.UtcNow.AddMinutes(minutes);
            var rules = ProtectionCommands.PauseRules(
                _allItems.SelectMany(item => item.Rules), until);

            if (rules.Count == 0)
                return;

            await SaveRules(rules, "已暂停全部保护 " + DescribeDuration(minutes) + "，到时会自动恢复。");
        }

        private async void OnResumeAll(object sender, RoutedEventArgs e)
        {
            var rules = ProtectionCommands.ResumeRules(
                _allItems.SelectMany(item => item.Rules));

            if (rules.Count == 0)
                return;

            await SaveRules(rules, "已恢复全部保护。");
        }

        private static int MinutesFrom(object sender)
        {
            var menu = sender as MenuItem;
            var raw = menu == null ? null : menu.Tag as string;
            int minutes;
            return int.TryParse(raw, out minutes) ? minutes : 60;
        }

        private static string DescribeDuration(int minutes)
        {
            if (minutes == 15)
                return "15 分钟";
            if (minutes == 60)
                return "1 小时";
            if (minutes == 480)
                return "8 小时";
            return minutes + " 分钟";
        }

        private async void OnStop(object sender, RoutedEventArgs e)
        {
            var item = GetItem(sender);
            if (item == null)
                return;

            if (!_host.Confirm("删除保护「" + item.Title + "」？\n之后其他程序修改它时不会再被改回。",
                    "删除保护", true))
                return;

            if (!item.Rules.All(IsCurrent))
            {
                _host.ShowWarning("保护项在确认期间发生变化，未删除。请核对最新内容后重试。");
                return;
            }

            var ids = item.Rules.Select(r => r.Id.ToString()).ToList();
            var response = await _host.SendAsync(IpcProtocol.CommandDeleteRules, ids);
            if (!response.Success)
                _host.ShowWarning("保护项没能删除：" + response.Error);
            else
                _host.ShowInfo("已删除保护。");

            _host.Refresh();
        }

        private ProtectionItem GetItem(object sender)
        {
            var element = sender as FrameworkElement;
            return element == null ? null : element.DataContext as ProtectionItem;
        }

        private List<RuleBase> CurrentRules()
        {
            var list = new List<RuleBase>();
            foreach (var item in _allItems)
                list.AddRange(item.Rules);
            return list;
        }

        private async System.Threading.Tasks.Task<bool> SaveRules(
            IEnumerable<RuleBase> rules, string successMessage, bool refresh = true, bool apply = false)
        {
            var list = (rules ?? Enumerable.Empty<RuleBase>())
                .Where(r => r != null)
                .ToList();
            if (list.Count == 0)
                return true;

            if (apply)
            {
                var outcome = await RuleApply.SaveAndRunAsync(_host, list, successMessage);
                if (refresh)
                    _host.Refresh();

                return outcome.Saved;
            }

            IpcResponse response;
            try
            {
                var payload = list.Select(RuleCodec.Serialize).ToList();
                response = await _host.SendAsync(IpcProtocol.CommandSaveRules, payload)
                           ?? IpcResponse.Fail("未收到保存结果。");
            }
            catch (Exception ex)
            {
                response = IpcResponse.Fail(ex.Message);
            }

            if (refresh)
                _host.Refresh();

            if (!response.Success)
            {
                _host.ShowWarning("保存失败：" + response.Error);
                return false;
            }

            if (!string.IsNullOrEmpty(successMessage))
                _host.ShowInfo(successMessage);

            return true;
        }
    }
}
