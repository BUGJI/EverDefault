using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using EverDefault.Registry.Associations;

namespace EverDefault.App
{
    public sealed class Recommendation : ObservableObject
    {
        private bool _selected;

        public Recommendation(string title, IList<string> extensions, IList<string> protocols)
        {
            Title = title;
            Extensions = extensions ?? new List<string>();
            Protocols = protocols ?? new List<string>();
        }

        public string Title { get; private set; }

        public IList<string> Extensions { get; private set; }

        public IList<string> Protocols { get; private set; }

        public bool Available { get; set; }

        public string Detail { get; set; }

        public bool IsSelected
        {
            get { return _selected; }
            set { Set(ref _selected, value); }
        }
    }

    // A timeout does not prove the engine rolled a write back. Never generate or send
    // a second batch in this wizard. Once acknowledged, only settings can be retried.
    internal sealed class FirstRunSave
    {
        private const string UnconfirmedRules = "无法确认保护是否已保存。请先关闭向导，核对“我的保护”后再决定是否重新运行。";
        internal bool RulesSubmitted { get; private set; }
        internal bool RulesSaved { get; private set; }
        internal bool Completed { get; private set; }
        internal AppSettings SavedSettings { get; private set; }
        private bool _busy;

        internal async Task<string> SaveAsync(IAppHost host, AppSettings settings, bool startup, List<string> payload)
        {
            if (_busy || Completed) return "正在保存或已经完成。";
            if (RulesSubmitted && !RulesSaved) return UnconfirmedRules;
            if (RulesSubmitted && payload != null) return "保护已经保存，请仅保存设置。";
            if (!host.ServiceRunning) return "后台服务未连接，请连接后再保存。";

            _busy = true;
            try
            {
                if (payload != null)
                {
                    RulesSubmitted = true;
                    var saved = await host.SendAsync(IpcProtocol.CommandSaveRulesAndRun, payload);
                    if (saved?.Success != true) return UnconfirmedRules + saved?.Error;
                    RulesSaved = true;
                    RunNowResult result;
                    try { result = PipeJson.Deserialize<RunNowResult>(saved.Payload); }
                    catch (Newtonsoft.Json.JsonException) { result = null; }
                    if (!RuleApply.FullyApplied(result) || result.Succeeded != payload.Count)
                        return "保护已保存，未确认全部应用。可仅保存设置，稍后核对活动。"
                            + RuleApply.DescribeResult(result);
                }

                // Rules may have taken time to apply. Re-read even when retrying only
                // settings, and do not undo a startup change made outside the wizard.
                var latest = await host.SendAsync(IpcProtocol.CommandGetSettings);
                if (latest?.Success != true)
                    return SettingsFailure(latest?.Error ?? "无法读取当前设置。");
                var expected = SettingsWrite.ReadCurrent(latest.Payload);
                var pending = PipeJson.Deserialize<AppSettings>(PipeJson.Serialize(expected));
                if (startup != settings.RunAtStartup) pending.RunAtStartup = startup;
                pending.OnboardingCompleted = true;
                var response = await host.SendAsync(IpcProtocol.CommandSaveSettings,
                    SettingsWrite.Create(pending, expected));
                if (response?.Success != true)
                    return SettingsFailure(response?.Error);

                SavedSettings = pending;
                settings.RunAtStartup = pending.RunAtStartup;
                settings.OnboardingCompleted = true;
                Completed = true;
                return null;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                return RulesSubmitted && !RulesSaved ? UnconfirmedRules + ex.Message : SettingsFailure(ex.Message);
            }
            finally { _busy = false; }
        }

        private string SettingsFailure(string details)
        {
            return (RulesSaved ? "保护已保存。可单独重试设置。" : "") + "未确认设置保存成功。" + details;
        }
    }

    /// <summary>Three-step first-run wizard: recommended protections, auto-start, done.</summary>
    public partial class FirstRunWindow : DialogWindow
    {
        private readonly IAppHost _host;
        private readonly AppSettings _settings;
        private readonly List<RuleBase> _existing;
        private readonly List<Recommendation> _recommendations = new List<Recommendation>();
        private DispatcherTimer _serviceTimer;
        private bool _finishing;
        private readonly FirstRunSave _save = new FirstRunSave();

        public FirstRunWindow(IAppHost host, AppSettings settings, IEnumerable<RuleBase> existing = null)
        {
            _host = host;
            _settings = settings ?? new AppSettings();
            _existing = (existing ?? Enumerable.Empty<RuleBase>()).ToList();

            InitializeComponent();
            WindowSizing.Clamp(this);
            BuildRecommendations();

            StartupCheck.IsChecked = _settings.RunAtStartup;
            RefreshServiceText();
            PreviewKeyDown += (sender, args) =>
            {
                if (args.Key != Key.Escape)
                    return;

                args.Handled = true;
                OnSkip(SkipButton, new RoutedEventArgs());
            };
        }

