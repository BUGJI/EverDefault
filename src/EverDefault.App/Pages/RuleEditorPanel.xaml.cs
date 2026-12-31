using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Threading;
using EverDefault.Core.Model;

namespace EverDefault.App
{
    /// <summary>Inline form for creating or editing a single rule of one module.</summary>
    public partial class RuleEditorPanel : UserControl
    {
        private static readonly Visibility Hidden = Visibility.Collapsed;
        private static readonly Visibility Shown = Visibility.Visible;

        private readonly DispatcherTimer _statusTimer;
        private RuleModule _module = RuleModule.CustomRegistry;
        private RuleEditorDraft _draft;
        private bool _nameTouched;
        private bool _suppressName;
        private bool _loading;
        private bool _dirty;
        private bool _inlineMode;
        private bool _embedded;
        private bool _serviceAvailable;
        private string _lastSuggestion = string.Empty;

        public RuleEditorPanel()
        {
            InitializeComponent();

            ModeBox.ItemsSource = Display.Options<RuleMode>(Display.Mode);
            NsMatchTypeBox.ItemsSource = Display.Options<NameSpaceMatchType>(Display.NsMatch);
            NsScopeBox.ItemsSource = Display.Options<NameSpaceDeleteScope>(Display.NsScope);
            MatchTypeBox.ItemsSource = Display.Options<ValueMatchType>(Display.ValueMatch);
            OnMismatchBox.ItemsSource = Display.Options<RuleAction>(Display.Action);
            ExpectedKindBox.ItemsSource = new[] { "String", "DWord", "QWord", "MultiString", "Binary" };

            _statusTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
            _statusTimer.Tick += (sender, args) =>
            {
                _statusTimer.Stop();
                StatusText.Visibility = Hidden;
            };

            Clear();

            NameBox.TextChanged += OnNameChanged;
            AppNameBox.TextChanged += OnFieldChanged;
            ExtensionsBox.TextChanged += OnFieldChanged;
            ProtocolsBox.TextChanged += OnFieldChanged;
            ProgIdBox.TextChanged += OnFieldChanged;
            ProtocolProgIdBox.TextChanged += OnFieldChanged;
            NsPatternBox.TextChanged += OnFieldChanged;
            KeyPatternsBox.TextChanged += OnFieldChanged;
            ValueNameBox.TextChanged += OnFieldChanged;

            Track(NameBox);
            Track(IntervalBox);
            Track(AppNameBox);
            Track(ExtensionsBox);
            Track(ProtocolsBox);
            Track(ProgIdBox);
            Track(ProtocolProgIdBox);
            Track(NsPathsBox);
            Track(NsPatternBox);
            Track(KeyPatternsBox);
            Track(ValueNameBox);
            Track(ExpectedKindBox);
            ExpectedKindBox.AddHandler(
                TextBoxBase.TextChangedEvent,
                new TextChangedEventHandler(OnEditedText));
            Track(ExpectedDataBox);
            Track(PolicyKeyBox);
            Track(ModeBox);
            Track(ActionBox);
            Track(NsMatchTypeBox);
            Track(NsScopeBox);
            Track(MatchTypeBox);
            Track(OnMismatchBox);
            Track(EnabledBox);
            Track(OpenWithBox);
            Track(FileAssocBox);
            Track(RefreshShellBox);
        }

        public event EventHandler SaveRequested;

        public event EventHandler ResetRequested;

        internal NewRuleDraft NewDraft { get; private set; }

        internal RuleBase EditingBase => _draft.Original;

        // A navigation reset may replace the form while its previous save is pending.
        internal int DraftVersion { get; private set; }

        public Guid? EditingId => EditingBase?.Id;

        public bool IsDirty
        {
            get { return _dirty; }
        }

        public bool IsNewDraft
        {
            get { return NewDraft != null; }
        }

        public bool HasDraft
        {
            get { return IsNewDraft || EditingBase != null; }
        }

        internal bool BasedOn(RuleBase rule)
        {
            return EditingBase != null && RuleDraft.StillCurrent(EditingBase, rule, true);
        }

        public bool CanSave
        {
            get { return SaveButton.IsEnabled; }
            set
            {
                _serviceAvailable = value;
                // Polling and command completion must not erase a server-side error.
                UpdateSaveState(showValidation: false);
            }
        }

        /// <summary>Hides the save/reset footer when hosted as the "advanced" tab.</summary>
        public void SetEmbedded(bool embedded)
        {
            _embedded = embedded;
            UpdateFooterVisibility();
        }

