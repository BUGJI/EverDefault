using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using EverDefault.App;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.DesktopSmoke
{
    internal static class Program
    {
        private static int _checks;

        [STAThread]
        private static int Main()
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
                    TestActivity(host);
                    TestSettings(host);
                    TestPalette();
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
            search.Text = "missing";
            Check(list.Items.Count == 0, "no search matches");
            search.Clear();
            page.ApplySnapshot(new RefreshSnapshot());
            Check(!((Button)page.FindName("ClearButton")).IsEnabled &&
                ((Button)page.FindName("ExportButton")).IsEnabled, "offline controls");
            page.ApplySnapshot(Online());
            Check(list.Items.Count == 0, "empty new session replaces cached history");
            page.SetFilter("all");
            snapshot.NewSession = false;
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

        private static void TestOffline(Host host)
        {
            var home = new HomePage(host);
            home.ApplySnapshot(new RefreshSnapshot { RulesUnavailable = true });
            Layout(home);
            Check(!((Button)home.FindName("RunNowButton")).IsEnabled &&
                ((Button)home.FindName("ReconnectButton")).Visibility != Visibility.Visible, "rule sync failure controls");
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
