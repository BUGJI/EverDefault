using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App
{
    /// <summary>Engine status and command channel.</summary>
    public interface IAppConnection
    {
        bool ServiceRunning { get; }

        Task<IpcResponse> SendAsync(string command, object payload = null);

        void Refresh();
    }

    /// <summary>User-facing messages and confirmations.</summary>
    public interface IDialogService
    {
        void ShowInfo(string message);

        void ShowWarning(string message);

        bool Confirm(string message);

        bool Confirm(string message, string confirmText, bool destructive);
    }

    /// <summary>Page navigation.</summary>
    public interface INavigationService
    {
        /// <summary>Switches the main window to a page key (home / protection / activity / settings).</summary>
        void Navigate(string pageKey);

        /// <summary>Opens the activity page with the given filter (all / blocked / failed).</summary>
        void ShowActivity(string filter);

        /// <summary>Opens the activity page and highlights the item belonging to the rule.</summary>
        void ShowActivityForRule(Guid? ruleId);
    }

    /// <summary>
    /// Shared services the main window exposes to each page. Composed from narrower
    /// interfaces so pages can depend on only the capability they use.
    /// </summary>
    public interface IAppHost : IAppConnection, IDialogService, INavigationService
    {
        void ExportBackup();

        void ImportBackup();

        /// <summary>Applies UI-side settings (theme, startup entry, update check).</summary>
        void ApplyUserSettings(AppSettings settings);

        /// <summary>Opens the first-run wizard again, even if it was completed before.</summary>
        void ShowOnboarding();

        /// <summary>True when closing the main window hides it to the tray instead of exiting.</summary>
        bool CloseToTray { get; set; }
    }

    /// <summary>A page that reacts to the periodic status/rules/log snapshot.</summary>
    public interface IAppPage
    {
        void ApplySnapshot(RefreshSnapshot snapshot);
    }

    /// <summary>A page that can hold unsaved edits and should be asked before leaving.</summary>
    public interface INavigationGuard
    {
        bool HasUnsavedChanges { get; }

        void DiscardUnsavedChanges();
    }

    /// <summary>One poll result. Built by the polling service and read by pages.</summary>
    public sealed class RefreshSnapshot
    {
        public bool ServiceRunning { get; set; }

        /// <summary>True while the app is still waiting for a just-launched engine.</summary>
        public bool ServiceStarting { get; set; }

        public string StatusError { get; set; }

        public ServiceStatus Status { get; set; }

        public List<RuleRow> Rules { get; set; }

        public bool RulesChanged { get; set; }

        public List<string> Conflicts { get; set; }

        public List<Guid> ConflictingRuleIds { get; set; }

        public List<ActivityItem> Logs { get; set; }

        public bool LogsChanged { get; set; }

        public bool NewSession { get; set; }

        public bool RulesUnavailable { get; set; }

        internal RefreshSnapshot ForPage(bool newSession)
        {
            if (NewSession == newSession)
                return this;
            var copy = (RefreshSnapshot)MemberwiseClone();
            copy.NewSession = newSession;
            return copy;
        }

        public bool LogUnavailable { get; set; }

        public bool LogReset { get; set; }
    }
}
