using System;
using System.Diagnostics;
using System.Threading.Tasks;
using System.Windows;
using EverDefault.Core.Model;

namespace EverDefault.App.Services
{
    /// <summary>Runs on the UI dispatcher. Tick is shared with the existing window timer.</summary>
    public sealed class UpdateService
    {
        private readonly Func<bool> _isVisible;
        private readonly IDialogService _dialogs;
        private readonly UpdateChecker _checker;
        private readonly Func<DateTime> _clock;
        private bool _enabled;
        private UpdateInterval _interval;
        private DateTime? _lastProbe;
        private bool _busy;
        private int _generation;
        private UpdateInfo _pending;

        public UpdateService(Window owner, Func<bool> isVisible, IDialogService dialogs)
            : this(isVisible, dialogs, UpdateChecker.Shared, () => DateTime.UtcNow)
        {
            if (owner != null) owner.Closed += (sender, args) => Configure(false, _interval);
        }

        internal UpdateService(Func<bool> isVisible, IDialogService dialogs, UpdateChecker checker,
            Func<DateTime> clock)
        {
            _isVisible = isVisible;
            _dialogs = dialogs;
            _checker = checker;
            _clock = clock;
        }

        public void Configure(bool enabled, UpdateInterval interval)
        {
            if (_enabled == enabled && _interval == interval) return;
            if (_interval != interval) _lastProbe = null;
            _interval = interval;
            _enabled = enabled;
            if (!_enabled)
            {
                _generation++;
                _pending = null;
                return;
            }
            Tick();
        }

        public void Tick() => _ = TickAsync();

        internal async Task TickAsync()
        {
            if (!_enabled || _busy) return;
            _busy = true;
            try
            {
                // A tray notification must not be lost just because the hourly probe isn't due.
                ShowPending();
                var now = _clock();
                if (_lastProbe.HasValue && now >= _lastProbe.Value
                    && now - _lastProbe.Value < TimeSpan.FromHours(1)) return;

                // Also cool down failures. Re-applying unchanged settings must not restart a probe.
                _lastProbe = now;
                if (!_checker.IsDue(_interval)) return;
                var generation = _generation;
                var info = await _checker.Request(false);
                if (!_enabled || generation != _generation) return;
                _pending = info.Available ? info : null;
                ShowPending();
            }
            catch (Exception ex)
            {
                // Network and launch errors must not escape the dispatcher timer.
                Trace.TraceWarning("Automatic update check failed: {0}", ex.Message);
            }
            finally
            {
                _busy = false;
            }
        }

        private void ShowPending()
        {
            if (_pending == null) return;
            if (_checker.ManualRequested)
            {
                _pending = null;
                return;
            }
            if (!_isVisible() || _dialogs == null) return;

            var info = _pending;
            _pending = null;
            if (_dialogs.Confirm(
                "发现新版本 " + info.LatestTag + "（当前 " + UpdateChecker.CurrentVersion() + "）。\n\n是否打开发布页面？",
                "打开发布页", false))
                Process.Start(info.ReleaseUrl);
        }
    }
}
