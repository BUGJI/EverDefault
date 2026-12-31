using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using EverDefault.App;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.DesktopSmoke
{
    internal static partial class Program
    {
        private static int _checks;

        [STAThread]
        private static int Main(string[] args)
        {
            try
            {
                // WPF queues Startup on the dispatcher. Load the real compiled resources
                // synchronously with dispatch disabled. Never run the loop or show a window.
                using (System.Windows.Threading.Dispatcher.CurrentDispatcher.DisableProcessing())
                {
                    var resources = new EverDefault.App.App { ShutdownMode = ShutdownMode.OnExplicitShutdown };
                    resources.InitializeComponent();
                    var host = new Host();
                    if (args.Length == 1 && args[0] == "--measure")
                    {
                        RunMeasurements(host);
                        return 0;
                    }
                    TestActivity(host);
                    TestSettings(host);
                    TestPalette();
                    TestRuleLists(host);
                    TestEditorDraft();
                    TestOffline(host);
                    TestClosePrompt();
                    Console.WriteLine("Passed {0} in-memory WPF checks.", _checks);
                }
                return 0;
            }
            catch (Exception ex)
            {
                Console.Error.WriteLine(ex);
                return 1;
            }
        }

        private static void Check(bool success, string message)
        {
            if (!success) throw new InvalidOperationException(message);
            Console.WriteLine("OK " + message);
            _checks++;
        }

        private static void Layout(FrameworkElement page)
        {
            page.Measure(new Size(850, 640));
            page.Arrange(new Rect(0, 0, 850, 640));
            page.UpdateLayout();
        }

        private static RefreshSnapshot Online() => new RefreshSnapshot
        {
            ServiceRunning = true, NewSession = true, Status = new ServiceStatus { Running = true },
            Rules = new List<RuleRow>(), Logs = new List<ActivityItem>()
        };

        private static void TestActivity(Host host)
        {
            var page = new ActivityPage(host);
            var snapshot = Online();
            snapshot.Logs.Add(new ActivityItem { Id = 2, IsFailed = true, Title = "beta", Detail = "two" });
            snapshot.Logs.Add(new ActivityItem { Id = 1, IsLogged = true, Title = "alpha", Detail = "one" });
            page.ApplySnapshot(snapshot);
            Layout(page);
            var list = (ListBox)page.FindName("ActivityList");
            Check(list.Items.Count == 2, "both rows displayed");
            page.SetFilter("logged");
            Check(list.Items.Count == 1 && ((ActivityItem)list.Items[0]).Id == 1, "logged-only filter");
            var search = (TextBox)page.FindName("SearchBox");
            search.Text = "alpha one";
            Check(list.Items.Count == 1, "multi-field search");
            var signal = (TextBlock)page.FindName("AssociationSignalHint");
            Check(signal.Visibility == Visibility.Collapsed, "no association notification yet");
            snapshot.NewSession = false;
            var filtered = list.ItemsSource;
            var utc = new DateTime(2026, 12, 31, 22, 59, 58, 123, DateTimeKind.Utc);
            snapshot.Status.LastAssociationSignalUtc = utc;
            page.ApplySnapshot(snapshot);
            Layout(page);
            Check(signal.Visibility == Visibility.Visible && signal.ActualWidth > 0 &&
                signal.Text.Contains(utc.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss.fff", System.Globalization.CultureInfo.InvariantCulture)) &&
                signal.Text.Contains("仅表示收到通知，处理结果以记录为准"), "local notification time is distinct from an activity result");
            snapshot.Status.LastAssociationSignalUtc = utc.AddMilliseconds(1);
            page.ApplySnapshot(snapshot);
            Check(signal.Text.Contains(".124") && ReferenceEquals(filtered, list.ItemsSource) &&
                list.Items.Count == 1 && search.Text == "alpha one", "notification-only update preserves filtered rows");
            snapshot.LogUnavailable = true;
            page.ApplySnapshot(snapshot);
            Check(signal.Visibility == Visibility.Collapsed && signal.Text.Length == 0, "hide notification during log errors");
            snapshot.LogUnavailable = false;
            snapshot.RulesUnavailable = true;
            page.ApplySnapshot(snapshot);
            Check(signal.Visibility == Visibility.Collapsed, "hide notification during rule sync errors");
            snapshot.RulesUnavailable = false;
            page.ApplySnapshot(snapshot);
            Check(signal.Visibility == Visibility.Visible, "notification returns when sync recovers");
            snapshot.ServiceRunning = false;
            page.ApplySnapshot(snapshot);
            Check(signal.Visibility == Visibility.Collapsed, "offline state hides a stale notification");
            snapshot.ServiceRunning = true;
            page.ApplySnapshot(snapshot);
            snapshot.Status.LastAssociationSignalUtc = null;
            page.ApplySnapshot(snapshot);
            Check(signal.Visibility == Visibility.Collapsed && ReferenceEquals(filtered, list.ItemsSource),
                "reset of the watch plan clears only the notification");
            search.Text = "missing";
            Check(list.Items.Count == 0, "no search matches");
            search.Clear();
            page.ApplySnapshot(new RefreshSnapshot());
            Check(!((Button)page.FindName("ClearButton")).IsEnabled &&
                ((Button)page.FindName("ExportButton")).IsEnabled, "offline controls");
            page.ApplySnapshot(Online());
            Check(list.Items.Count == 0, "empty new session replaces cached history");
            page.SetFilter("all");
            page.ApplySnapshot(snapshot);
            var trimmed = Online();
            trimmed.NewSession = false;
            trimmed.Status.LogRetentionRevision = 1;
            trimmed.LogUnavailable = true;
            page.ApplySnapshot(trimmed);
            Check(list.Items.Count == 0 && !((Button)page.FindName("ExportButton")).IsEnabled,
                "retention invalidates export while the next page is unavailable");
        }

        private static void TestSettings(Host host)
        {
            var page = new SettingsPage(host);
            var days = (TextBox)page.FindName("RetentionBox");
            Check(!days.IsEnabled, "form locked before load");
            page.ApplySnapshot(Online());
            Layout(page);
            Check(days.IsEnabled && days.Text == "30", "settings loaded from fake service");
            days.Text = "0";
            Check(!page.SaveNowAsync().GetAwaiter().GetResult() && host.Writes == 0, "reject invalid retention");
            days.Text = "42";
            host.Settings.RunAtStartup = true;
            Check(page.SaveNowAsync().GetAwaiter().GetResult() && host.Settings.LogRetentionDays == 42
                && host.Settings.RunAtStartup && host.Writes == 1, "preserve external edit while saving");
            var alerts = (CheckBox)page.FindName("NotificationsBox");
            alerts.IsChecked = false;
            Check(!((CheckBox)page.FindName("NotifyFailureBox")).IsEnabled, "failure alert dependency");
            Check(page.SaveNowAsync().GetAwaiter().GetResult(), "save before closing");
            host.BeforeSave = () => host.Settings.MonitoringEnabled = false;
            days.Text = "60";
            Check(!page.SaveNowAsync().GetAwaiter().GetResult() && page.HasUnsavedChanges
                && days.Text == "60" && host.Settings.LogRetentionDays == 42, "conflict keeps form edits");
            Check(page.SaveNowAsync().GetAwaiter().GetResult() && !page.HasUnsavedChanges
                && host.Settings.LogRetentionDays == 60 && !host.Settings.MonitoringEnabled,
                "retry merges external changes");
        }

        private static void TestPalette()
        {
            var panel = new CommandPalette();
            panel.Open(Enumerable.Range(0, 100).Select(i =>
                new PaletteCommand { Title = i == 99 ? "needle" : "needle " + i }));
            ((TextBox)panel.FindName("QueryBox")).Text = "needle";
            var list = (ListBox)panel.FindName("ResultList");
            Check(list.Items.Count == 60 && ((PaletteCommand)list.Items[0]).Title == "needle",
                "exact match beyond first 60 commands");
            panel.Close();
            Check(list.Items.Count == 0 && !panel.IsOpen, "palette releases hidden rows");
        }

        private static void TestRuleLists(Host host)
        {
            var snapshot = Online();
            foreach (var name in new[] { "alpha", "alpine", "beta" })
                snapshot.Rules.Add(new RuleRow(new CustomRegistryRule
                {
                    Name = name, Action = RuleAction.LogOnly, KeyPatterns = new List<string> { "Example" }
                }));
            var selected = snapshot.Rules[1];
            var page = new RuleModulePage(host, RuleModule.CustomRegistry);
            page.ApplySnapshot(snapshot);
            Layout(page);
            var list = (ListBox)page.FindName("RulesList");
            var source = list.ItemsSource;
            var search = (TextBox)page.FindName("SearchBox");
            list.SelectedItem = selected;
            var editor = (RuleEditorPanel)page.FindName("Editor");
            var nameBox = (TextBox)editor.FindName("NameBox");
            Check(nameBox.Text == "alpine", "selecting a rule loads the inline editor");
            nameBox.Text = "draft";
            search.Text = "al";
            Check(list.Items.Count == 2 && list.SelectedItem == selected, "narrowing keeps the selected rule");
            search.Text = "alph";
            Check(list.Items.Count == 1 && list.SelectedItem == null, "filtering hides the selected rule");
            search.Clear();
            Check(list.ItemsSource == source && list.SelectedItem == selected &&
                editor.IsDirty && nameBox.Text == "draft", "clearing restores selection and preserves the draft");

            var protection = new ProtectionPage(host);
            protection.ApplySnapshot(snapshot);
            Layout(protection);
            var items = (ListBox)protection.FindName("ProtectionList");
            var box = (TextBox)protection.FindName("SearchBox");
            var view = items.ItemsSource;
            items.SelectedIndex = 1;
            box.Text = "beta";
            Check(items.Items.Count == 1 && items.SelectedItem == null, "protection filter hides the selected item");
            box.Clear();
            Check(items.ItemsSource == view && items.SelectedIndex == 1, "protection selection survives filtering");

            var next = Online();
            next.Rules.Add(new RuleRow(new CustomRegistryRule
            {
                Name = "renamed", Id = selected.Rule.Id, KeyPatterns = new List<string> { "Example" },
                Action = RuleAction.LogOnly, PausedUntilUtc = DateTime.UtcNow.AddHours(1)
            }));
            page.ApplySnapshot(next);
            protection.ApplySnapshot(next);
            Check(list.SelectedItem == next.Rules[0] && nameBox.Text == "draft" && selected.Name == "alpine",
                "a fresh snapshot replaces the row without changing the old snapshot or draft");
            Check(items.Items.Count == 1 && (items.SelectedItem as ProtectionItem)?.Title == "renamed"
                && ((Button)protection.FindName("ResumeAllButton")).IsEnabled, "protection refresh follows rule ID");

            var grouped = Online();
            foreach (var file in new[] { ".one", ".two" })
                grouped.Rules.Add(new RuleRow(new DefaultAppRule
                {
                    Name = "Sample " + file, AppName = "Reader", Extensions = { file }, Action = RuleAction.LogOnly
                }));
            protection.ApplySnapshot(grouped);
            Layout(protection);
            var item = items.Items.Cast<ProtectionItem>().Single();
            Check(item.Rules.Count == 2 && item.DirectEditTarget == null, "group requires an explicit edit target");

            // Measure the detached control only. Never open its popup or dispatch a click.
            var menu = protection.CreateRuleChoiceMenu(item, items);
            menu.ApplyTemplate();
            Layout(menu);
            Check(!menu.IsOpen && menu.Items.Count == 2, "closed picker contains both rules");
            for (int i = 0; i < menu.Items.Count; i++)
            {
                var entry = menu.ItemContainerGenerator.ContainerFromIndex(i) as MenuItem;
                var rule = grouped.Rules[i];
                Check(entry?.Header is RuleRow choice && ReferenceEquals(choice.Rule, rule.Rule) &&
                    entry.HeaderTemplate != null, "menu header retains its rule identity");
                var lines = PickerText(entry).ToList();
                Check(lines.Contains(rule.Name) && lines.Contains(rule.Target) && lines.Contains(rule.Summary),
                    "styled menu displays the bound name, target and summary");
            }
        }

        private static IEnumerable<string> PickerText(DependencyObject node)
        {
            if (node is TextBlock text) yield return text.Text;
            for (int i = 0; i < VisualTreeHelper.GetChildrenCount(node); i++)
                foreach (var line in PickerText(VisualTreeHelper.GetChild(node, i)))
                    yield return line;
        }

        private static void TestOffline(Host host)
        {
            int lookups = 0;
            var home = new HomePage(host, (name, kind) => { lookups++; return null; });
            home.ApplySnapshot(new RefreshSnapshot { RulesUnavailable = true });
            Layout(home);
            Check(!((Button)home.FindName("RunNowButton")).IsEnabled &&
                ((Button)home.FindName("ReconnectButton")).Visibility != Visibility.Visible, "rule sync failure controls");
            var title = (TextBlock)home.FindName("StatusTitle");
            var observed = (TextBlock)home.FindName("ObservedText");
            Check(title.Text == "正在同步规则" && observed.Text == "—", "unknown counts during rule sync");
            home.ApplySnapshot(new RefreshSnapshot());
            Check(title.Text == "未连接到后台" && ((Button)home.FindName("ReconnectButton")).Visibility == Visibility.Visible,
                "disconnection offers reconnect without claiming the service stopped");
            // No rules payload, so this exercise never looks up local application recommendations.
            var pending = Online();
            pending.Rules = null;
            pending.Status.MonitoringEnabled = false;
            pending.Status.PauseUntilUtc = DateTime.UtcNow.AddMinutes(5);
            home.ApplySnapshot(pending);
            var pause = (Button)home.FindName("PauseButton");
            Check((string)pause.Content == "取消暂停" && observed.Text == "0",
                "disabled plus paused shows the actual action and measured count");
            pending.Status.MonitoringEnabled = true;
            pending.LogUnavailable = true;
            pending.Logs.Add(new ActivityItem { Title = "example", Id = 1 });
            home.ApplySnapshot(pending);
            Layout(home);
            Check((string)pause.Content == "立即恢复" && ((MenuItem)home.FindName("ResumeMenuItem")).IsEnabled,
                "resume label agrees with the menu");
            Check(((TextBlock)home.FindName("RecentCacheNote")).Visibility == Visibility.Visible &&
                ((TextBlock)home.FindName("LastEventText")).Visibility == Visibility.Collapsed,
                "cached log entries are not presented as live");
            var manual = Online();
            manual.Status.MonitoringEnabled = true;
            manual.Status.RuleCount = 1;
            manual.Rules.Add(new RuleRow(new CustomRegistryRule { Enabled = true, Mode = RuleMode.Manual }));
            home.ApplySnapshot(manual);
            var manage = (Button)home.FindName("ManageProtectionButton");
            home.Measure(new Size(628, 480));
            home.Arrange(new Rect(0, 0, 628, 480));
            home.UpdateLayout();
            Check(manage.Visibility == Visibility.Visible && manage.ActualWidth >= 112 &&
                pause.Visibility == Visibility.Collapsed && ((Button)home.FindName("RunNowButton")).IsEnabled,
                "manual rules show manage and check actions at the narrowest window width");
            manual.NewSession = false;
            home.ApplySnapshot(manual);
            Check(lookups == 10, "recommendations reuse labels and unchanged rule lists");
            manual.Status.PauseUntilUtc = DateTime.UtcNow.AddMinutes(3);
            home.ApplySnapshot(manual);
            Check(manage.Visibility == Visibility.Collapsed && pause.Visibility == Visibility.Visible
                && (string)pause.Content == "立即恢复", "explicit global pause still offers resume");
            var form = new RuleEditorPanel();
            form.Configure(RuleModule.NameSpace);
            form.BeginNew();
            Layout(form);
            Check(form.DesiredSize.Height > 0, "inline editor layout");
        }

        private static void TestClosePrompt()
        {
            var dialog = new CloseBehaviorDialog();
            var box = (CheckBox)dialog.FindName("RememberBox");
            box.IsChecked = true;
            var buttons = ((StackPanel)((StackPanel)dialog.Content).Children[2]).Children;
            ((Button)buttons[0]).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Check(dialog.HideToTray == null, "cancel has no remembered exit decision");
        }

        private sealed class Host : IAppHost
        {
            public AppSettings Settings = new AppSettings { LogRetentionDays = 30, ShowNotifications = true };
            public int Writes;
            public Action BeforeSave;
            public bool ServiceRunning => true;
            public bool CloseToTray { get; set; }
            public Task<IpcResponse> SendAsync(string command, object payload = null)
            {
                if (command == IpcProtocol.CommandGetSettings)
                    return Task.FromResult(IpcResponse.Ok(PipeJson.Serialize(Settings)));
                if (command != IpcProtocol.CommandSaveSettings) throw new InvalidOperationException(command);
                BeforeSave?.Invoke();
                BeforeSave = null;
                var next = SettingsWrite.Parse(PipeJson.Serialize(payload), out var expected);
                if (expected == null || !SettingsWrite.Matches(expected, Settings))
                    return Task.FromResult(IpcResponse.Fail(SettingsWrite.ConflictMessage));
                Settings = next;
                Writes++;
                return Task.FromResult(IpcResponse.Ok());
            }

            public void Refresh() { }
            public void Navigate(string pageKey) { }
            public void ShowActivity(string filter) { }
            public void ShowActivityForRule(Guid? ruleId) { }
            public void ApplyUserSettings(AppSettings settings) { }
            public void ShowInfo(string message) { }
            public void ShowWarning(string message) => throw new InvalidOperationException(message);
            public bool Confirm(string message) => false;
            public bool Confirm(string message, string confirmText, bool destructive) => false;
            public void ExportBackup() => throw new NotSupportedException();
            public void ImportBackup() => throw new NotSupportedException();
            public void ShowOnboarding() => throw new NotSupportedException();
        }
    }
}