        /// <summary>
        /// In the main-window rule pages, an empty editor means "nothing selected" rather than
        /// "ready for a new rule"; the user clicks New to explicitly start a draft.
        /// </summary>
        public void SetInlineMode(bool inline)
        {
            _inlineMode = inline;
            UpdateEmptyState();
        }

        public void Configure(RuleModule module)
        {
            _module = module;
            _loading = true;
            try
            {
                AppSection.Visibility = module == RuleModule.DefaultApp ? Shown : Hidden;
                NsSection.Visibility = module == RuleModule.NameSpace ? Shown : Hidden;
                CustomSection.Visibility = module == RuleModule.CustomRegistry ? Shown : Hidden;

                ActionBox.ItemsSource = ActionOptions(module);
                if (!(ActionBox.SelectedValue is RuleAction))
                    ActionBox.SelectedValue = RuleAction.Restore;
            }
            finally
            {
                _loading = false;
            }

            _nameTouched = false;
            UpdateConditionalVisibility();
            UpdateKind();
            UpdateEmptyState();
            UpdateSaveState();
        }

        /// <summary>
        /// "WritePolicy" is only meaningful for CustomRegistry, so hide it from the other modules'
        /// action dropdown. The custom editor shows a single action dropdown instead.
        /// </summary>
        private static List<EnumOption> ActionOptions(RuleModule module)
        {
            var options = Display.Options<RuleAction>(Display.Action);
            if (module == RuleModule.CustomRegistry)
                return options;

            return options
                .Where(o => !(o.Value is RuleAction) || (RuleAction)o.Value != RuleAction.WritePolicy)
                .ToList();
        }

        public void BeginNew()
        {
            ResetDraft(true);
            FocusName();
        }

        public void Clear() => ResetDraft(false);

        private void ResetDraft(bool creating)
        {
            _loading = true;
            _suppressName = true;
            try
            {
                ResetFields(null);
                NewDraft = creating ? new NewRuleDraft() : null;
                _nameTouched = false;
            }
            finally
            {
                _suppressName = false;
                _loading = false;
            }

            _lastSuggestion = ComputeSuggestion();
            MarkClean();
            UpdateKind();
            UpdateConditionalVisibility();
            UpdateEmptyState();
        }

        public void FocusName()
        {
            if (NameBox.Visibility != Visibility.Visible)
                return;

            NameBox.Focus();
            NameBox.SelectAll();
        }

        public void ShowError(string error)
        {
            ClearStatus();
            ValidationText.Text = string.IsNullOrWhiteSpace(error) ? "规则无效。" : error;
            ValidationText.Visibility = Shown;
        }

        public void ShowStatus(string message)
        {
            StatusText.Text = message ?? string.Empty;
            StatusText.Visibility = Shown;
            _statusTimer.Stop();
            _statusTimer.Start();
        }

        private void ClearStatus()
        {
            _statusTimer.Stop();
            StatusText.Visibility = Hidden;
        }

        public void AcceptSaved(RuleBase rule)
        {
            if (rule == null)
                return;

            // A saved edit may have removed mappings. Do not keep them for the next edit.
            _draft = new RuleEditorDraft(rule);
            UpdateAppMapHint();
            NewDraft = null;
            _lastSuggestion = ComputeSuggestion();
            _nameTouched = true;
            MarkClean();
            UpdateKind();
            UpdateEmptyState();
        }

        private void ResetFields(RuleBase original)
        {
            _draft = new RuleEditorDraft(original);
            DraftVersion++;
            ClearStatus();
            FormScroll.ScrollToTop();
            NameBox.Text = string.Empty;
            ModeBox.SelectedValue = RuleMode.Monitor;
            ActionBox.SelectedValue = RuleAction.Restore;
            EnabledBox.IsChecked = true;
            IntervalBox.Text = "60";

            AppNameBox.Text = string.Empty;
            ExtensionsBox.Text = string.Empty;
            ProtocolsBox.Text = string.Empty;
            ProgIdBox.Text = string.Empty;
            ProtocolProgIdBox.Text = string.Empty;
            OpenWithBox.IsChecked = true;
            FileAssocBox.IsChecked = true;
            ProgIdAdvanced.IsExpanded = false;
            UpdateAppMapHint();

            NsPathsBox.Text = string.Empty;
            NsMatchTypeBox.SelectedValue = NameSpaceMatchType.Guid;
            NsPatternBox.Text = string.Empty;
            NsScopeBox.SelectedValue = NameSpaceDeleteScope.NameSpaceOnly;
            RefreshShellBox.IsChecked = false;

            KeyPatternsBox.Text = string.Empty;
            ValueNameBox.Text = string.Empty;
            MatchTypeBox.SelectedValue = ValueMatchType.AnyChange;
            ExpectedKindBox.Text = string.Empty;
            ExpectedDataBox.Text = string.Empty;
            OnMismatchBox.SelectedValue = RuleAction.Restore;
            PolicyKeyBox.Text = string.Empty;

            ValidationText.Text = string.Empty;
            ValidationText.Visibility = Hidden;
        }

