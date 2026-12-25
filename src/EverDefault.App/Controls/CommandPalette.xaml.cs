using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Threading;

namespace EverDefault.App
{
    /// <summary>One row shown in the command palette.</summary>
    public sealed class PaletteCommand
    {
        public string Glyph { get; set; }

        public string Title { get; set; }

        public string Subtitle { get; set; }

        public Action Invoke { get; set; }
    }

    /// <summary>
    /// Window-level Ctrl+K overlay: fuzzy-free substring search over pages, actions and
    /// protection rules, driven entirely from the keyboard.
    /// </summary>
    public partial class CommandPalette : UserControl
    {
        private const int MaxVisible = 60;

        private List<PaletteCommand> _all = new List<PaletteCommand>();
        private List<PaletteCommand> _matches = new List<PaletteCommand>();

        public CommandPalette()
        {
            InitializeComponent();
        }

        public bool IsOpen
        {
            get { return Visibility == Visibility.Visible; }
        }

        public void Open(IEnumerable<PaletteCommand> commands)
        {
            _all = (commands ?? Enumerable.Empty<PaletteCommand>())
                .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Title))
                .ToList();

            Visibility = Visibility.Visible;
            QueryBox.Text = string.Empty;
            ApplyFilter();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                QueryBox.Focus();
                Keyboard.Focus(QueryBox);
                SelectFirst();
            }), DispatcherPriority.Input);
        }

        public void Close()
        {
            if (!IsOpen)
                return;

            Visibility = Visibility.Collapsed;
            ResultList.ItemsSource = null;
        }

        private void ApplyFilter()
        {
            var query = (QueryBox.Text ?? string.Empty).Trim();
            _matches = query.Length == 0
                ? _all.Take(MaxVisible).ToList()
                : _all.Where(c => SearchText.Matches(c.Title, query) || SearchText.Matches(c.Subtitle, query))
                    .Take(MaxVisible)
                    .ToList();

            ResultList.ItemsSource = _matches;
            EmptyHint.Visibility = _matches.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            QueryPlaceholder.Visibility = query.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
            SelectFirst();
        }

        private void SelectFirst()
        {
            if (_matches.Count == 0)
            {
                ResultList.SelectedIndex = -1;
                return;
            }

            ResultList.SelectedIndex = 0;
            ResultList.ScrollIntoView(_matches[0]);
        }

        private void MoveSelection(int delta)
        {
            if (_matches.Count == 0)
                return;

            var index = ResultList.SelectedIndex;
            var next = index < 0 ? 0 : (index + delta + _matches.Count) % _matches.Count;
            ResultList.SelectedIndex = next;
            ResultList.ScrollIntoView(_matches[next]);
        }

        private void ExecuteSelected()
        {
            var command = ResultList.SelectedItem as PaletteCommand;
            if (command != null)
                Execute(command);
        }

        private void Execute(PaletteCommand command)
        {
            Close();
            var action = command.Invoke;
            if (action != null)
                action();
        }

        private void OnQueryChanged(object sender, TextChangedEventArgs e)
        {
            if (IsOpen)
                ApplyFilter();
        }

        private void OnQueryKeyDown(object sender, KeyEventArgs e)
        {
            if (e.Key == Key.Down)
            {
                MoveSelection(1);
                e.Handled = true;
            }
            else if (e.Key == Key.Up)
            {
                MoveSelection(-1);
                e.Handled = true;
            }
            else if (e.Key == Key.Enter)
            {
                ExecuteSelected();
                e.Handled = true;
            }
        }

        private void OnItemClick(object sender, MouseButtonEventArgs e)
        {
            var item = sender as ListBoxItem;
            var command = item == null ? null : item.DataContext as PaletteCommand;
            if (command != null)
                Execute(command);

            e.Handled = true;
        }

        private void OnBackdropClick(object sender, MouseButtonEventArgs e)
        {
            Close();
            e.Handled = true;
        }
    }
}
