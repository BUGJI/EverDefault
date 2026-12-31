using System;
using System.Collections.Generic;
using System.Windows;
using EverDefault.Core.Model;

namespace EverDefault.App
{
    public sealed class ConflictRow
    {
        public ConflictRow(RuleBase rule)
        {
            Rule = rule;
        }

        public RuleBase Rule { get; private set; }

        public string Title
        {
            get { return string.IsNullOrWhiteSpace(Rule.Name) ? "未命名保护" : Rule.Name; }
        }

        public string Detail
        {
            get
            {
                var module = Rule.Module == RuleModule.DefaultApp ? "默认应用"
                    : Rule.Module == RuleModule.NameSpace ? "此电脑" : "自定义注册表";
                return module + " · " + (Rule.Enabled ? "启用中" : "已停用");
            }
        }
    }

    /// <summary>Lets the user disable one side of a conflicting pair.</summary>
    public partial class ConflictResolverWindow : DialogWindow
    {
        private readonly IAppHost _host;
        private readonly ConflictResolution _resolution;

        public ConflictResolverWindow(IAppHost host, IEnumerable<RuleBase> rules, IEnumerable<Guid> ids)
        {
            _host = host;
            InitializeComponent();
            WindowSizing.Clamp(this);

            _resolution = new ConflictResolution(host, rules, ids);
            RuleList.ItemsSource = _resolution.Rows;
            Closed += (sender, args) => _resolution.Close();
        }

        private async void OnDisable(object sender, RoutedEventArgs e)
        {
            var row = (sender as FrameworkElement)?.DataContext as ConflictRow;
            if (!_resolution.CanDisable(row))
                return;

            RuleList.IsEnabled = false;
            var warning = await _resolution.DisableAsync(row);
            if (_resolution.Closed)
                return;

            RuleList.ItemsSource = _resolution.Rows;
            RuleList.IsEnabled = true;
            if (_resolution.Rows.Count == 0)
                DialogResult = warning == null;
            if (warning != null)
                _host.ShowWarning(warning);
        }
    }
}