        public void LoadRule(RuleBase rule)
        {
            if (rule == null)
            {
                Clear();
                return;
            }

            _loading = true;
            _suppressName = true;
            try
            {
                ResetFields(rule);
                NewDraft = null;

                NameBox.Text = rule.Name;
                ModeBox.SelectedValue = rule.Mode;
                ActionBox.SelectedValue = rule.Action;
                EnabledBox.IsChecked = rule.Enabled;
                IntervalBox.Text = rule.IntervalSeconds.ToString();

                var app = rule as DefaultAppRule;
                if (app != null)
                {
                    AppNameBox.Text = app.AppName;
                    ExtensionsBox.Text = JoinTargets(app.Extensions, ", ");
                    ProtocolsBox.Text = JoinTargets(app.Protocols, ", ");
                    ProgIdBox.Text = app.ProgId;
                    ProtocolProgIdBox.Text = app.ProtocolProgId;
                    OpenWithBox.IsChecked = app.ManageOpenWith;
                    FileAssocBox.IsChecked = app.ManageFileAssociation;
                }

                var nameSpace = rule as NameSpaceRule;
                if (nameSpace != null)
                {
                    NsPathsBox.Text = JoinTargets(nameSpace.PathPatterns, Environment.NewLine);
                    NsMatchTypeBox.SelectedValue = nameSpace.MatchType;
                    NsPatternBox.Text = nameSpace.MatchPattern;
                    NsScopeBox.SelectedValue = nameSpace.DeleteScope;
                    RefreshShellBox.IsChecked = nameSpace.RefreshShell;
                }

                var custom = rule as CustomRegistryRule;
                if (custom != null)
                {
                    KeyPatternsBox.Text = JoinTargets(custom.KeyPatterns, Environment.NewLine);
                    ValueNameBox.Text = custom.ValueName;
                    MatchTypeBox.SelectedValue = custom.MatchType;
                    ExpectedKindBox.Text = custom.ExpectedKind;
                    ExpectedDataBox.Text = custom.ExpectedData;
                    OnMismatchBox.SelectedValue = custom.OnMismatch != RuleAction.Restore
                        ? custom.OnMismatch
                        : custom.Action;
                    PolicyKeyBox.Text = custom.PolicyKey;
                }

                _lastSuggestion = ComputeSuggestion();
                _nameTouched = true;
            }
            finally
            {
                _suppressName = false;
                _loading = false;
            }

            MarkClean();
            UpdateKind();
            UpdateConditionalVisibility();
            UpdateEmptyState();
            ProgIdAdvanced.IsExpanded = _draft.NeedsHandler || !string.IsNullOrWhiteSpace(ProgIdBox.Text)
                                        || !string.IsNullOrWhiteSpace(ProtocolProgIdBox.Text);
        }

        private void Track(Control control)
        {
            var textBox = control as TextBox;
            if (textBox != null)
            {
                textBox.TextChanged += OnEdited;
                return;
            }

            var combo = control as ComboBox;
            if (combo != null)
            {
                combo.SelectionChanged += OnEdited;
                return;
            }

            var check = control as CheckBox;
            if (check != null)
            {
                check.Checked += OnEdited;
                check.Unchecked += OnEdited;
            }
        }

        private void OnNameChanged(object sender, TextChangedEventArgs e)
        {
            if (_suppressName)
                return;

            if (string.IsNullOrWhiteSpace(NameBox.Text))
            {
                _nameTouched = false;
                RefreshAutoName();
                return;
            }

            _nameTouched = !string.Equals(NameBox.Text, _lastSuggestion, StringComparison.Ordinal);
        }

        private void OnFieldChanged(object sender, TextChangedEventArgs e)
        {
            RefreshAutoName();
        }

        private void OnNsScopeChanged(object sender, SelectionChangedEventArgs e)
        {
            if (NsScopeWarning == null)
                return;

            var scope = NsScopeBox.SelectedValue is NameSpaceDeleteScope
                ? (NameSpaceDeleteScope)NsScopeBox.SelectedValue
                : NameSpaceDeleteScope.NameSpaceOnly;

            NsScopeWarning.Visibility = scope == NameSpaceDeleteScope.NameSpaceOnly
                ? Visibility.Collapsed
                : Visibility.Visible;
        }

