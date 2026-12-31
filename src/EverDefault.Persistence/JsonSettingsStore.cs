using System.Collections.Generic;
using EverDefault.Core.Model;
using EverDefault.Core.Storage;
using EverDefault.Persistence.Json;

namespace EverDefault.Persistence
{
    public sealed class JsonSettingsStore : ISettingsStore
    {
        private readonly object _sync = new object();
        private readonly string _path;
        private AppSettings _cache;

        public JsonSettingsStore(string path)
        {
            _path = path;
        }

        public JsonSettingsStore()
            : this(DataPaths.SettingsFile)
        {
        }

        public AppSettings Load()
        {
            lock (_sync)
            {
                if (_cache == null)
                    _cache = JsonFile.Read<AppSettings>(_path) ?? new AppSettings();
                return Copy(_cache);
            }
        }

        public void Save(AppSettings settings)
        {
            lock (_sync)
            {
                var next = settings == null ? new AppSettings() : Copy(settings);
                JsonFile.Write(_path, next);
                _cache = next;
            }
        }

        // Load callers edit settings before calling Save. Keep both sides of that
        // boundary detached, including the one mutable list in the settings graph.
        private static AppSettings Copy(AppSettings source)
        {
            return new AppSettings
            {
                MonitoringEnabled = source.MonitoringEnabled,
                OnboardingCompleted = source.OnboardingCompleted,
                ShowNotifications = source.ShowNotifications,
                NotifyOnFailure = source.NotifyOnFailure,
                AdvancedMode = source.AdvancedMode,
                PauseUntilUtc = source.PauseUntilUtc,
                RunAtStartup = source.RunAtStartup,
                HideToTrayOnStartup = source.HideToTrayOnStartup,
                CheckForUpdates = source.CheckForUpdates,
                UpdateCheckInterval = source.UpdateCheckInterval,
                Theme = source.Theme,
                OsOverride = source.OsOverride,
                LogRetentionDays = source.LogRetentionDays,
                TargetUserScope = source.TargetUserScope,
                ServiceAuthorizedSids = source.ServiceAuthorizedSids == null
                    ? null
                    : new List<string>(source.ServiceAuthorizedSids)
            };
        }
    }
}
