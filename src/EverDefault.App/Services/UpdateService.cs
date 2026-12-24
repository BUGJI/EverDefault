using System;
using System.Diagnostics;
using System.Windows;
using EverDefault.Core.Model;

namespace EverDefault.App.Services
{
    /// <summary>Checks for a newer release at most once per configured interval.</summary>
    public sealed class UpdateService
    {
        private readonly Window _owner;
        private readonly Func<bool> _isVisible;
        private readonly IDialogService _dialogs;
        private bool _busy;

        public UpdateService(Window owner, Func<bool> isVisible, IDialogService dialogs)
        {
            _owner = owner;
            _isVisible = isVisible;
            _dialogs = dialogs;
        }

        public async void CheckIfDue(UpdateInterval interval)
        {
            if (_busy || !UpdateChecker.IsDue(interval))
                return;

            _busy = true;
            try
            {
                var info = await UpdateChecker.CheckAsync();
                if (info != null && info.Available && _isVisible() && _dialogs != null)
                {
                    var open = _dialogs.Confirm(
                        "发现新版本 " + info.LatestTag + "（当前 " + UpdateChecker.CurrentVersion() + "）。\n\n是否打开发布页面？",
                        "打开发布页", false);
                    if (open && !string.IsNullOrEmpty(info.ReleaseUrl))
                        Process.Start(info.ReleaseUrl);
                }
            }
            catch (Exception)
            {
                // Network failures are non-fatal.
            }
            finally
            {
                _busy = false;
            }
        }
    }
}