        private void OnEditedText(object sender, TextChangedEventArgs e)
        {
            OnEdited(sender, e);
        }

        private void OnEdited(object sender, EventArgs e)
        {
            if (_loading || _suppressName)
                return;

            ClearStatus();
            MarkDirty();
            UpdateConditionalVisibility();
            UpdateSaveState();
        }

        private void UpdateSaveState(bool showValidation = true)
        {
            var draft = ReadForm();
            var error = draft.Validate();
            SaveButton.IsEnabled = _serviceAvailable && error == null;
            if (!showValidation) return;
            if (draft.NeedsHandler) ProgIdAdvanced.IsExpanded = true;

            var show = error != null && (_dirty || EditingBase != null);
            ValidationText.Text = show ? error : string.Empty;
            ValidationText.Visibility = show ? Shown : Hidden;
        }

        private void MarkDirty()
        {
            if (_dirty)
                return;

            _dirty = true;
            DirtyText.Visibility = Shown;
        }

        private void MarkClean()
        {
            _dirty = false;
            DirtyText.Visibility = Hidden;
            UpdateSaveState();
        }

        private string ComputeSuggestion() => ReadForm().Suggest();

        private void RefreshAutoName()
        {
            if (_nameTouched || _suppressName)
                return;

            var suggestion = ComputeSuggestion();
            _lastSuggestion = suggestion;

            _suppressName = true;
            try
            {
                NameBox.Text = suggestion;
                NameBox.CaretIndex = NameBox.Text.Length;
            }
            finally
            {
                _suppressName = false;
            }
        }

        private void UpdateConditionalVisibility()
        {
            var mode = ModeBox.SelectedValue is RuleMode ? (RuleMode)ModeBox.SelectedValue : RuleMode.Monitor;
            IntervalRow.Visibility = mode == RuleMode.Schedule ? Shown : Hidden;

            var custom = _module == RuleModule.CustomRegistry;
            ActionRow.Visibility = custom ? Hidden : Shown;
            OnMismatchRow.Visibility = custom ? Shown : Hidden;

            var action = OnMismatchBox.SelectedValue is RuleAction
                ? (RuleAction)OnMismatchBox.SelectedValue
                : RuleAction.Restore;
            PolicyKeyRow.Visibility = custom && action == RuleAction.WritePolicy ? Shown : Hidden;

            var matchType = NsMatchTypeBox.SelectedValue is NameSpaceMatchType
                ? (NameSpaceMatchType)NsMatchTypeBox.SelectedValue
                : NameSpaceMatchType.Guid;
            NsPatternRow.Visibility = _module == RuleModule.NameSpace && matchType != NameSpaceMatchType.Guid
                ? Shown
                : Hidden;
        }

        private void UpdateKind()
        {
            var module = Display.Module(_module);
            EditorKindText.Text = IsNewDraft
                ? "新建" + module + "规则"
                : EditingBase != null ? "编辑" + module + "规则" : "未选择规则";
        }

        private void UpdateEmptyState()
        {
            var showForm = !_inlineMode || HasDraft;
            HeaderCard.Visibility = showForm ? Shown : Hidden;
            FormScroll.Visibility = showForm ? Shown : Hidden;
            EmptyState.Visibility = showForm ? Hidden : Shown;
            UpdateFooterVisibility();
        }

        private void UpdateFooterVisibility()
        {
            var showForm = !_inlineMode || HasDraft;
            FooterPanel.Visibility = _embedded || !showForm ? Hidden : Shown;
        }

