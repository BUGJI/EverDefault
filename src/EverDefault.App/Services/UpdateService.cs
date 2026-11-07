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
        private bool _busy;

        public UpdateService(Window owner, Func<bool> isVisible)
        {
            _owner = owner;
            _isVisible = isVisible;
        }

        public async void CheckIfDue(UpdateInterval interval)
        {
            if (_busy || !UpdateChecker.IsDue(interval))
                return;

            _busy = true;
            try
            {
                var info = await UpdateChecker.CheckAsync();
                if (info != null && info.Available && _isVisible())
                {
                    var result = MessageBox.Show(_owner,
                        "发现新版本 " + info.LatestTag + "（当前 " + UpdateChecker.CurrentVersion() + "）。\n\n是否打开发布页面？",
                        "检查更新", MessageBoxButton.YesNo, MessageBoxImage.Information);
                    if (result == MessageBoxResult.Yes && !string.IsNullOrEmpty(info.ReleaseUrl))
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
