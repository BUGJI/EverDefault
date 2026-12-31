using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EverDefault.App.Services;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using EverDefault.Registry.Associations;

namespace EverDefault.App
{
    public partial class HomePage : UserControl, IAppPage
    {
        private readonly IAppHost _host;
        private readonly Func<string, AssociationKind, AssociationEntry> _resolve;
        private RefreshSnapshot _snapshot;
        private AppSettings _settings;
        private List<RuleRow> _lastRules;
        private List<ActivityItem> _lastLogs;
        private HomeFeedback _feedback;
        private bool _pauseBusy;
        private bool _runBusy;
        private bool _browserCovered;
        private bool _docsCovered;
        private bool _nsCovered;

        public HomePage(IAppHost host) : this(host, AssociationCatalog.Resolve) { }

        internal HomePage(IAppHost host, Func<string, AssociationKind, AssociationEntry> resolve)
        {
            _host = host;
            _resolve = resolve;
            InitializeComponent();
            ApplySnapshot(new RefreshSnapshot { ServiceStarting = true });
        }

        public void ApplySnapshot(RefreshSnapshot snapshot)
        {
            _snapshot = snapshot;
            _feedback = HomeFeedback.Describe(snapshot, DateTime.UtcNow, _feedback);
            if (snapshot?.NewSession == true || !_feedback.Connected)
            {
                _lastRules = null;
                ActionStatus.Visibility = Visibility.Collapsed;
            }

            StatusTitle.Text = _feedback.Title;
            StatusDetail.Text = _feedback.Detail;
            ModeLabel.Text = _feedback.ModeLabel;
            var tone = _feedback.ForegroundKey;
            var waiting = _feedback.Paused || (!_feedback.Connected && !_feedback.CanReconnect);
            SetTone(tone == "DangerBrush" ? "DangerSubtleBrush" :
                    tone == "SuccessBrush" ? "SuccessSubtleBrush" : "WarningSubtleBrush",
                tone, waiting ? "\uE769" : tone == "SuccessBrush" ? "\uE73E" : "\uE7BA");
            HeroCard.BorderBrush = TryFindResource(_feedback.HasConflicts && _feedback.MonitoringEnabled
                && !_feedback.Paused ? "WarningBrush" : "CardBorderBrush") as Brush;
            ReconnectButton.Visibility = _feedback.CanReconnect ? Visibility.Visible : Visibility.Collapsed;
            ProtectionActions.Visibility = _feedback.Connected ? Visibility.Visible : Visibility.Collapsed;
            UpdateActions();

            // A missing status is not a measured zero, and a historical failure
            // count does not establish whether a rule is currently failing.
            var status = _feedback.Connected ? snapshot.Status : null;
            ObservedText.Text = status?.ObservedCount.ToString() ?? "—";
            BlockedText.Text = status?.BlockedCount.ToString() ?? "—";
            FailedText.Text = status?.FailedCount.ToString() ?? "—";
            FailedCard.Visibility = status?.FailedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            if (status?.FailedCount > 0)
                FailedAlertText.Text = "本次后台启动以来记录了 " + status.FailedCount + " 次失败。";

            ConflictCard.Visibility = _feedback.HasConflicts ? Visibility.Visible : Visibility.Collapsed;
            if (_feedback.HasConflicts)
                ConflictText.Text = _feedback.Conflicting > 0
                    ? "有 " + _feedback.Conflicting + " 条已启用的规则存在冲突，暂时不会生效。"
                    : "检测到规则冲突，请核对保护设置。";

            if (!_feedback.RulesReady)
            {
                // Never show a previous session's coverage while disconnected.
                _lastRules = null;
                RecommendSection.Visibility = RecommendDoneCard.Visibility = Visibility.Collapsed;
                BrowserButton.IsEnabled = DocsButton.IsEnabled = NameSpaceButton.IsEnabled = false;
            }
            else if (!ReferenceEquals(_lastRules, snapshot.Rules))
            {
                UpdateRecommendations(snapshot.Rules.Select(row => row.Rule).ToList());
                _lastRules = snapshot.Rules;
            }

            UpdateRecent(snapshot);
        }

