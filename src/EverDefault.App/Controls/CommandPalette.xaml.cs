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

        private IInputElement _returnFocus;
        private int _session;
        private PaletteSearch _search;
        private string _appliedQuery;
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
            if (!IsOpen) _returnFocus = Keyboard.FocusedElement;
            var session = ++_session;
            _appliedQuery = null;
            _search = new PaletteSearch((commands ?? Enumerable.Empty<PaletteCommand>())
                .Where(c => c != null && !string.IsNullOrWhiteSpace(c.Title))
                .ToList());

            if (QueryBox.Text.Length == 0 || !IsOpen)
            {
                QueryBox.Clear();
                Visibility = Visibility.Visible;
                ApplyFilter();
            }
            else QueryBox.Clear();
            Dispatcher.BeginInvoke(new Action(() =>
            {
                if (session != _session || !IsOpen) return;
                Keyboard.Focus(QueryBox);
            }), DispatcherPriority.Input);
        }

        public void Close()
        {
            if (!IsOpen)
                return;

            Visibility = Visibility.Collapsed;
            _session++;
            ResultList.ItemsSource = null;
            _search = null;
            _appliedQuery = null;
            _matches.Clear();
            var previous = _returnFocus as UIElement;
            _returnFocus = null;
            if (previous != null && previous.IsVisible && previous.IsEnabled)
                previous.Focus();
        }

        private void ApplyFilter()
        {
            var query = (QueryBox.Text ?? string.Empty).Trim();
            if (_search == null || query == _appliedQuery) return;
            int total;
            _matches = _search.Find(query, MaxVisible, out total);
            _appliedQuery = query;
            ResultCount.Text = total > MaxVisible ? "已显示前 " + MaxVisible + " 项，共 " + total + " 项" : "共 " + total + " 项";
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
            if (e.Key == Key.PageUp || e.Key == Key.PageDown)
            {
                if (_matches.Count != 0)
                {
                    var next = ResultList.SelectedIndex + (e.Key == Key.PageUp ? -8 : 8);
                    ResultList.SelectedIndex = Math.Min(_matches.Count - 1, Math.Max(0, next));
                    ResultList.ScrollIntoView(ResultList.SelectedItem);
                }
                e.Handled = true;
            }
            else if (e.Key == Key.Down)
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
