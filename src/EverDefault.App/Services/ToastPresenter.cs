using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Threading;

namespace EverDefault.App.Services
{
    /// <summary>Queues and renders the in-window toast banner.</summary>
    public sealed class ToastPresenter
    {
        private readonly Border _banner;
        private readonly TextBlock _text;
        private readonly TextBlock _icon;
        private readonly Func<string, Brush> _resource;
        private readonly Queue<ToastMessage> _queue = new Queue<ToastMessage>();
        private readonly DispatcherTimer _timer = new DispatcherTimer();
        private ToastMessage _current;

        public ToastPresenter(Border banner, TextBlock text, Func<string, Brush> resource, TextBlock icon = null)
        {
            _banner = banner;
            _text = text;
            _icon = icon;
            _resource = resource;

            _timer.Tick += (sender, args) => Hide();
            _timer.Stop();
        }

        public string CurrentText
        {
            get { return _text.Text; }
        }

        public void Show(string message, bool warning)
        {
            if (string.IsNullOrWhiteSpace(message))
                return;

            _queue.Enqueue(new ToastMessage { Text = message, Warning = warning });
            if (_banner.Visibility != Visibility.Visible)
                ShowNext();
        }

        public void Pause()
        {
            _timer.Stop();
        }

        public void Resume()
        {
            if (_banner.Visibility == Visibility.Visible)
                RestartTimer();
        }

        public void Hide()
        {
            _timer.Stop();
            _current = null;
            _banner.Visibility = Visibility.Collapsed;

            if (_queue.Count > 0)
                ShowNext();
        }

        private void ShowNext()
        {
            if (_queue.Count == 0)
            {
                _banner.Visibility = Visibility.Collapsed;
                _timer.Stop();
                return;
            }

            var message = _queue.Dequeue();
            _current = message;
            _text.Text = message.Text;
            _banner.Background = Resource(
                message.Warning ? "WarningSubtleBrush" : "SurfaceAltBrush", Brushes.Transparent);
            _banner.BorderBrush = Resource(
                message.Warning ? "WarningBrush" : "AccentBrush", Brushes.Gray);
            if (_icon != null)
            {
                _icon.Text = message.Warning ? "\uE7BA" : "\uE73E";
                _icon.Foreground = Resource(
                    message.Warning ? "WarningBrush" : "SuccessBrush", Brushes.Gray);
            }
            _banner.Visibility = Visibility.Visible;

            RestartTimer();
        }

        private void RestartTimer()
        {
            _timer.Stop();
            if (_current == null)
                return;

            _timer.Interval = TimeSpan.FromSeconds(_current.Warning ? 12 : 5);
            _timer.Start();
        }

        private Brush Resource(string key, Brush fallback)
        {
            var brush = _resource != null ? _resource(key) : null;
            return brush ?? fallback;
        }

        private sealed class ToastMessage
        {
            public string Text { get; set; }

            public bool Warning { get; set; }
        }
    }
}