        private void UpdateActions()
        {
            bool manage = _feedback.ShowManage && !_feedback.Automatic;
            ManageProtectionButton.Visibility = manage ? Visibility.Visible : Visibility.Collapsed;
            PauseButton.Visibility = PauseMenuButton.Visibility = manage ? Visibility.Collapsed : Visibility.Visible;
            bool available = _feedback.Connected && !_pauseBusy && !manage;
            PauseButton.IsEnabled = available;
            PauseButton.Content = _pauseBusy ? "正在更新…" : _feedback.PauseLabel;
            PauseButton.ToolTip = _pauseBusy ? "正在等待后台确认。" : _feedback.PauseHint;
            PauseMenuButton.IsEnabled = available && _feedback.MonitoringEnabled;
            ResumeMenuItem.IsEnabled = PauseMenuButton.IsEnabled && _feedback.Paused;
            if (!PauseMenuButton.IsEnabled) PauseMenuButton.ContextMenu.IsOpen = false;

            RunNowButton.IsEnabled = !_runBusy && _feedback.CanCheck;
            RunNowButton.Content = _runBusy ? "正在检查…" : "立即检查并修复";
            RunNowButton.ToolTip = _runBusy ? "请等待检查结果。" : _feedback.RunHint;
        }

        private void UpdateRecent(RefreshSnapshot snapshot)
        {
            var logs = _feedback.Connected ? snapshot.Logs : null;
            if (!ReferenceEquals(logs, _lastLogs) || snapshot?.LogReset == true || snapshot?.NewSession == true)
            {
                RecentList.ItemsSource = logs?.Take(4).ToList();
                _lastLogs = logs;
            }

            bool any = logs != null && logs.Count > 0;
            RecentEmpty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            RecentEmptyText.Text = _feedback.EmptyLogText;
            RecentCacheNote.Visibility = _feedback.UsingCachedLog ? Visibility.Visible : Visibility.Collapsed;
            // The recent list may use a cached window. Do not present it as a live update.
            LastEventText.Visibility = any && !_feedback.UsingCachedLog ? Visibility.Visible : Visibility.Collapsed;
            LastEventText.Text = any ? logs[0].TimeText + " · " + logs[0].Title : string.Empty;
        }

        public void ApplySettings(AppSettings settings)
        {
            _settings = settings;
        }

        private void SetTone(string backgroundKey, string foregroundKey, string glyph)
        {
            if (StatusTile != null)
                StatusTile.Background = TryFindResource(backgroundKey) as Brush ?? Brushes.Transparent;

            if (StatusGlyph != null)
            {
                StatusGlyph.Foreground = TryFindResource(foregroundKey) as Brush ?? Brushes.Gray;
                StatusGlyph.Text = glyph;
            }
        }

        private void OnReconnect(object sender, RoutedEventArgs e)
        {
            ServiceConnector.TryStart(_host);
        }

        private async void OnPause(object sender, RoutedEventArgs e)
        {
            var displayed = _feedback;
            if (displayed?.Connected != true) return;
            await UpdatePauseAsync(() => ProtectionCommands.ApplyDisplayedActionAsync(_host, displayed));
        }

        private void OnPauseMenu(object sender, RoutedEventArgs e)
        {
            var button = sender as FrameworkElement;
            if (button == null || button.ContextMenu == null || !button.IsEnabled)
                return;

            button.ContextMenu.PlacementTarget = button;
            button.ContextMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom;
            button.ContextMenu.IsOpen = true;
        }

