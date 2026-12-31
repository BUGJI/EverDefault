using System;
using System.Collections.Generic;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App
{
    // All calls are serialized by the UI thread. A poll publishes one immutable
    // rule list, while settings reads and palette choices can outlive that poll.
    internal sealed class ShellSession
    {
        private readonly DateTime _openedUtc;
        private readonly HashSet<IAppPage> _visited = new HashSet<IAppPage>();
        private readonly Action<Guid?> _openRule;
        private readonly Action _rulesChanged;
        private int? _readingSettings;
        private bool _reloadRequested;
        private List<PaletteCommand> _ruleCommands;

        internal ShellSession(DateTime openedUtc, Action<Guid?> openRule, Action rulesChanged)
        {
            _openedUtc = openedUtc;
            _openRule = openRule;
            _rulesChanged = rulesChanged;
        }

        internal RefreshSnapshot Snapshot { get; private set; }
        internal HomeFeedback Feedback { get; private set; }
        internal bool Running => Snapshot?.ServiceRunning == true;
        internal AppSettings Settings { get; private set; }
        internal int SettingsVersion { get; private set; }
        internal int GuardVersion { get; private set; }
        internal int RulesVersion { get; private set; }

        internal void Publish(RefreshSnapshot next, DateTime now)
        {
            if (next.NewSession)
            {
                _visited.Clear();
                _reloadRequested = false;
                Settings = null;
            }
            if (next.NewSession || (Running && !next.ServiceRunning))
            {
                // An old reply, including its finally block, must not complete a
                // newer request. A known setting survives a transient disconnect.
                _readingSettings = null;
                SettingsVersion++;
            }

            next.ServiceStarting = !next.ServiceRunning && !next.RulesUnavailable &&
                now >= _openedUtc && now - _openedUtc < TimeSpan.FromSeconds(10);
            var feedback = HomeFeedback.Describe(next, now, Feedback);
            // An unchanged "resume" label may now refer to a different pause.
            if (next.NewSession || Feedback?.Connected != feedback.Connected ||
                Feedback?.MonitoringEnabled != feedback.MonitoringEnabled || Feedback?.Paused != feedback.Paused ||
                Snapshot?.Status?.PauseUntilUtc != next.Status?.PauseUntilUtc)
                GuardVersion++;

            if (next.NewSession || next.RulesChanged || !ReferenceEquals(next.Rules, Snapshot?.Rules) ||
                Running != next.ServiceRunning || next.Status?.RulesRevision != Snapshot?.Status?.RulesRevision)
            {
                _ruleCommands = null;
                RulesVersion++;
            }
            Snapshot = next;
            Feedback = feedback;
        }

        internal RefreshSnapshot ForPage(IAppPage page) =>
            Snapshot.ForPage(Running && _visited.Add(page));

        internal bool RequestServiceReload()
        {
            if (_reloadRequested || !Running || Snapshot.Status?.HostMode != ServiceHostMode.Service) return false;
            _reloadRequested = true;
            return true;
        }

        internal bool BeginSettingsRead(out int version)
        {
            version = SettingsVersion;
            if (!Running || Settings != null || _readingSettings.HasValue) return false;
            _readingSettings = version;
            return true;
        }

        internal void EndSettingsRead(int version)
        {
            if (_readingSettings == version) _readingSettings = null;
        }

        internal bool CanApplySettings(int version) => Running && version == SettingsVersion;

        internal void SettingsApplied(AppSettings settings)
        {
            Settings = settings;
            _readingSettings = null;
            SettingsVersion++;
        }

        // Shell actions change independently of the rules. Build only the rule rows
        // lazily, once for each published list, and drop them on disconnect.
        internal IReadOnlyList<PaletteCommand> RuleCommands()
        {
            if (!Running || Snapshot.Rules == null) return Array.Empty<PaletteCommand>();
            if (_ruleCommands != null) return _ruleCommands;
            var commands = new List<PaletteCommand>(Snapshot.Rules.Count);
            var version = RulesVersion;
            foreach (var row in Snapshot.Rules)
            {
                var rule = row?.Rule;
                if (rule == null) continue;
                var id = rule.Id;
                commands.Add(new PaletteCommand
                {
                    Glyph = rule.Module == RuleModule.DefaultApp ? "\uE8B7"
                        : rule.Module == RuleModule.NameSpace ? "\uE8F4" : "\uE713",
                    Title = string.IsNullOrWhiteSpace(rule.Name) ? "(未命名规则)" : rule.Name,
                    Subtitle = "保护规则 · " + row.Module + (rule.Enabled ? string.Empty : " · 已停用"),
                    Invoke = () =>
                    {
                        if (RulesVersion == version) _openRule(id);
                        else _rulesChanged();
                    }
                });
            }
            return _ruleCommands = commands;
        }
    }
}
