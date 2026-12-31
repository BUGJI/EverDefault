using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using EverDefault.Core.Model;

namespace EverDefault.App
{
    /// <summary>One extension and the ProgId resolved for the chosen application.</summary>
    public sealed class MappingRow
    {
        public string Extension { get; set; }

        public string ProgId { get; set; }

        public string Status
        {
            get { return string.IsNullOrWhiteSpace(ProgId) ? "不支持" : ProgId; }
        }
    }

    /// <summary>
    /// Re-targets an existing group of extensions to a new application: pick the app,
    /// resolve each extension's ProgId from the registry, and return the new mapping.
    /// </summary>
    public partial class ChangeAppWindow : DialogWindow
    {
        private readonly List<string> _extensions;
        private readonly List<AppInfo> _apps = new List<AppInfo>();
        private List<MappingRow> _rows = new List<MappingRow>();
        private AppInfo _scannedApp;
        private bool _initialized;

        public ChangeAppWindow(IList<string> extensions, string currentApp)
        {
            InitializeComponent();

            _extensions = (extensions ?? new List<string>())
                .Select(DefaultAppRule.NormalizeExtension)
                .Where(e => e != null)
                .Distinct()
                .ToList();

            HeaderText.Text = "为「" + (currentApp ?? "默认应用规则") + "」重新选择应用，共 " + _extensions.Count + " 个扩展名。";

            _apps.AddRange(AppScanner.LoadApplications());

            AppBox.ItemsSource = _apps;
            if (_apps.Count > 0)
                AppBox.SelectedIndex = 0;
            _initialized = true;
        }

        private void OnAppChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_initialized)
                return;

            _scannedApp = null;
            _rows = new List<MappingRow>();
            PreviewList.ItemsSource = null;
            ApplyButton.IsEnabled = false;
            var app = AppBox.SelectedItem as AppInfo;
            StatusText.Text = app == null
                ? "请先选择一个应用，或点“浏览...”指定 exe。"
                : "已选择 " + app.ExeName + "，点“扫描”生成预览。";
        }

        public List<string> Extensions { get; private set; }

        public Dictionary<string, string> ProgIdMap { get; private set; }

        public string AppName { get; private set; }

        public string AppPath { get; private set; }

        private void OnBrowse(object sender, RoutedEventArgs e)
        {
            var app = AppScanner.Browse(this, _apps);
            if (app == null)
                return;

            AppBox.Items.Refresh();
            AppBox.SelectedItem = app;
            StatusText.Text = "已选择：" + app.ExePath + "，点“扫描”。";
        }

        private async void OnScan(object sender, RoutedEventArgs e)
        {
            var app = AppBox.SelectedItem as AppInfo;
            if (app == null)
            {
                StatusText.Text = "请先选择一个应用，或点“浏览...”指定 exe。";
                return;
            }

            ScanButton.IsEnabled = false;
            ApplyButton.IsEnabled = false;
            PreviewList.ItemsSource = null;
            _scannedApp = null;
            _rows = new List<MappingRow>();
            StatusText.Text = "正在扫描 " + app.ExeName + " ...";

            Dictionary<string, string> lookup;
            try
            {
                var scanned = await AppScanner.ScanAsync(app);
                lookup = AppFormats.FlattenByExtension(scanned);
            }
            catch (Exception ex)
            {
                StatusText.Text = "扫描失败：" + ex.Message;
                ScanButton.IsEnabled = true;
                return;
            }

            ScanButton.IsEnabled = true;

            if (!ReferenceEquals(AppBox.SelectedItem, app))
            {
                StatusText.Text = "扫描期间更改了应用，请重新点“扫描”。";
                return;
            }

            _scannedApp = app;
            _rows = new List<MappingRow>();
            foreach (var extension in _extensions)
            {
                string progId;
                lookup.TryGetValue(extension, out progId);
                _rows.Add(new MappingRow { Extension = extension, ProgId = progId });
            }

            PreviewList.ItemsSource = _rows;
            var error = AppTargetDraft.RetargetError(_extensions, _rows);
            ApplyButton.IsEnabled = error == null;
            StatusText.Text = error ?? "支持原规则中的全部 " + _extensions.Count + " 个扩展名。";
        }

        private void OnApply(object sender, RoutedEventArgs e)
        {
            var app = AppBox.SelectedItem as AppInfo;
            if (app == null)
            {
                StatusText.Text = "请先选择应用。";
                return;
            }

            if (!AppTargetDraft.SameApp(_scannedApp, app))
            {
                StatusText.Text = "应用已更改，请先点“扫描”生成预览。";
                ApplyButton.IsEnabled = false;
                return;
            }

            var error = AppTargetDraft.RetargetError(_extensions, _rows);
            if (error != null)
            {
                StatusText.Text = error;
                ApplyButton.IsEnabled = false;
                return;
            }

            Extensions = new List<string>(_extensions);
            ProgIdMap = _rows.ToDictionary(row => row.Extension, row => row.ProgId, StringComparer.OrdinalIgnoreCase);
            AppName = app.DisplayName;
            AppPath = app.ExePath;
            DialogResult = true;
        }
    }
}