        public bool Completed => _save.Completed;

        private void RefreshServiceText()
        {
            var running = _host.ServiceRunning;
            ServiceText.Text = running
                ? "EverDefault 已连接后台保护。"
                : "后台保护还没有运行，请先点下面的按钮启动。";
            StartServiceButton.Visibility = running ? Visibility.Collapsed : Visibility.Visible;
            UpdateStartButton();
        }

        private void UpdateStartButton()
        {
            var selected = _recommendations.Any(r => r.IsSelected && r.Available);
            var available = _save.RulesSubmitted ? _save.RulesSaved : selected;
            StartButton.IsEnabled = !_finishing && _host.ServiceRunning && available;
            StartButton.ToolTip = !_host.ServiceRunning ? "请先启动后台保护。"
                : _save.RulesSubmitted ? (_save.RulesSaved ? "已保存的保护不会再次提交。" : "请先关闭向导核对保护列表。")
                : selected ? null : "请至少勾选一项建议保护。";
        }

        private void OnRecommendationToggled(object sender, RoutedEventArgs e)
        {
            UpdateStartButton();
        }

        private void OnSelectAll(object sender, RoutedEventArgs e)
        {
            if (_finishing || _save.RulesSubmitted) return;
            foreach (var recommendation in _recommendations)
            {
                if (recommendation.Available)
                    recommendation.IsSelected = true;
            }
            UpdateStartButton();
        }

        private void OnSelectNone(object sender, RoutedEventArgs e)
        {
            if (_finishing || _save.RulesSubmitted) return;
            foreach (var recommendation in _recommendations)
                recommendation.IsSelected = false;
            UpdateStartButton();
        }

        private void OnStartService(object sender, RoutedEventArgs e)
        {
            if (!StartServiceButton.IsEnabled)
                return;

            StartServiceButton.IsEnabled = false;
            StartServiceButton.Content = "正在启动…";
            ServiceText.Text = "正在启动后台保护…";
            ServiceConnector.TryStart(_host);

            if (_serviceTimer != null)
            {
                _serviceTimer.Stop();
                _serviceTimer = null;
            }

            var attempts = 0;
            var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(500) };
            _serviceTimer = timer;
            timer.Tick += (s, args) =>
            {
                attempts++;
                if (_host.ServiceRunning || attempts >= 24)
                {
                    timer.Stop();
                    if (ReferenceEquals(_serviceTimer, timer))
                        _serviceTimer = null;
                    StartServiceButton.Content = "启动后台保护";
                    StartServiceButton.IsEnabled = true;
                    _host.Refresh();
                    RefreshServiceText();
                    if (!_host.ServiceRunning)
                        ServiceText.Text = "后台保护还没有连接上，请稍后再试或到设置里检查运行模式。";
                    return;
                }

                ServiceText.Text = "正在启动后台保护…";
                _host.Refresh();
            };
            timer.Start();
        }

        protected override void OnClosed(EventArgs e)
        {
            if (_serviceTimer != null)
            {
                _serviceTimer.Stop();
                _serviceTimer = null;
            }

            base.OnClosed(e);
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            base.OnClosing(e);
            if (_finishing) e.Cancel = true;
        }

        private void BuildRecommendations()
        {
            Add("默认浏览器（网页链接）", null, new[] { "http", "https" });
            Add("邮件客户端（邮件链接）", null, new[] { "mailto" });
            Add("PDF 阅读器", new[] { ".pdf" }, null);
            Add("图片查看器", new[] { ".jpg", ".jpeg", ".png", ".gif", ".webp", ".bmp" }, null);
            Add("视频播放器", new[] { ".mp4", ".mkv", ".avi", ".mov" }, null);
            Add("音乐播放器", new[] { ".mp3", ".flac", ".wav", ".m4a" }, null);
            Add("压缩包工具", new[] { ".zip", ".rar", ".7z" }, null);
            Add("文本编辑器", new[] { ".txt", ".md" }, null);

            RecommendationList.ItemsSource = _recommendations;
        }

        private void Add(string title, IList<string> extensions, IList<string> protocols)
        {
            var recommendation = new Recommendation(title, extensions, protocols);
            var app = FindCurrentApp(recommendation);
            var covered = IsFullyCovered(recommendation);

            recommendation.Available = app != null && !covered;
            recommendation.Detail = covered
                ? (app == null ? "已保护" : app + " · 已保护")
                : app == null
                    ? "未设置默认程序"
                    : "当前：" + app;
            recommendation.IsSelected = app != null && !covered;

            _recommendations.Add(recommendation);
        }

