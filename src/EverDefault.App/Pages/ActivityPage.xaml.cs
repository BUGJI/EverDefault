using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;
using System.Windows.Threading;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App
{
    /// <summary>A plain-language history of blocked changes.</summary>
    public partial class ActivityPage : UserControl, IAppPage
    {
        private readonly IAppHost _host;
        private List<ActivityItem> _items = new List<ActivityItem>();
        private Dictionary<Guid, RuleBase> _rules = new Dictionary<Guid, RuleBase>();
        private List<RuleRow> _lastRules;
        private string _filter = "all";
        private int _pendingCount;
        private ActivityItem _highlighted;
        private const string EmptyNoActivityText = "还没有活动。保护生效后，这里会显示每一次拦截。";
        private readonly DispatcherTimer _highlightTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(2.5)
        };

        public ActivityPage(IAppHost host)
        {
            _host = host;
            InitializeComponent();
            UpdateFilterButtons();
            _highlightTimer.Tick += (s, e) =>
            {
                _highlightTimer.Stop();
                if (_highlighted != null)
                {
                    _highlighted.IsHighlighted = false;
                    _highlighted = null;
                }
            };
        }

        public void ApplySnapshot(RefreshSnapshot snapshot)
        {
            var logsChanged = snapshot.Logs != null && !ReferenceEquals(snapshot.Logs, _items);
            if (logsChanged)
            {
                var oldMax = _items.Count == 0 ? long.MinValue : _items.Max(i => i.Id);
                var newCount = snapshot.Logs.Count(i => i.Id > oldMax);
                _items = snapshot.Logs;

                if (ActivityList.ItemsSource != null && newCount > 0 && !IsAtTop())
                {
                    _pendingCount += newCount;
                    UpdatePendingButton();
                }
                else
                {
                    _pendingCount = 0;
                    UpdatePendingButton();
                    ApplyFilter();
                }
            }

            if (snapshot.Rules != null && !ReferenceEquals(snapshot.Rules, _lastRules))
            {
                _lastRules = snapshot.Rules;
                _rules = snapshot.Rules
                    .GroupBy(r => r.Rule.Id)
                    .ToDictionary(g => g.Key, g => g.First().Rule);
            }

            ClearButton.IsEnabled = snapshot.ServiceRunning && _items.Count > 0;
            SearchBox.IsEnabled = snapshot.ServiceRunning;
            ClearSearchButton.IsEnabled = snapshot.ServiceRunning;
            Hint.Text = snapshot.ServiceRunning
                ? "EverDefault 每次改回设置都会记在这里。"
                : "后台服务未运行，以下为上次读取到的记录。";

            if (!logsChanged && ActivityList.ItemsSource == null)
                ApplyFilter();
        }

        public void SetFilter(string filter)
        {
            _filter = string.IsNullOrWhiteSpace(filter) ? "all" : filter;
            ClearPending();
            UpdateFilterButtons();
            ApplyFilter();
        }

        private void OnSearchChanged(object sender, TextChangedEventArgs e)
        {
            var empty = string.IsNullOrEmpty(SearchBox.Text);
            SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            ClearSearchButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            ClearPending();
            ApplyFilter();
        }

        private void ClearPending()
        {
            _pendingCount = 0;
            UpdatePendingButton();
        }

        private void UpdatePendingButton()
        {
            if (NewActivityButton == null)
                return;

            NewActivityButton.Content = _pendingCount > 0
                ? "有 " + _pendingCount + " 条新活动，点击查看"
                : "有新活动，点击刷新";
            NewActivityButton.Visibility = _pendingCount > 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        private void OnShowPending(object sender, RoutedEventArgs e)
        {
            ClearPending();
            ApplyFilter();
            ScrollToTop();
        }

        private bool IsAtTop()
        {
            var viewer = FindScrollViewer(ActivityList);
            return viewer == null || viewer.VerticalOffset <= 0.5;
        }

        private void ScrollToTop()
        {
            Dispatcher.BeginInvoke(new Action(() =>
            {
                var viewer = FindScrollViewer(ActivityList);
                if (viewer != null)
                    viewer.ScrollToTop();
            }), DispatcherPriority.Background);
        }

        private static ScrollViewer FindScrollViewer(DependencyObject root)
        {
            if (root == null)
                return null;

            var count = VisualTreeHelper.GetChildrenCount(root);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(root, i);
                var viewer = child as ScrollViewer;
                if (viewer != null)
                    return viewer;
                viewer = FindScrollViewer(child);
                if (viewer != null)
                    return viewer;
            }

            return null;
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

        private async void OnClear(object sender, RoutedEventArgs e)
        {
            if (_items.Count == 0)
                return;

            if (!_host.Confirm("清空全部 " + _items.Count + " 条活动记录？此操作不可恢复。\n"
                               + "这不会影响正在生效的保护规则。", "清空记录", true))
                return;

            var response = await _host.SendAsync(IpcProtocol.CommandClearLog);
            if (!response.Success)
            {
                _host.ShowWarning("清空失败：" + response.Error);
                return;
            }

            _items = new List<ActivityItem>();
            ClearPending();
            ActivityList.ItemsSource = null;
            ClearButton.IsEnabled = false;
            EmptyHint.Text = EmptyNoActivityText;
            EmptyHint.Visibility = Visibility.Visible;
            _host.ShowInfo("已清空活动记录。");
            _host.Refresh();
        }

        public void Highlight(Guid? ruleId)
        {
            if (!ruleId.HasValue)
                return;

            var item = _items.FirstOrDefault(i => i.RuleId == ruleId.Value);
            if (item == null)
                return;

            ClearPending();
            _filter = "all";
            UpdateFilterButtons();
            if (SearchBox.Text.Length > 0)
                SearchBox.Text = string.Empty;
            else
                ApplyFilter();

            if (_highlighted != null)
                _highlighted.IsHighlighted = false;
            _highlighted = item;
            item.IsHighlighted = true;
            _highlightTimer.Stop();
            _highlightTimer.Start();

            Dispatcher.BeginInvoke(new Action(() =>
            {
                ActivityList.ScrollIntoView(item);
            }), DispatcherPriority.Background);
        }

        private void OnFilter(object sender, RoutedEventArgs e)
        {
            var button = sender as ToggleButton;
            _filter = button == null ? "all" : (button.Tag as string ?? "all");
            ClearPending();
            UpdateFilterButtons();
            ApplyFilter();
        }

        private void UpdateFilterButtons()
        {
            StyleButton(AllButton, _filter == "all");
            StyleButton(BlockedButton, _filter == "blocked");
            StyleButton(FailedButton, _filter == "failed");
        }

        private static void StyleButton(ToggleButton button, bool selected)
        {
            button.IsChecked = selected;
        }

        private void ApplyFilter()
        {
            IEnumerable<ActivityItem> filtered = _items;
            if (_filter == "blocked")
                filtered = filtered.Where(i => i.IsBlocked);
            else if (_filter == "failed")
                filtered = filtered.Where(i => i.IsFailed);

            var query = (SearchBox.Text ?? string.Empty).Trim();
            if (query.Length > 0)
            {
                filtered = filtered.Where(i =>
                    SearchText.Matches(i.Title, query)
                    || SearchText.Matches(i.Detail, query)
                    || SearchText.Matches(i.RuleName, query)
                    || SearchText.Matches(i.RawDetail, query));
            }

            var list = filtered.ToList();
            ActivityList.ItemsSource = CompressDuplicates(list);

            var hint = list.Count == 0
                ? (_filter == "all" && query.Length == 0
                    ? EmptyNoActivityText
                    : "没有匹配的活动记录，试试其他关键词或筛选条件。")
                : string.Empty;
            EmptyHint.Text = hint;
            EmptyHint.Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;
        }

        /// <summary>
        /// Collapses identical records raised together (same rule, minute and message) into one row
        /// with a "×N" badge instead of filling the whole page with duplicates.
        /// </summary>
        private static List<ActivityItem> CompressDuplicates(List<ActivityItem> items)
        {
            var display = new List<ActivityItem>(items.Count);
            var groups = new Dictionary<string, ActivityItem>(StringComparer.Ordinal);
            foreach (var item in items)
            {
                if (item == null)
                    continue;

                var key = (item.RuleId.HasValue ? item.RuleId.Value.ToString("N") : string.Empty)
                          + "|" + (item.TimeText ?? string.Empty)
                          + "|" + (item.Title ?? string.Empty)
                          + "|" + (item.Detail ?? string.Empty)
                          + "|" + (item.RawDetail ?? string.Empty)
                          + "|" + item.FilterKey
                          + "|" + (item.IsLogged ? "1" : "0");

                ActivityItem first;
                if (groups.TryGetValue(key, out first))
                {
                    first.DuplicateCount = first.DuplicateCount + 1;
                }
                else
                {
                    item.DuplicateCount = 1;
                    groups[key] = item;
                    display.Add(item);
                }
            }

            return display;
        }

        private async void OnAdjust(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var item = button == null ? null : button.DataContext as ActivityItem;
            if (item == null || !item.RuleId.HasValue)
                return;

            RuleBase rule;
            if (!_rules.TryGetValue(item.RuleId.Value, out rule))
                return;

            var window = new RuleEditorWindow(_host, rule.Module, rule)
            {
                Owner = Window.GetWindow(this)
            };

            if (window.ShowDialog() != true || window.Rules == null || window.Rules.Count == 0)
                return;

            var outcome = await RuleApply.SaveAndRunAsync(_host, window.Rules, "已更新保护。");
            if (!outcome.Saved)
                return;

            _host.Refresh();
        }
    }
}