        private async void OnPauseFor(object sender, RoutedEventArgs e)
        {
            // A menu opened before a status refresh may still be handling a click.
            if (_snapshot?.ServiceRunning != true || _snapshot.Status?.MonitoringEnabled != true)
                return;

            var menu = sender as MenuItem;
            int minutes;
            if (menu == null || !int.TryParse(menu.Tag as string, out minutes))
                minutes = 60;

            var monitoring = _snapshot.Status.MonitoringEnabled;
            await UpdatePauseAsync(() => ProtectionCommands.PauseForAsync(_host, minutes, monitoring));
        }

        private async Task UpdatePauseAsync(Func<Task<IpcResponse>> request)
        {
            if (_pauseBusy || !_feedback.Connected) return;
            _pauseBusy = true;
            ActionStatus.Visibility = Visibility.Collapsed;
            UpdateActions();
            try
            {
                var response = await request();
                if (response?.Success != true)
                    ShowPauseFailure(response?.Error);
            }
            catch (Exception ex)
            {
                ShowPauseFailure(ex.Message);
            }
            finally
            {
                _pauseBusy = false;
                UpdateActions();
                _host.Refresh();
            }
        }

        private void ShowPauseFailure(string error)
        {
            ActionStatus.Text = "未能确认操作结果，请核对当前保护状态。";
            ActionStatus.ToolTip = string.IsNullOrWhiteSpace(error) ? "未收到后台响应。" : error;
            ActionStatus.Visibility = Visibility.Visible;
        }

        private void OnRunNow(object sender, RoutedEventArgs e)
        {
            var ignored = RunNowAsync();
        }

        internal static bool CanRunNow(RefreshSnapshot snapshot, RefreshSnapshot confirmed = null)
        {
            if (snapshot?.ServiceRunning != true || snapshot.Status?.MonitoringEnabled != true
                || snapshot.RulesUnavailable || snapshot.Rules == null)
                return false;

            // Polling reuses its published list until a restart or a rules revision.
            if (confirmed != null && (confirmed.Status == null || !ReferenceEquals(snapshot.Rules, confirmed.Rules)
                || snapshot.Status.StartedUtc != confirmed.Status.StartedUtc
                || snapshot.Status.RulesRevision != confirmed.Status.RulesRevision))
                return false;

            return HomeFeedback.Describe(snapshot, DateTime.UtcNow).CanCheck;
        }

        /// <summary>The palette provides the live window snapshot even when Home is hidden.</summary>
        public async System.Threading.Tasks.Task RunNowAsync(Func<RefreshSnapshot> current = null)
        {
            if (_runBusy) return;
            var snapshot = current == null ? _snapshot : current();
            if (!CanRunNow(snapshot))
            {
                _host.ShowWarning("请确认后台已连接、监控已开启且有可用的已启用规则。");
                return;
            }

            _runBusy = true;
            UpdateActions();
            try
            {
                if (snapshot.Rules.Any(r => r.Rule.Enabled && RuleApply.IsDestructive(r.Rule))
                    && !_host.Confirm(
                        "立即检查并修复会对所有已启用的保护执行一次写回。\n"
                        + "其中包含会删除注册表项的规则，匹配到的项目将被移除。是否继续？",
                        "开始修复", true))
                    return;

                // A modal confirmation keeps pumping the dispatcher and can span several polls.
                if (!_host.ServiceRunning || !CanRunNow(current == null ? _snapshot : current(), snapshot))
                {
                    _host.ShowWarning("保护状态或规则发生变化，请重新确认后再试。");
                    return;
                }
                var response = await _host.SendAsync(IpcProtocol.CommandRunAll);
                if (response?.Success != true)
                {
                    _host.ShowWarning("执行失败：" + (response?.Error ?? "未收到后台响应。"));
                    return;
                }

                var result = PipeJson.Deserialize<RunNowResult>(response.Payload);
                var message = RuleApply.DescribeResult(result);
                if (RuleApply.FullyApplied(result))
                    _host.ShowInfo(message);
                else
                    _host.ShowWarning(message);
            }
            catch (Exception ex)
            {
                _host.ShowWarning("无法确认执行结果，请查看活动记录。\n" + ex.Message);
            }
            finally
            {
                _runBusy = false;
                UpdateActions();
                _host.Refresh();
            }
        }

