using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Microsoft.Win32;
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
        private readonly ActivitySearch _search = new ActivitySearch();
        private DispatcherOperation _pendingScroll;
        private List<ActivityItem> _items = new List<ActivityItem>();
        private Dictionary<Guid, RuleBase> _rules = new Dictionary<Guid, RuleBase>();
        private List<RuleRow> _lastRules;
        private string _filter = "all";
        private int _pendingCount;
        private int _logGeneration;
        private int _logRetentionRevision;
        private DateTime? _displayedSignalLocal;
        private bool _clearing;
        private bool _exporting;
        private List<ActivityItem> _visible = new List<ActivityItem>();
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
            if (snapshot.NewSession || snapshot.LogReset ||
                (snapshot.Status != null && (snapshot.Status.LogGeneration != _logGeneration ||
                                            snapshot.Status.LogRetentionRevision != _logRetentionRevision)))
            {
                _logGeneration = snapshot.Status?.LogGeneration ?? 0;
                _logRetentionRevision = snapshot.Status?.LogRetentionRevision ?? 0;
                _lastRules = null;
                _rules = new Dictionary<Guid, RuleBase>();
                _items = new List<ActivityItem>();
                ActivityList.ItemsSource = null;
                ClearPending();
            }

            var logsChanged = snapshot.Logs != null && !ReferenceEquals(snapshot.Logs, _items);
            if (logsChanged)
            {
                var oldMax = _items.Count == 0 ? long.MinValue : _items.Max(i => i.Id);
                var newCount = snapshot.Logs.Count(i => i.Id > oldMax);
                _items = snapshot.Logs;

                if (ActivityList.ItemsSource != null && (newCount > 0 || _pendingCount > 0)
                    && _items.Count > 0 && !IsAtTop())
                {
                    _pendingCount += newCount;
                    UpdatePendingButton();
                }
                else
                {
                    ClearPending();
                    ApplyFilter();
                }
            }

            if (snapshot.Rules != null && !ReferenceEquals(snapshot.Rules, _lastRules))
            {
                _lastRules = snapshot.Rules;
                _rules = new Dictionary<Guid, RuleBase>(_lastRules.Count);
                foreach (var row in _lastRules)
                    if (!_rules.ContainsKey(row.Rule.Id)) _rules.Add(row.Rule.Id, row.Rule);
            }

            ClearButton.IsEnabled = !_clearing && snapshot.ServiceRunning && _items.Count > 0;
            OfflineHint.Visibility = snapshot.ServiceRunning ? Visibility.Collapsed : Visibility.Visible;
            UpdateAssociationSignal(snapshot);

            if (!logsChanged && ActivityList.ItemsSource == null)
                ApplyFilter();
        }

        private void UpdateAssociationSignal(RefreshSnapshot snapshot)
        {
            var connected = snapshot.ServiceRunning && snapshot.Status?.Running == true &&
                            !snapshot.ServiceStarting && !snapshot.RulesUnavailable && !snapshot.LogUnavailable &&
                            string.IsNullOrWhiteSpace(snapshot.StatusError);
            var local = connected ? snapshot.Status.LastAssociationSignalUtc?.ToLocalTime() : null;
            if (local == _displayedSignalLocal)
                return;

            _displayedSignalLocal = local;
            AssociationSignalHint.Text = local.HasValue
                ? "最近默认应用通知  " + local.Value.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture) +
                  "\n仅表示收到通知，处理结果以记录为准。"
                : string.Empty;
            AssociationSignalHint.Visibility = local.HasValue ? Visibility.Visible : Visibility.Collapsed;
        }

        public void SetFilter(string filter)
        {
            _filter = filter == "failed" || filter == "blocked" || filter == "logged" ? filter : "all";
            ClearPending();
            UpdateFilterButtons();
            ApplyFilter();
            ScrollToTop();
        }

        private void OnSearchKey(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key != System.Windows.Input.Key.Escape || SearchBox.Text.Length == 0) return;
            SearchBox.Clear();
            e.Handled = true;
        }

        private void OnSearchChanged(object sender, TextChangedEventArgs e)
        {
            var empty = string.IsNullOrEmpty(SearchBox.Text);
            SearchPlaceholder.Visibility = empty ? Visibility.Visible : Visibility.Collapsed;
            ClearSearchButton.Visibility = empty ? Visibility.Collapsed : Visibility.Visible;
            ClearPending();
            ApplyFilter();
            ScrollToTop();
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
            if (_pendingScroll?.Status == DispatcherOperationStatus.Pending) return;
            _pendingScroll = Dispatcher.BeginInvoke(new Action(() =>
            {
                _pendingScroll = null;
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

        private async void OnExport(object sender, RoutedEventArgs e)
        {
            if (_exporting || _visible.Count == 0) return;
            var rows = _visible;
            var picker = new SaveFileDialog
            {
                Title = "导出当前筛选的 " + rows.Count + " 条活动（含路径和原始详情，请妥善保管）",
                FileName = "EverDefault-活动-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".csv",
                Filter = "CSV 文件 (*.csv)|*.csv", DefaultExt = ".csv", OverwritePrompt = false
            };
            if (picker.ShowDialog(Window.GetWindow(this)) != true) return;

            string path = picker.FileName;
            _exporting = true;
            ExportButton.IsEnabled = false;
            try
            {
                await Task.Run(() => DesktopPageTools.Export(path, rows));
                _host.ShowInfo("已导出 " + rows.Count + " 条活动，时间使用 UTC。");
            }
            catch (Exception ex)
            {
                _host.ShowWarning("导出失败，请使用未占用的新文件名并检查目录权限。\n" + ex.Message);
            }
            finally
            {
                _exporting = false;
                ExportButton.IsEnabled = _visible.Count > 0;
            }
        }

        private async void OnClear(object sender, RoutedEventArgs e)
        {
            if (_clearing || _items.Count == 0 || !_host.ServiceRunning) return;
            if (!_host.Confirm("清空后台全部活动记录？包括当前筛选隐藏和尚未加载的记录。\n"
                               + "此操作不可恢复，保护规则会保留。", "清空记录", true)) return;
            _clearing = true;
            ClearButton.IsEnabled = false;
            try
            {
                var response = await _host.SendAsync(IpcProtocol.CommandClearLog);
                if (!response.Success)
                {
                    _host.ShowWarning("清空失败。" + response.Error);
                    return;
                }
                _items = new List<ActivityItem>();
                ClearPending();
                ApplyFilter();
                _host.ShowInfo("已清空活动记录。");
                _host.Refresh();
            }
            catch (Exception ex) { _host.ShowWarning("无法确认清空结果，请刷新。\n" + ex.Message); }
            finally
            {
                _clearing = false;
                ClearButton.IsEnabled = _host.ServiceRunning && _items.Count > 0;
            }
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
            SetFilter(button == null ? null : button.Tag as string);
        }

        private void UpdateFilterButtons()
        {
            StyleButton(AllButton, _filter == "all");
            StyleButton(BlockedButton, _filter == "blocked");
            StyleButton(FailedButton, _filter == "failed");
            StyleButton(LoggedButton, _filter == "logged");
        }

        private static void StyleButton(ToggleButton button, bool selected)
        {
            button.IsChecked = selected;
        }

        private void ApplyFilter()
        {
            var query = (SearchBox.Text ?? string.Empty).Trim();
            var list = _search.Filter(_items, _filter, query);
            if (ReferenceEquals(_visible, list) && ActivityList.ItemsSource != null) return;
            var groups = DesktopPageTools.GroupRows(list);
            _visible = list;
            ActivityList.ItemsSource = groups;
            ExportButton.IsEnabled = list.Count > 0 && !_exporting;
            ResultCount.Text = "已加载 " + _items.Count + " 条，匹配 " + list.Count + " 条"
                + (groups.Count < list.Count ? "，合并为 " + groups.Count + " 组" : "");

            var hint = list.Count == 0
                ? (_filter == "all" && query.Length == 0
                    ? EmptyNoActivityText
                    : "没有匹配的活动记录。")
                : string.Empty;
            EmptyHint.Text = hint;
            EmptyHint.Visibility = string.IsNullOrEmpty(hint) ? Visibility.Collapsed : Visibility.Visible;
        }

        private async void OnAdjust(object sender, RoutedEventArgs e)
        {
            var button = sender as Button;
            var item = button == null ? null : button.DataContext as ActivityItem;
            if (item == null || !item.RuleId.HasValue)
                return;

            RuleBase rule;
            if (!_host.ServiceRunning || !_rules.TryGetValue(item.RuleId.Value, out rule))
            {
                _host.ShowWarning("服务未连接或这条规则已移除，请刷新后再试。");
                return;
            }

            var window = new RuleEditorWindow(_host, rule.Module, rule)
            {
                Owner = Window.GetWindow(this),
                ExistingStillCurrent = () => RuleDraft.StillCurrent(rule,
                    RuleDraft.FindRow(_lastRules, rule.Id)?.Rule, _host.ServiceRunning)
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