        // Keep the WPF boundary here. Button, keyboard and embedded saves all
        // use the same validation and build path, regardless of button visibility.
        private RuleEditorDraft ReadForm()
        {
            var draft = _draft;
            draft.Module = _module;
            draft.Name = NameBox.Text;
            draft.Mode = ModeBox.SelectedValue as RuleMode? ?? RuleMode.Monitor;
            draft.Action = ActionBox.SelectedValue as RuleAction? ?? RuleAction.LogOnly;
            draft.Enabled = EnabledBox.IsChecked == true;
            draft.Interval = IntervalBox.Text;

            switch (_module)
            {
                case RuleModule.DefaultApp:
                    draft.SetTargets(ExtensionsBox.Text, ProtocolsBox.Text);
                    draft.AppName = AppNameBox.Text;
                    draft.ProgId = ProgIdBox.Text;
                    draft.ProtocolProgId = ProtocolProgIdBox.Text;
                    draft.ManageOpenWith = OpenWithBox.IsChecked == true;
                    draft.ManageFileAssociation = FileAssocBox.IsChecked == true;
                    break;
                case RuleModule.NameSpace:
                    draft.SetPaths(NsPathsBox.Text);
                    draft.NamespaceMatch = NsMatchTypeBox.SelectedValue as NameSpaceMatchType?;
                    draft.MatchPattern = NsPatternBox.Text;
                    draft.DeleteScope = NsScopeBox.SelectedValue as NameSpaceDeleteScope?;
                    draft.RefreshShell = RefreshShellBox.IsChecked == true;
                    break;
                case RuleModule.CustomRegistry:
                    draft.SetPaths(KeyPatternsBox.Text);
                    draft.ValueName = ValueNameBox.Text;
                    draft.ValueMatch = MatchTypeBox.SelectedValue as ValueMatchType?;
                    draft.ExpectedKind = ExpectedKindBox.Text;
                    draft.ExpectedData = ExpectedDataBox.Text;
                    draft.Action = OnMismatchBox.SelectedValue as RuleAction? ?? RuleAction.Restore;
                    draft.PolicyKey = PolicyKeyBox.Text;
                    break;
            }
            return draft;
        }

        public RuleBase BuildRule(out string error)
        {
            try { return ReadForm().Build(out error); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                error = ex.Message;
                return null;
            }
        }

        private void UpdateAppMapHint()
        {
            if (AppMapHint != null)
                AppMapHint.Visibility = _draft.HasMappings ? Shown : Hidden;
        }

        private void OnSaveClick(object sender, RoutedEventArgs e)
        {
            var handler = SaveRequested;
            if (handler != null)
                handler(this, EventArgs.Empty);
        }

        private void OnResetClick(object sender, RoutedEventArgs e)
        {
            var handler = ResetRequested;
            if (handler != null)
                handler(this, EventArgs.Empty);
        }

        private void OnPickExtension(object sender, RoutedEventArgs e)
        {
            var picker = new RegistryPickerWindow(
                @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts",
                true) { Owner = Window.GetWindow(this) };

            if (picker.ShowDialog() != true || string.IsNullOrEmpty(picker.SelectedKeyPath))
                return;

            var list = RuleEditorDraft.SplitList(ExtensionsBox.Text, true);
            if (!list.Any(x => string.Equals(x, picker.SelectedKeyPath, StringComparison.OrdinalIgnoreCase)))
                list.Add(picker.SelectedKeyPath);

            ExtensionsBox.Text = string.Join(", ", list);
        }

        private void OnPickProgId(object sender, RoutedEventArgs e)
        {
            var picker = new RegistryPickerWindow("HKEY_CLASSES_ROOT", true) { Owner = Window.GetWindow(this) };
            if (picker.ShowDialog() == true && !string.IsNullOrEmpty(picker.SelectedKeyPath))
                ProgIdBox.Text = picker.SelectedKeyPath;
        }

        private void OnPickNameSpaceKey(object sender, RoutedEventArgs e)
        {
            var picker = new RegistryPickerWindow(
                @"HKEY_LOCAL_MACHINE\SOFTWARE\Microsoft\Windows\CurrentVersion\Explorer",
                false) { Owner = Window.GetWindow(this) };

            if (picker.ShowDialog() != true || string.IsNullOrEmpty(picker.SelectedKeyPath))
                return;

            var list = RuleEditorDraft.SplitList(NsPathsBox.Text, false);
            if (!list.Any(x => string.Equals(x, picker.SelectedKeyPath, StringComparison.OrdinalIgnoreCase)))
                list.Add(picker.SelectedKeyPath);

            NsPathsBox.Text = string.Join(Environment.NewLine, list);
        }

        private void OnPickCustomKey(object sender, RoutedEventArgs e)
        {
            var picker = new RegistryPickerWindow(@"HKEY_CURRENT_USER\Software", false)
            {
                Owner = Window.GetWindow(this)
            };

            if (picker.ShowDialog() != true || string.IsNullOrEmpty(picker.SelectedKeyPath))
                return;

            KeyPatternsBox.Text = picker.SelectedKeyPath;

            if (picker.ValueChosen)
            {
                ValueNameBox.Text = picker.SelectedValueName ?? string.Empty;
                ExpectedKindBox.Text = picker.SelectedValueKind;
                ExpectedDataBox.Text = picker.SelectedValueData;
                MatchTypeBox.SelectedValue = ValueMatchType.Exact;
            }
        }

        private static string JoinTargets(List<string> values, string separator) =>
            values == null ? string.Empty : string.Join(separator, values);
    }
}
