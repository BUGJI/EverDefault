using System.Windows;

namespace EverDefault.App
{
    public partial class ConfirmDialog : DialogWindow
    {
        public ConfirmDialog()
        {
            InitializeComponent();
            WindowSizing.Clamp(this);
            Loaded += (sender, args) => CancelButton.Focus();
        }

        public ConfirmDialog(string message) : this()
        {
            MessageText.Text = message ?? string.Empty;
        }

        public ConfirmDialog(string message, string confirmText, bool destructive) : this()
        {
            Configure("确认", message, confirmText, destructive);
        }

        public void Configure(string title, string message, string confirmText, bool destructive)
        {
            if (!string.IsNullOrWhiteSpace(title))
                Title = title;

            MessageText.Text = message ?? string.Empty;
            SetConfirmText(string.IsNullOrWhiteSpace(confirmText) ? "确定" : confirmText, destructive);
        }

        public void SetConfirmText(string text)
        {
            SetConfirmText(text, false);
        }

        public void SetConfirmText(string text, bool destructive)
        {
            ConfirmButton.Content = string.IsNullOrWhiteSpace(text) ? "确定" : text;

            var styleKey = destructive ? "DangerButton" : "PrimaryButton";
            var style = TryFindResource(styleKey) as Style
                        ?? Application.Current.TryFindResource(styleKey) as Style;
            if (style != null)
                ConfirmButton.Style = style;

            ConfirmButton.IsDefault = !destructive;
        }

        private void OnConfirm(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }

        private void OnCancel(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }
    }
}