        private bool IsFullyCovered(Recommendation recommendation)
        {
            var any = false;
            foreach (var extension in recommendation.Extensions)
            {
                var entry = AssociationCatalog.Resolve(extension, AssociationKind.FileExtension);
                if (entry == null)
                    continue;

                any = true;
                if (!ProtectionBuilder.IsCovered(_existing, entry))
                    return false;
            }

            foreach (var protocol in recommendation.Protocols)
            {
                var entry = AssociationCatalog.Resolve(protocol, AssociationKind.UrlProtocol);
                if (entry == null)
                    continue;

                any = true;
                if (!ProtectionBuilder.IsCovered(_existing, entry))
                    return false;
            }

            return any;
        }

        private bool IsCovered(string target, bool protocol)
        {
            if (protocol)
            {
                var entry = AssociationCatalog.Resolve(target, AssociationKind.UrlProtocol);
                return entry != null && ProtectionBuilder.IsCovered(_existing, entry);
            }

            var fileEntry = AssociationCatalog.Resolve(target, AssociationKind.FileExtension);
            return fileEntry != null && ProtectionBuilder.IsCovered(_existing, fileEntry);
        }

        private static string FindCurrentApp(Recommendation recommendation)
        {
            foreach (var extension in recommendation.Extensions)
            {
                var entry = AssociationCatalog.Resolve(extension, AssociationKind.FileExtension);
                if (entry != null && !string.IsNullOrWhiteSpace(entry.AppName))
                    return entry.AppName;
            }

            foreach (var protocol in recommendation.Protocols)
            {
                var entry = AssociationCatalog.Resolve(protocol, AssociationKind.UrlProtocol);
                if (entry != null && !string.IsNullOrWhiteSpace(entry.AppName))
                    return entry.AppName;
            }

            return null;
        }

        private async void OnStart(object sender, RoutedEventArgs e)
        {
            await FinishAsync(false);
        }

        private async void OnSkip(object sender, RoutedEventArgs e)
        {
            if (_finishing) return;
            if (_save.RulesSubmitted)
            {
                DialogResult = false;
                return;
            }
            await FinishAsync(true);
        }

        private async Task FinishAsync(bool skip)
        {
            if (_finishing || Completed || (_save.RulesSubmitted && !_save.RulesSaved)) return;
            if (!_host.ServiceRunning)
            {
                RefreshServiceText();
                SetStatus("后台服务未连接，暂时无法保存。可以先关闭向导，稍后再试。", true);
                return;
            }

            _finishing = true;
            SetSavingState();
            try
            {
                List<string> payload = null;
                if (!skip && !_save.RulesSaved)
                {
                    var selected = _recommendations.Where(r => r.IsSelected && r.Available).ToList();
                    if (selected.Count == 0)
                    {
                        SetStatus("请至少勾选一项。", true);
                        return;
                    }

                    var extensions = selected.SelectMany(r => r.Extensions)
                        .Where(ext => !IsCovered(ext, false)).ToList();
                    var protocols = selected.SelectMany(r => r.Protocols)
                        .Where(p => !IsCovered(p, true)).ToList();
                    if (extensions.Count > 0 || protocols.Count > 0)
                    {
                        var rules = ProtectionBuilder.BuildCurrentRules(extensions, protocols);
                        if (rules.Count == 0)
                        {
                            SetStatus("没有读取到当前默认程序，请稍后再试。", true);
                            return;
                        }
                        payload = rules.Select(RuleCodec.Serialize).ToList();
                    }
                }

                SetStatus(payload == null ? "正在保存设置…" : "正在保存保护和设置…", false);
                var error = await _save.SaveAsync(_host, _settings, StartupCheck.IsChecked == true, payload);
                if (error != null)
                {
                    SetStatus(error, true);
                    if (_save.RulesSubmitted) _host.Refresh();
                    return;
                }

                _host.ApplyUserSettings(_save.SavedSettings);
                _host.Refresh();
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                if (Completed) _host.ShowWarning("设置已保存，界面刷新失败。" + ex.Message);
                else SetStatus("无法完成首次设置。" + ex.Message, true);
            }
            finally
            {
                _finishing = false;
                SetSavingState();
            }
            if (Completed) DialogResult = !skip;
        }

        private void SetSavingState()
        {
            // The recommendation list and its select-all actions share one container.
            var choices = RecommendationList.Parent as UIElement ?? RecommendationList;
            choices.IsEnabled = !_finishing && !_save.RulesSubmitted;
            StartupCheck.IsEnabled = !_finishing && (!_save.RulesSubmitted || _save.RulesSaved);
            SkipButton.IsEnabled = !_finishing;
            SkipButton.Content = _save.RulesSubmitted ? "稍后再说" : "跳过";
            StartButton.Content = _save.RulesSaved ? "仅存设置" : "开始保护";
            RefreshServiceText();
        }

        private void SetStatus(string text, bool error)
        {
            StatusText.Text = text;
            StatusText.Foreground = TryFindResource(error ? "DangerBrush" : "TextSecondaryBrush") as Brush
                                    ?? Brushes.Gray;
        }
    }
}
