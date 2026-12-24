using System.Windows;
using System.Windows.Input;

namespace EverDefault.App
{
    /// <summary>First/close-time prompt: hide to tray, exit, or cancel closing the window.</summary>
    public partial class CloseBehaviorDialog : DialogWindow
    {
        public CloseBehaviorDialog()
        {
            InitializeComponent();
            WindowSizing.Clamp(this);
            Loaded += (sender, args) => HideButton.Focus();
            PreviewKeyDown += (sender, args) =>
            {
                if (args.Key != Key.Escape)
                    return;

                args.Handled = true;
                Close();
            };
        }

        public bool RememberChoice
        {
            get { return RememberBox.IsChecked == true; }
        }

        private void OnHide(object sender, RoutedEventArgs e)
        {
            DialogResult = true;
        }

        private void OnExit(object sender, RoutedEventArgs e)
        {
            DialogResult = false;
        }

        private void OnCancel(object sender, RoutedEventArgs e)
        {
            Close();
        }
    }
}
