using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using EverDefault.Core.Model;

namespace EverDefault.App
{
    /// <summary>
    /// The single rule-creation surface: a simplified "basic" tab and the raw "advanced" tab.
    /// Both tabs edit the same draft and return one or more rules on save.
    /// </summary>
    public partial class RuleEditorWindow : DialogWindow
    {
        private readonly RuleModule _module;
        private readonly RuleBase _existing;
        private RuleBase _draft;
        private bool _syncing;
        private bool _hasAdvancedEdits;

        public RuleEditorWindow(IAppHost host, RuleModule module, RuleBase existing = null)
        {
            _module = module;
            _existing = existing;

            InitializeComponent();
            WindowSizing.Clamp(this);

            Basic.SetHost(host);
            Basic.Configure(module);
            Advanced.Configure(module);
            Advanced.SetEmbedded(true);

            Basic.AdvancedRequested += (s, e) => SelectAdvanced();
            Basic.SelectionChanged += (s, e) => AdvancedTab.IsEnabled = true;

            Title = existing == null ? "添加保护" : "编辑保护";

            // The basic tab only exists for the friendly default-app and This PC flows.
            // Custom registry rules are edited in the advanced tab only.
            var customRegistry = module == RuleModule.CustomRegistry;
            BasicTab.Visibility = customRegistry ? Visibility.Collapsed : Visibility.Visible;

            if (existing != null)
            {
                _draft = existing;
                if (!customRegistry)
                    Basic.LoadRule(existing);
                Advanced.LoadRule(existing);

                var appRule = existing as DefaultAppRule;
                var protocolRule = appRule != null
                                   && appRule.Protocols != null
                                   && appRule.Protocols.Count > 0;
                Tabs.SelectedIndex = module == RuleModule.DefaultApp && !protocolRule ? 0 : 1;
            }
            else
            {
                Tabs.SelectedIndex = customRegistry ? 1 : 0;
            }
        }

        /// <summary>The rules the user confirmed.</summary>
        public List<RuleBase> Rules { get; private set; }

        // The owner may receive a replacement rule while the modal editor is open.
        internal Func<bool> ExistingStillCurrent { get; set; }

        private void SelectAdvanced()
        {
            AdvancedTab.IsEnabled = true;
            Tabs.SelectedIndex = 1;
        }

        private void OnTabChanged(object sender, SelectionChangedEventArgs e)
        {
            // SelectionChanged bubbles from lists and combo boxes inside the form.
            if (_syncing || !IsLoaded || !ReferenceEquals(e.OriginalSource, Tabs))
                return;

            _syncing = true;
            try
            {
                if (Tabs.SelectedIndex == 1)
                {
                    string error;
                    var rules = BuildBasicDraft(out error);
                    if (rules != null && rules.Count > 1)
                    {
                        ErrorText.Text = RuleDraft.BasicSaveError(_existing != null, _hasAdvancedEdits, rules.Count)
                            ?? "当前选择了多个目标，保存时会分别创建保护。高级配置一次只能编辑一个目标。";
                        AdvancedTab.IsEnabled = false;
                        Tabs.SelectedIndex = 0;
                        return;
                    }

                    ErrorText.Text = rules == null && _draft is DefaultAppRule app && !AppTargetDraft.NeedsAdvanced(app)
                        ? "基础配置未应用，已保留原草稿。" + error
                        : string.Empty;
                    if (rules != null && rules.Count == 1)
                        _draft = rules[0];

                    if (_draft != null)
                        Advanced.LoadRule(_draft);
                }
                else
                {
                    // A visit to Advanced without edits must not turn a basic selection
                    // into a different set of targets or re-read the current defaults.
                    if (!Advanced.IsDirty && _draft is DefaultAppRule)
                    {
                        ErrorText.Text = string.Empty;
                        return;
                    }
                    string error;
                    var rule = Advanced.BuildRule(out error);
                    if (rule == null && Advanced.IsDirty)
                    {
                        Tabs.SelectedIndex = 1;
                        ErrorText.Text = error ?? "请先修正当前草稿。";
                        return;
                    }
                    if (rule != null)
                    {
                        // Loading either tab marks the editor clean. Remember earlier edits
                        // until this dialog closes, including after repeated tab switches.
                        _hasAdvancedEdits |= Advanced.IsDirty;
                        ErrorText.Text = string.Empty;
                        _draft = rule;
                        Basic.LoadRule(rule);
                    }
                }
            }
            finally
            {
                _syncing = false;
            }
        }

        private List<RuleBase> BuildBasicDraft(out string error)
        {
            var rules = Basic.BuildRules(out error);
            if (rules != null && rules.Count == 1)
                RuleDraft.KeepAdvancedOptions(_draft, rules[0]);
            return rules;
        }

        private void OnSave(object sender, RoutedEventArgs e)
        {
            if (_existing != null && ExistingStillCurrent != null && !ExistingStillCurrent())
            {
                ErrorText.Text = "后台已断开或此规则已变更，未覆盖。请保留需要的修改，核对最新规则后再编辑。";
                return;
            }

            string error;
            List<RuleBase> rules;

            if (Tabs.SelectedIndex == 0)
            {
                rules = BuildBasicDraft(out error);
            }
            else
            {
                var rule = Advanced.BuildRule(out error);
                // Keep validation, but don't rewrite an untouched rule through UI fields.
                if (rule != null && !Advanced.IsDirty && _draft is DefaultAppRule)
                    rule = RuleClone.Clone(_draft);
                rules = rule == null ? null : new List<RuleBase> { rule };
            }

            if (rules == null || rules.Count == 0)
            {
                ErrorText.Text = error ?? "请先完成配置。";
                return;
            }

            error = RuleDraft.BasicSaveError(_existing != null, _hasAdvancedEdits, rules.Count);
            if (error != null)
            {
                ErrorText.Text = error;
                return;
            }

            foreach (var rule in rules)
            {
                if (string.IsNullOrWhiteSpace(rule.Name))
                    rule.Name = RuleNaming.Suggest(rule);

                if (rule.IntervalSeconds <= 0)
                    rule.IntervalSeconds = 60;

                if (_existing != null && rules.Count == 1)
                {
                    rule.Id = _existing.Id;
                    rule.CreatedUtc = _existing.CreatedUtc;
                    rule.Priority = _existing.Priority;
                    rule.MinOs = _existing.MinOs;
                    rule.MaxOs = _existing.MaxOs;
                    rule.PausedUntilUtc = _existing.PausedUntilUtc;
                }
            }

            Rules = rules;
            DialogResult = true;
        }
    }
}
