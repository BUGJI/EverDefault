using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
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
        private readonly DesktopRows<ProtectionItem> _viewItems = new DesktopRows<ProtectionItem>();
        private readonly ProtectionListSearch _search = new ProtectionListSearch();
        private ProtectionPauseIndex _status;
        private Guid? _selectedItemId;
        private bool _hasSnapshot;
        private List<ProtectionItem> _allItems = new List<ProtectionItem>();
        private List<RuleRow> _lastRules;
        private bool _serviceRunning;
        private string _filterTag = "all";

        public ProtectionPage(IAppHost host)
        {
            _host = host;
            InitializeComponent();
            ProtectionList.ItemsSource = _viewItems;
            _status = new ProtectionPauseIndex(_allItems, DateTime.UtcNow);
            FilterAll.IsChecked = true;
        }

        public void ApplySnapshot(RefreshSnapshot snapshot)
        {
            bool serviceChanged = !_hasSnapshot || _serviceRunning != snapshot.ServiceRunning;
            _hasSnapshot = true;
            _serviceRunning = snapshot.ServiceRunning;
            bool rulesChanged = snapshot.Rules != null && !ReferenceEquals(snapshot.Rules, _lastRules);
            if (rulesChanged)
            {
                _allItems = ProtectionBuilder.BuildItems(snapshot.Rules.Select(r => r.Rule));
                _status = new ProtectionPauseIndex(_allItems, DateTime.UtcNow);
                _lastRules = snapshot.Rules;
            }

            bool statusChanged = !rulesChanged && _status.Refresh(DateTime.UtcNow);
            if (rulesChanged || statusChanged)
            {
                UpdateCounts();
                // Status properties notify their bindings. Only a status-filtered
                // view can change its membership when the clock passes a deadline.
                if (rulesChanged || _filterTag == "paused" || _filterTag == "active")
                    ApplyFilter(statusChanged);
            }
            if (rulesChanged || serviceChanged || statusChanged) UpdateActionButtons();
            if (!serviceChanged) return;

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
        }

        private void UpdateActionButtons()
        {
            var canPause = _serviceRunning && _status.Active + _status.Paused > 0;
            PauseAllButton.IsEnabled = canPause;
            PauseAllMenuButton.IsEnabled = canPause;
            ResumeAllButton.IsEnabled = _serviceRunning && _status.Paused > 0;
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

        private void UpdateCounts()
        {
            FilterAll.Content = "全部 " + _allItems.Count;
            FilterActive.Content = "保护中 " + _status.Active;
            FilterPaused.Content = "已暂停 " + _status.Paused;
            FilterDisabled.Content = "已停用 " + _status.Disabled;
        }

        private void ApplyFilter(bool statusChanged = false)
        {
            var filtered = _search.Filter(_allItems, SearchBox.Text, _filterTag, statusChanged);
            var selected = ProtectionList.SelectedItem as ProtectionItem;
            if (selected != null) _selectedItemId = selected.PrimaryId;
            if (_viewItems.ReplaceWith(filtered) && _selectedItemId.HasValue)
                ProtectionList.SelectedItem = filtered.Find(item => item.PrimaryId == _selectedItemId.Value);

            string hintText;
            if (_allItems.Count == 0)
                hintText = "还没有保护项。";
            else if (filtered.Count == 0)
                hintText = "没有匹配的保护项。";
            else
                hintText = string.Empty;

            EmptyHint.Text = hintText;
            EmptyHint.Visibility = string.IsNullOrEmpty(hintText) ? Visibility.Collapsed : Visibility.Visible;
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

            await SaveAndApplyAsync(window.Rules, "已保护当前默认程序。");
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

            await SaveAndApplyAsync(window.Rules, "已保护这个文件类型。");
        }

        private async void OnAddNameSpace(object sender, RoutedEventArgs e)
        {
            await AddViaEditor(RuleModule.NameSpace);
        }

        private async Task AddViaEditor(RuleModule module)
        {
            if (!_serviceRunning)
                return;

            var window = new RuleEditorWindow(_host, module)
            {
                Owner = Window.GetWindow(this)
            };

            if (window.ShowDialog() != true || window.Rules == null || window.Rules.Count == 0)
                return;

            await SaveAndApplyAsync(window.Rules, "已添加保护。");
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

                await SaveChangesAsync(changed, item.Rules, enabled ? "已启用保护。" : "已停用保护。");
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

            await SaveChangesAsync(rules, item.Rules, "已恢复保护。");
        }

        private async void OnEdit(object sender, RoutedEventArgs e)
        {
            var item = GetItem(sender);
            if (item == null || item.Rules.Count == 0)
                return;

            var target = item.DirectEditTarget;
            if (target != null)
            {
                await EditRuleAsync(target);
                return;
            }

            // The card summarizes several rules, but an editor owns one specific ID.
            CreateRuleChoiceMenu(item, (FrameworkElement)sender).IsOpen = true;
        }

        internal ContextMenu CreateRuleChoiceMenu(ProtectionItem item, FrameworkElement anchor)
        {
            var menu = new ContextMenu
            {
                PlacementTarget = anchor,
                Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom,
                MaxHeight = 420,
                ItemsSource = item.EditChoices(),
                Template = (ControlTemplate)FindResource("RuleChoiceMenuTemplate"),
                ItemsPanel = (ItemsPanelTemplate)FindResource("RuleChoicePanel"),
                ItemContainerStyle = (Style)FindResource("RuleChoiceStyle")
            };
            menu.AddHandler(MenuItem.ClickEvent, new RoutedEventHandler(OnChooseRule));
            return menu;
        }

        private async void OnChooseRule(object sender, RoutedEventArgs e)
        {
            if ((e.OriginalSource as MenuItem)?.Header is RuleRow row)
                await EditRuleAsync(row.Rule);
        }

        private async Task EditRuleAsync(RuleBase target)
        {
            if (!IsCurrent(target))
            {
                _host.ShowWarning("规则已变化或后台已断开，请刷新后重新选择。");
                return;
            }

            var window = new RuleEditorWindow(_host, target.Module, target)
            {
                Owner = Window.GetWindow(this),
                ExistingStillCurrent = () => IsCurrent(target)
            };

            if (window.ShowDialog() != true || window.Rules == null || window.Rules.Count == 0)
                return;

            await SaveAndApplyAsync(window.Rules, "已更新保护。", target);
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
            var changed = minutes > 0
                ? ProtectionCommands.PauseRules(item.Rules, DateTime.UtcNow.AddMinutes(minutes))
                : ProtectionCommands.ResumeRules(item.Rules);
            if (changed.Count == 0) return;

            var message = minutes > 0
                ? "已暂停 " + DescribeDuration(minutes) + "，到时会自动恢复。"
                : "已恢复保护。";
            await SaveChangesAsync(changed, item.Rules, message);
        }

        private async void OnPauseAll(object sender, RoutedEventArgs e)
        {
            await PauseAll(60);
        }

        private async void OnPauseAllFor(object sender, RoutedEventArgs e)
        {
            await PauseAll(MinutesFrom(sender));
        }

        private async Task PauseAll(int minutes)
        {
            if (_allItems.Count == 0 || minutes <= 0)
                return;

            var until = DateTime.UtcNow.AddMinutes(minutes);
            var originals = CurrentRules();
            var rules = ProtectionCommands.PauseRules(originals, until);

            if (rules.Count == 0)
                return;

            await SaveChangesAsync(rules, originals, "已暂停全部保护 " + DescribeDuration(minutes) + "，到时会自动恢复。");
        }

        private async void OnResumeAll(object sender, RoutedEventArgs e)
        {
            var originals = CurrentRules();
            var rules = ProtectionCommands.ResumeRules(originals);

            if (rules.Count == 0)
                return;

            await SaveChangesAsync(rules, originals, "已恢复全部保护。");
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

            if (!_host.Confirm(item.DeletePrompt(), item.DeleteLabel, true))
                return;

            if (!_serviceRunning || !ProtectionEdits.StillCurrent(item.Rules, _lastRules))
            {
                _host.ShowWarning("保护项在确认期间发生变化，未删除。请核对最新内容后重试。");
                return;
            }

            var response = await ConditionalRules.DeleteAsync(_host, item.Rules);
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

        private async Task SaveAndApplyAsync(IEnumerable<RuleBase> rules, string message, RuleBase original = null)
        {
            await RuleApply.SaveAndRunAsync(_host, rules, message,
                expected: original == null ? null : new[] { original });
            _host.Refresh();
        }

        private async Task SaveChangesAsync(List<RuleBase> changes, IEnumerable<RuleBase> originals, string message)
        {
            var response = await ProtectionEdits.SaveAsync(_host, changes, originals);
            _host.Refresh();
            if (response.Success)
                _host.ShowInfo(message);
            else
                _host.ShowWarning("保存失败：" + response.Error);
        }
    }

    internal static class ProtectionEdits
    {
        // Pause/resume can skip a subset of the group. Pair only the affected rules
        // with their displayed versions, never with a newer polling snapshot.
        internal static Task<IpcResponse> SaveAsync(
            IAppConnection host, List<RuleBase> changes, IEnumerable<RuleBase> originals)
        {
            var byId = new Dictionary<Guid, RuleBase>();
            foreach (var original in originals)
            {
                if (byId.ContainsKey(original.Id))
                    return Task.FromResult(IpcResponse.Fail("保护项编号重复，请核对规则。"));
                byId.Add(original.Id, original);
            }
            var expected = new List<RuleBase>(changes.Count);
            foreach (var change in changes)
            {
                if (!byId.TryGetValue(change.Id, out var original))
                    return Task.FromResult(IpcResponse.Fail("保护项已变化，请刷新后重试。"));
                byId.Remove(change.Id);
                expected.Add(original);
            }
            return ConditionalRules.SaveAsync(host, changes, expected);
        }

        internal static bool StillCurrent(IEnumerable<RuleBase> expected, IEnumerable<RuleRow> rows)
        {
            if (rows == null) return false;
            var remaining = new Dictionary<Guid, RuleBase>();
            foreach (var rule in expected)
            {
                if (remaining.ContainsKey(rule.Id)) return false;
                remaining.Add(rule.Id, rule);
            }
            foreach (var row in rows)
            {
                if (!remaining.TryGetValue(row.Rule.Id, out var original)) continue;
                if (!RuleDraft.StillCurrent(original, row.Rule, true)) return false;
                remaining.Remove(row.Rule.Id);
                if (remaining.Count == 0) return true;
            }
            return false;
        }
    }
}
