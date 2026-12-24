using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Linq;
using System.Windows;
using EverDefault.Core.Model;
using EverDefault.Registry.Associations;

namespace EverDefault.App
{
    public sealed class AdoptRow : ObservableObject
    {
        private bool _selected;

        public AdoptRow(AssociationAppGroup group, int covered)
        {
            Group = group;
            Covered = covered;
            _selected = group.Entries.Count > covered;
        }

        public AssociationAppGroup Group { get; private set; }

        public int Covered { get; private set; }

        public string Title
        {
            get { return Group.AppName ?? "未知程序"; }
        }

        public string Summary
        {
            get { return Group.Summary; }
        }

        public string Note
        {
            get
            {
                if (Covered == 0)
                    return string.Empty;
                return "其中 " + Covered + " 项已经在保护中。";
            }
        }

        public bool IsSelected
        {
            get { return _selected; }
            set { Set(ref _selected, value); }
        }
    }

    /// <summary>Reads the current defaults and turns selected applications into rules.</summary>
    public partial class AdoptDefaultsWindow : DialogWindow
    {
        private readonly List<RuleBase> _existing;
        private List<AdoptRow> _rows = new List<AdoptRow>();

        public AdoptDefaultsWindow(IEnumerable<RuleBase> existing)
        {
            _existing = (existing ?? Enumerable.Empty<RuleBase>()).ToList();
            InitializeComponent();
            WindowSizing.Clamp(this);
            LoadGroups();
        }

        public List<DefaultAppRule> Rules { get; private set; }

        private void LoadGroups()
        {
            var entries = AssociationCatalog.LoadCurrentUser();
            var groups = AssociationCatalog.GroupByApp(entries);

            _rows = groups.Select(group =>
            {
                var covered = group.Entries.Count(entry => ProtectionBuilder.IsCovered(_existing, entry));
                var row = new AdoptRow(group, covered);
                row.PropertyChanged += (s, e) =>
                {
                    if (e.PropertyName == "IsSelected")
                        UpdateApplyState();
                };
                return row;
            }).ToList();

            GroupList.ItemsSource = _rows;
            StatusText.Text = _rows.Count == 0
                ? "没有读取到当前默认程序。"
                : "找到 " + _rows.Count + " 个程序。";
            UpdateApplyState();
        }

        private void UpdateApplyState()
        {
            var selected = _rows.Count(r => r.IsSelected);
            ApplyButton.IsEnabled = selected > 0;
            ApplyButton.Content = selected > 0 ? "保护选中项 (" + selected + ")" : "保护选中项";
        }

        private void OnSelectAll(object sender, RoutedEventArgs e)
        {
            foreach (var row in _rows)
                row.IsSelected = true;
            GroupList.Items.Refresh();
            UpdateApplyState();
        }

        private void OnSelectNone(object sender, RoutedEventArgs e)
        {
            foreach (var row in _rows)
                row.IsSelected = false;
            GroupList.Items.Refresh();
            UpdateApplyState();
        }

        private void OnApply(object sender, RoutedEventArgs e)
        {
            var selected = _rows.Where(r => r.IsSelected).ToList();
            if (selected.Count == 0)
            {
                StatusText.Text = "请至少勾选一个程序。";
                return;
            }

            var groups = new List<AssociationAppGroup>();
            foreach (var row in selected)
            {
                var filtered = new AssociationAppGroup
                {
                    AppName = row.Group.AppName,
                    AppPath = row.Group.AppPath
                };

                foreach (var entry in row.Group.Entries)
                {
                    if (!ProtectionBuilder.IsCovered(_existing, entry))
                        filtered.Entries.Add(entry);
                }

                if (filtered.Entries.Count > 0)
                    groups.Add(filtered);
            }

            Rules = ProtectionBuilder.BuildRulesFromAssociations(groups);
            if (Rules.Count == 0)
            {
                StatusText.Text = "这些项目已经在保护中，没有需要新增的内容。";
                return;
            }

            DialogResult = true;
        }
    }
}