        private async void OnTemplate(object sender, RoutedEventArgs e)
        {
            var button = sender as System.Windows.Controls.Button;
            var tag = button == null ? null : button.Tag as string;

            if (tag == "thispc")
            {
                await OpenEditor(RuleModule.NameSpace);
                return;
            }

            if (tag == "browser")
            {
                await ProtectCurrent(new List<string>(), new List<string> { "http", "https", "mailto" });
                return;
            }

            if (tag == "docs")
            {
                await ProtectCurrent(
                    new List<string> { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx" },
                    new List<string>());
            }
        }

        private async System.Threading.Tasks.Task OpenEditor(RuleModule module)
        {
            if (_snapshot == null || !_snapshot.ServiceRunning)
            {
                _host.ShowInfo("后台服务未运行，暂时无法添加保护。");
                return;
            }

            var window = new RuleEditorWindow(_host, module)
            {
                Owner = Window.GetWindow(this)
            };

            if (window.ShowDialog() != true || window.Rules == null || window.Rules.Count == 0)
                return;

            await SaveRules(window.Rules, "已添加保护。");
        }

        private async System.Threading.Tasks.Task ProtectCurrent(
            IList<string> extensions, IList<string> protocols)
        {
            if (_snapshot == null || !_snapshot.ServiceRunning)
            {
                _host.ShowInfo("后台服务未运行，暂时无法添加保护。");
                return;
            }

            var rules = ProtectionBuilder.BuildCurrentRules(extensions, protocols);
            if (rules.Count == 0)
            {
                _host.ShowInfo("没有找到当前默认程序，或这些项目已经在保护中。");
                return;
            }

            var existing = _snapshot.Rules == null
                ? new List<RuleBase>()
                : _snapshot.Rules.Select(r => r.Rule).ToList();

            var filtered = rules.Where(rule =>
                (rule.Extensions ?? new List<string>()).Any(ext => !IsCovered(existing, ext, false))
                || (rule.Protocols ?? new List<string>()).Any(p => !IsCovered(existing, p, true)))
                .ToList();

            if (filtered.Count == 0)
            {
                _host.ShowInfo("这些项目已经在保护中。");
                return;
            }

            await SaveRules(filtered, "已保护当前默认程序。");
        }

        private static bool IsCovered(IEnumerable<RuleBase> existing, string target, bool protocol)
        {
            foreach (var app in existing.OfType<DefaultAppRule>())
            {
                if (protocol)
                {
                    if (app.Protocols != null && app.Protocols.Any(p => string.Equals(
                        DefaultAppRule.NormalizeProtocol(p), DefaultAppRule.NormalizeProtocol(target),
                        StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
                else
                {
                    if (app.Extensions != null && app.Extensions.Any(x => string.Equals(
                        DefaultAppRule.NormalizeExtension(x), DefaultAppRule.NormalizeExtension(target),
                        StringComparison.OrdinalIgnoreCase)))
                        return true;
                }
            }

            return false;
        }

        private async System.Threading.Tasks.Task SaveRules(IEnumerable<RuleBase> rules, string message)
        {
            await RuleApply.SaveAndRunAsync(_host, rules, message);
            _host.Refresh();
        }

        private void UpdateRecommendations(IList<RuleBase> rules)
        {
            var browserCovered = AreTargetsCovered(
                rules, new[] { "http", "https", "mailto" }, AssociationKind.UrlProtocol, out var browser);
            var docsCovered = AreTargetsCovered(
                rules, new[] { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx" },
                AssociationKind.FileExtension, out var document);
            _browserCovered = browserCovered;
            _docsCovered = docsCovered;
            _nsCovered = rules.Any(r => r.Module == RuleModule.NameSpace);

            BrowserStateText.Text = DescribeAssociation(browser, browserCovered);
            DocsStateText.Text = DescribeAssociation(document, docsCovered);

            SetRecommendationState(BrowserButton, BrowserDoneBadge, browserCovered, "保护浏览器和邮件");
            SetRecommendationState(DocsButton, DocsDoneBadge, docsCovered, "保护文档");
            if (NameSpaceButton != null)
                NameSpaceButton.IsEnabled = true;

            NameSpaceStateText.Text = _nsCovered
                ? "已添加此电脑保护"
                : "尚未添加";
            UpdateRecommendLayout();
        }

        /// <summary>Once all three recommendation groups are covered, collapse them into one slim row.</summary>
        private void UpdateRecommendLayout()
        {
            var allDone = _browserCovered && _docsCovered && _nsCovered;
            RecommendSection.Visibility = allDone ? Visibility.Collapsed : Visibility.Visible;
            RecommendDoneCard.Visibility = allDone ? Visibility.Visible : Visibility.Collapsed;
        }

        private static void SetRecommendationState(
            Button button, Border doneBadge, bool covered, string idleText)
        {
            if (button != null)
            {
                button.Content = idleText;
                button.Visibility = covered ? Visibility.Collapsed : Visibility.Visible;
                button.IsEnabled = true;
                button.ToolTip = null;
            }

            if (doneBadge != null)
                doneBadge.Visibility = covered ? Visibility.Visible : Visibility.Collapsed;
        }

        private bool AreTargetsCovered(IEnumerable<RuleBase> rules, string[] targets,
            AssociationKind kind, out AssociationEntry first)
        {
            first = null;
            var any = false;
            for (int i = 0; i < targets.Length; i++)
            {
                var entry = _resolve(targets[i], kind);
                if (i == 0) first = entry;
                if (entry == null || string.IsNullOrWhiteSpace(entry.AppName))
                    continue;

                any = true;
                if (!ProtectionBuilder.IsCovered(rules, entry))
                    return false;
            }

            return any;
        }

        private static string DescribeAssociation(AssociationEntry entry, bool covered)
        {
            if (entry == null || string.IsNullOrWhiteSpace(entry.AppName))
                return "尚未设置默认程序";

            return covered
                ? "当前：" + entry.AppName
                : "当前：" + entry.AppName + " · 尚未保护";
        }

        private void OnOpenActivity(object sender, RoutedEventArgs e)
        {
            _host.ShowActivity("all");
        }

        private void OnOpenFailed(object sender, RoutedEventArgs e)
        {
            _host.ShowActivity("failed");
        }

        private void OnOpenProtection(object sender, RoutedEventArgs e)
        {
            _host.Navigate("protection");
        }

        private void OnStatClick(object sender, RoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            var tag = element == null ? null : element.Tag as string;
            _host.ShowActivity(tag ?? "all");
        }

        private void OnRecentItemClick(object sender, System.Windows.Input.MouseButtonEventArgs e)
        {
            OpenRecentItem(sender, e);
        }

        private void OnRecentItemKey(object sender, System.Windows.Input.KeyEventArgs e)
        {
            if (e.Key == System.Windows.Input.Key.Enter || e.Key == System.Windows.Input.Key.Space)
                OpenRecentItem(sender, e);
        }

        private void OpenRecentItem(object sender, RoutedEventArgs e)
        {
            var element = sender as FrameworkElement;
            var item = element == null ? null : element.DataContext as ActivityItem;
            if (item == null)
                return;

            _host.ShowActivityForRule(item.RuleId);
            e.Handled = true;
        }

        private void OnResolveConflicts(object sender, RoutedEventArgs e)
        {
            if (_snapshot == null || _snapshot.Rules == null)
                return;

            var window = new ConflictResolverWindow(
                _host,
                _snapshot.Rules.Select(r => r.Rule).ToList(),
                _snapshot.ConflictingRuleIds ?? new List<Guid>())
            {
                Owner = Window.GetWindow(this)
            };

            window.ShowDialog();
            _host.Refresh();
        }
    }
}
