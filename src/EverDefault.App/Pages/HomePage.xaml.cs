using System;
using System.Collections.Generic;
using System.Linq;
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
        private RefreshSnapshot _snapshot;
        private AppSettings _settings;
        private List<RuleRow> _lastRules;
        private List<ActivityItem> _lastLogs;
        private bool _runBusy;
        private bool _browserCovered;
        private bool _docsCovered;
        private bool _nsCovered;

        public HomePage(IAppHost host)
        {
            _host = host;
            InitializeComponent();
            RunNowButton.IsEnabled = PauseMenuButton.IsEnabled = PauseButton.IsEnabled = false;
        }

        public void ApplySnapshot(RefreshSnapshot snapshot)
        {
            _snapshot = snapshot;

            if (snapshot.NewSession || snapshot.LogReset)
            {
                _lastRules = null;
                _lastLogs = null;
                RecentList.ItemsSource = null;
            }

            if (!snapshot.ServiceRunning || snapshot.Status == null)
            {
                _lastRules = null;
                _lastLogs = null;
                if (snapshot.RulesUnavailable)
                {
                    StatusTitle.Text = "正在重新同步规则";
                    StatusDetail.Text = "后台已连接，等待最新规则。";
                    ReconnectButton.Visibility = Visibility.Collapsed;
                    SetTone("WarningSubtleBrush", "WarningBrush", "\uE769");
                }
                else if (snapshot.ServiceStarting)
                {
                    StatusTitle.Text = "正在启动后台保护…";
                    StatusDetail.Text = string.Empty;
                    ReconnectButton.Visibility = Visibility.Collapsed;
                    SetTone("WarningSubtleBrush", "WarningBrush", "\uE769");
                }
                else
                {
                    StatusTitle.Text = "后台保护未运行";
                    StatusDetail.Text = string.Empty;
                    ReconnectButton.Visibility = Visibility.Visible;
                    SetTone("DangerSubtleBrush", "DangerBrush", "\uE7BA");
                }

                PauseButton.IsEnabled = false;
                PauseButton.Content = "暂停 1 小时";
                PauseMenuButton.IsEnabled = false;
                RunNowButton.IsEnabled = false;
                ModeLabel.Text = snapshot.RulesUnavailable ? "同步中" : "未连接";
                ObservedText.Text = "0";
                BlockedText.Text = "0";
                FailedText.Text = "0";
                RecentEmpty.Visibility = Visibility.Visible;
                RecentList.ItemsSource = null;
                LastEventText.Visibility = Visibility.Collapsed;
                ConflictCard.Visibility = Visibility.Collapsed;
                FailedCard.Visibility = Visibility.Collapsed;
                var state = snapshot.RulesUnavailable ? "正在重新同步规则"
                    : snapshot.ServiceStarting ? "正在启动后台保护…" : "后台保护未运行";
                BrowserStateText.Text = state;
                DocsStateText.Text = state;
                NameSpaceStateText.Text = state;
                BrowserButton.IsEnabled = false;
                DocsButton.IsEnabled = false;
                NameSpaceButton.IsEnabled = false;
                BrowserDoneBadge.Visibility = Visibility.Collapsed;
                DocsDoneBadge.Visibility = Visibility.Collapsed;
                _browserCovered = false;
                _docsCovered = false;
                _nsCovered = false;
                UpdateRecommendLayout();
                HeroCard.BorderBrush = TryFindResource("CardBorderBrush") as Brush;
                return;
            }

            var status = snapshot.Status;
            var now = DateTime.UtcNow;
            var paused = status.PauseUntilUtc.HasValue && status.PauseUntilUtc.Value > now;
            var monitoring = status.MonitoringEnabled;
            var ruleCount = snapshot.Rules?.Count(row => row.Rule.Enabled) ?? 0;
            var allDisabled = ruleCount == 0 && snapshot.Rules?.Count > 0;
            var conflicts = snapshot.Conflicts ?? new List<string>();
            var failedCount = status.FailedCount;
            var hasAttention = monitoring && !paused && (conflicts.Count > 0 || failedCount > 0);

            if (!monitoring)
            {
                StatusTitle.Text = "保护已关闭";
                StatusDetail.Text = string.Empty;
                SetTone("WarningSubtleBrush", "WarningBrush", "\uE7BA");
            }
            else if (paused)
            {
                StatusTitle.Text = "保护已暂停";
                StatusDetail.Text = "将在 " + status.PauseUntilUtc.Value.ToLocalTime().ToString("MM-dd HH:mm")
                                    + " 自动恢复。";
                SetTone("WarningSubtleBrush", "WarningBrush", "\uE769");
            }
            else if (allDisabled)
            {
                StatusTitle.Text = "全部保护项已停用";
                StatusDetail.Text = "请在“我的保护”中启用所需的保护项。";
                SetTone("WarningSubtleBrush", "WarningBrush", "\uE7BA");
            }
            else if (hasAttention)
            {
                StatusTitle.Text = "正在保护，但有情况需要处理";
                StatusDetail.Text = ruleCount == 0
                    ? "还没有保护项。"
                    : "已启用 " + ruleCount + " 条规则。";
                SetTone("WarningSubtleBrush", "WarningBrush", "\uE7BA");
            }
            else if (ruleCount == 0)
            {
                StatusTitle.Text = snapshot.Rules == null ? "正在读取保护项" : "还没有保护项";
                StatusDetail.Text = snapshot.Rules == null ? string.Empty : "添加保护项后，后台才会按规则处理变更。";
                SetTone("WarningSubtleBrush", "WarningBrush", "\uE7BA");
            }
            else
            {
                StatusTitle.Text = "正在保护你的设置";
                StatusDetail.Text = "已启用 " + ruleCount + " 条规则。";
                SetTone("SuccessSubtleBrush", "SuccessBrush", "\uE73E");
            }

            // Switching to the attention state also tints the hero border.
            HeroCard.BorderBrush = TryFindResource(hasAttention ? "WarningBrush" : "CardBorderBrush") as Brush;

            PauseButton.IsEnabled = true;
            PauseMenuButton.IsEnabled = monitoring;
            PauseButton.Content = paused
                ? "立即恢复"
                : monitoring ? "暂停 1 小时" : "恢复保护";
            RunNowButton.IsEnabled = !_runBusy && CanRunNow(snapshot);
            ReconnectButton.Visibility = Visibility.Collapsed;

            ModeLabel.Text = status.HostMode == ServiceHostMode.Service ? "服务模式" : "用户模式";

            ObservedText.Text = status.ObservedCount.ToString();
            BlockedText.Text = status.BlockedCount.ToString();
            FailedText.Text = status.FailedCount.ToString();

            ConflictCard.Visibility = conflicts.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
            ConflictText.Text = "有 " + conflicts.Count + " 组保护设置互相冲突，这些规则暂时不会生效。";

            FailedCard.Visibility = failedCount > 0 ? Visibility.Visible : Visibility.Collapsed;
            FailedAlertText.Text = "本次运行以来有 " + failedCount + " 次拦截没有成功，部分修改可能还没有被改回。";

            if (snapshot.Rules != null && !ReferenceEquals(snapshot.Rules, _lastRules))
            {
                _lastRules = snapshot.Rules;
                UpdateRecommendations(snapshot.Rules.Select(r => r.Rule).ToList());
            }
            else if (snapshot.Rules == null && _lastRules == null)
            {
                UpdateRecommendations(new List<RuleBase>());
            }

            if ((snapshot.Logs != null && !ReferenceEquals(snapshot.Logs, _lastLogs))
                || RecentList.ItemsSource == null)
            {
                _lastLogs = snapshot.Logs;
                var recent = (snapshot.Logs ?? new List<ActivityItem>()).Take(4).ToList();
                RecentList.ItemsSource = recent;
                RecentEmpty.Visibility = recent.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                LastEventText.Visibility = recent.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            }

            if (_lastLogs != null && _lastLogs.Count > 0)
                LastEventText.Text = "最近动态：" + _lastLogs[0].TimeText + " · " + _lastLogs[0].Title;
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
            if (_snapshot == null || !_snapshot.ServiceRunning || _snapshot.Status == null)
                return;

            var response = await ProtectionCommands.TogglePauseAsync(_host, _snapshot.Status);

            if (!response.Success)
                _host.ShowWarning("操作失败：" + response.Error);

            _host.Refresh();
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

            var response = await ProtectionCommands.PauseForAsync(
                _host, minutes, _snapshot.Status.MonitoringEnabled);

            if (!response.Success)
                _host.ShowWarning("操作失败：" + response.Error);

            _host.Refresh();
        }

        private void OnRunNow(object sender, RoutedEventArgs e)
        {
            var ignored = RunNowAsync();
        }

        internal static bool CanRunNow(RefreshSnapshot snapshot, RefreshSnapshot confirmed = null)
        {
            if (snapshot?.ServiceRunning != true || snapshot.Status?.MonitoringEnabled != true
                || snapshot.Status.StartedUtc.Kind != DateTimeKind.Utc || snapshot.Status.RulesRevision <= 0
                || snapshot.RulesUnavailable || snapshot.Rules == null)
                return false;

            // Polling reuses its published list until a restart or a rules revision.
            if (confirmed != null && (!ReferenceEquals(snapshot.Rules, confirmed.Rules)
                || snapshot.Status.StartedUtc != confirmed.Status.StartedUtc
                || snapshot.Status.RulesRevision != confirmed.Status.RulesRevision))
                return false;

            bool enabled = false;
            foreach (var row in snapshot.Rules)
            {
                if (row?.Rule == null) return false;
                enabled |= row.Rule.Enabled;
            }
            return enabled;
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
            RunNowButton.IsEnabled = false;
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
                var response = await ConditionalRules.RunAllAsync(_host, new RuleChangeReceipt
                {
                    StartedUtc = snapshot.Status.StartedUtc,
                    RulesRevision = snapshot.Status.RulesRevision
                });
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
                RunNowButton.IsEnabled = CanRunNow(_snapshot);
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
                rules, new[] { "http", "https", "mailto" }, true);
            var docsCovered = AreTargetsCovered(
                rules, new[] { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx" }, false);
            _browserCovered = browserCovered;
            _docsCovered = docsCovered;
            _nsCovered = rules.Any(r => r.Module == RuleModule.NameSpace);

            BrowserStateText.Text = DescribeAssociation(rules, "http", AssociationKind.UrlProtocol,
                browserCovered);
            DocsStateText.Text = DescribeAssociation(rules, ".pdf", AssociationKind.FileExtension,
                docsCovered);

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

        private static bool AreTargetsCovered(
            IEnumerable<RuleBase> rules, IEnumerable<string> targets, bool protocol)
        {
            var any = false;
            foreach (var target in targets)
            {
                var entry = AssociationCatalog.Resolve(
                    target,
                    protocol ? AssociationKind.UrlProtocol : AssociationKind.FileExtension);
                if (entry == null || string.IsNullOrWhiteSpace(entry.AppName))
                    continue;

                any = true;
                if (!ProtectionBuilder.IsCovered(rules, entry))
                    return false;
            }

            return any;
        }

        private static string DescribeAssociation(
            IEnumerable<RuleBase> rules, string target, AssociationKind kind, bool covered)
        {
            var entry = AssociationCatalog.Resolve(target, kind);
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
