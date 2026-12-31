using System;
using EverDefault.Core.Model;
using EverDefault.Core.Storage;
using EverDefault.Ipc;

namespace EverDefault.Service.Hosting
{
    /// <summary>
    /// Serialize the complete read / compare / write operation, including changes
    /// made by toolbar commands. The engine runs reload and maintenance outside this lock.
    /// </summary>
    internal sealed class SettingsWriter
    {
        private readonly ISettingsStore _store;
        private readonly object _gate = new object();

        internal SettingsWriter(ISettingsStore store)
        {
            _store = store;
        }

        internal void Save(AppSettings next, AppSettings expected)
        {
            if (next == null) throw new ArgumentNullException(nameof(next));
            lock (_gate)
            {
                var current = _store.Load();
                if (expected != null)
                {
                    if (!SettingsWrite.Matches(expected, current))
                        throw new InvalidOperationException(SettingsWrite.ConflictMessage);

                    // The desktop form never owns the service access list.
                    next.ServiceAuthorizedSids = current.ServiceAuthorizedSids;
                }

                // Only the pause and resume commands own this deadline.
                next.PauseUntilUtc = current.PauseUntilUtc;
                _store.Save(next);
            }
        }

        internal void SetMonitoring(bool enabled)
        {
            Update(settings => settings.MonitoringEnabled = enabled);
        }

        internal void SetPause(DateTime? until)
        {
            Update(settings => settings.PauseUntilUtc = until);
        }

        private void Update(Action<AppSettings> edit)
        {
            lock (_gate)
            {
                var current = _store.Load();
                edit(current);
                _store.Save(current);
            }
        }
    }
}
