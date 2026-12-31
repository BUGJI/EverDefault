using System;
using System.Collections.Generic;
using EverDefault.Core.Engine;
using EverDefault.Core.Model;
using EverDefault.Registry;
using EverDefault.Registry.Access;
using EverDefault.Registry.UserChoice;

namespace EverDefault.Service.Modules
{
    /// <summary>
    /// Enforces the configured ProgId for the selected extensions:
    ///   1. the modern UserChoice key (recomputed hash) - the effective default;
    ///   2. OpenWithProgids (the "Open with" list);
    ///   3. the legacy per-user HKCR\Software\Classes\.ext default.
    /// Works against HKEY_USERS\&lt;SID&gt; so it behaves the same under the service.
    /// </summary>
    public sealed class DefaultAppHandler : IRuleModuleHandler
    {
        private const string FileExtsRelative = RegistryPaths.FileExts + "\\";

        private const string ClassesRelative = RegistryPaths.Classes + "\\";

        private const string UrlAssocRelative = RegistryPaths.UrlAssociations + "\\";

        private const string HkcuFileExts = RegistryPaths.HkcuFileExts + "\\";

        private const string HkcuClasses = RegistryPaths.HkcuClasses + "\\";

        private const string HkcuUrlAssoc = RegistryPaths.HkcuUrlAssociations + "\\";

        private readonly ModuleContext _ctx;
        private readonly HashSet<string> _observedTargets;

        public DefaultAppHandler(ModuleContext ctx)
        {
            _ctx = ctx;
        }

        private DefaultAppHandler(ModuleContext ctx, HashSet<string> observedTargets) : this(ctx)
        {
            _observedTargets = observedTargets;
        }

        internal DefaultAppHandler ForObservation(HashSet<string> targets) =>
            new DefaultAppHandler(_ctx, targets);

        public RuleModule Module
        {
            get { return RuleModule.DefaultApp; }
        }

        public IEnumerable<WatchRegistration> GetWatchTargets(RuleBase rule)
        {
            var app = rule as DefaultAppRule;
            if (app == null || _ctx.UserScope == null)
                yield break;

            foreach (var extension in app.Extensions ?? new List<string>())
            {
                if (string.IsNullOrWhiteSpace(extension))
                    continue;

                var ext = UserChoiceManager.NormalizeExtension(extension);
                var fileExts = HkcuFileExts + ext;

                foreach (var expanded in UserPathExpander.Expand(_ctx.UserScope, fileExts))
                    yield return new WatchRegistration { KeyPath = expanded, Recursive = true };

                if (app.ManageFileAssociation)
                {
                    foreach (var expanded in UserPathExpander.Expand(_ctx.UserScope, HkcuClasses + ext))
                        yield return new WatchRegistration { KeyPath = expanded, Recursive = true };
                }
            }

            foreach (var rawProtocol in app.Protocols ?? new List<string>())
            {
                var protocol = DefaultAppRule.NormalizeProtocol(rawProtocol);
                if (protocol == null)
                    continue;

                foreach (var expanded in UserPathExpander.Expand(_ctx.UserScope, HkcuUrlAssoc + protocol))
                    yield return new WatchRegistration { KeyPath = expanded, Recursive = true };
            }
        }

        public void CaptureBaseline(RuleBase rule)
        {
            // Desired state is rule.ProgId, so no baseline is required.
        }

        public RuleRunOutcome Handle(RuleBase rule, ChangeOrigin origin)
        {
            var app = rule as DefaultAppRule;
            if (app == null || (!app.HasDesiredProgId() && !app.HasDesiredProtocolProgId()))
                return RuleRunOutcome.Ok();

            if (_ctx.Settings != null && !_ctx.Settings.MonitoringEnabled)
                return RuleRunOutcome.Ok();

            var scope = _ctx.UserScope;
            if (scope == null)
                return RuleRunOutcome.Failed("用户范围未就绪");

            // A log-only rule must never open a writable user hive or enter restore logic.
            if (app.Action == RuleAction.LogOnly)
                return DefaultAppObservation.Check(_ctx, scope, app, origin, _observedTargets);
            if (_observedTargets != null || app.Action != RuleAction.Restore)
                return RuleRunOutcome.Failed("此操作不适用于默认应用规则。");

            var coverage = new RuleRunCoverage();
            var sids = scope.Sids ?? new List<string>();
            foreach (var sid in sids)
            {
                if (!string.IsNullOrWhiteSpace(sid))
                    coverage.Targeted++;
            }

            if (coverage.Targeted == 0)
            {
                _ctx.WriteTrace("default app rule '" + (rule.Name ?? "?") + "': no targeted user hives");
                return RuleRunOutcome.Ok(coverage);
            }

            foreach (var sid in sids)
            {
                if (string.IsNullOrWhiteSpace(sid))
                    continue;

                Microsoft.Win32.RegistryKey hive = null;
                try
                {
                    hive = scope.OpenHive(sid, true);
                }
                catch (Exception ex)
                {
                    coverage.Failed++;
                    coverage.Issues.Add(new RuleRunIssue { Sid = sid, Reason = "access-failed" });
                    _ctx.WriteTrace("user hive open failed for " + sid + ": " + ex.GetType().Name);
                    _ctx.WriteLog(rule, @"HKEY_USERS\" + sid, "(user hive)",
                        null, null, "Restore", "failed", origin,
                        "user hive could not be opened: " + sid + " (" + ex.GetType().Name + ": " + ex.Message + ")");
                    continue;
                }

                if (hive == null)
                {
                    coverage.Skipped++;
                    coverage.Issues.Add(new RuleRunIssue { Sid = sid, Reason = "hive-not-loaded" });
                    _ctx.WriteTrace("user hive not loaded or inaccessible, skipping: " + sid);
                    _ctx.WriteLog(rule, @"HKEY_USERS\" + sid, "(user hive)",
                        null, null, "Restore", "skipped", origin,
                        "user hive not loaded or inaccessible: " + sid);
                    continue;
                }

                try
                {
                    using (hive)
                    {
                        coverage.Processed++;
                        var userPrefix = @"HKEY_USERS\" + sid + @"\";
                        var userFailed = false;

                        if (app.HasDesiredProgId()
                            && !EnforceExtensions(rule, app, hive, sid, userPrefix, origin))
                            userFailed = true;

                        if (app.HasDesiredProtocolProgId()
                            && !EnforceProtocols(rule, app, hive, sid, userPrefix, origin))
                            userFailed = true;

                        if (userFailed)
                        {
                            coverage.Failed++;
                            coverage.Issues.Add(new RuleRunIssue { Sid = sid, Reason = "enforcement-failed" });
                        }
                    }
                }
                catch (Exception ex)
                {
                    coverage.Failed++;
                    coverage.Issues.Add(new RuleRunIssue { Sid = sid, Reason = "processing-failed" });
                    _ctx.WriteTrace("user hive processing failed for " + sid + ": " + ex.Message);
                    _ctx.WriteLog(rule, @"HKEY_USERS\" + sid, "(user hive)",
                        null, null, "Restore", "failed", origin,
                        "user hive processing failed: " + sid + " (" + ex.Message + ")");
                }
            }

            var summary = "默认应用执行覆盖不完整：目标 " + coverage.Targeted
                          + "，已处理 " + coverage.Processed
                          + "，跳过 " + coverage.Skipped
                          + "，失败 " + coverage.Failed
                          + "（" + coverage.Describe() + "）";

            if (coverage.Failed > 0)
                return RuleRunOutcome.Failed(summary, coverage);

            if (coverage.Skipped > 0)
                return RuleRunOutcome.Partial(summary, coverage);

            return RuleRunOutcome.Ok(coverage);
        }

        private bool EnforceExtensions(
            RuleBase rule, DefaultAppRule app, Microsoft.Win32.RegistryKey hive,
            string sid, string userPrefix, ChangeOrigin origin)
        {
            var ok = true;
            var manager = new UserChoiceManager(hive, sid);
            foreach (var rawExtension in app.Extensions)
            {
                var progId = app.ResolveProgId(rawExtension);
                if (string.IsNullOrEmpty(progId))
                    continue;

                var ext = UserChoiceManager.NormalizeExtension(rawExtension);

                if (!EnforceUserChoice(rule, manager, sid, ext, progId,
                        userPrefix + FileExtsRelative + ext, origin))
                    ok = false;

                if (app.ManageOpenWith
                    && !EnsureProgIdValue(rule, progId,
                        userPrefix + FileExtsRelative + ext + @"\OpenWithProgids",
                        "打开方式", origin))
                    ok = false;

                if (app.ManageFileAssociation)
                {
                    if (!EnsureProgIdValue(rule, progId,
                            userPrefix + ClassesRelative + ext + @"\OpenWithProgids",
                            "文件关联(OpenWithProgids)", origin))
                        ok = false;

                    if (!EnsureDefaultValue(rule, progId,
                            userPrefix + ClassesRelative + ext,
                            "文件关联(默认值)", origin))
                        ok = false;
                }
            }

            return ok;
        }

        private bool EnforceProtocols(
            RuleBase rule, DefaultAppRule app, Microsoft.Win32.RegistryKey hive,
            string sid, string userPrefix, ChangeOrigin origin)
        {
            var progId = app.ResolveProtocolProgId();
            if (string.IsNullOrEmpty(progId))
                return true;

            var ok = true;
            var manager = new UserChoiceManager(hive, sid, UserChoiceKind.UrlProtocol);

            foreach (var rawProtocol in app.Protocols)
            {
                var protocol = DefaultAppRule.NormalizeProtocol(rawProtocol);
                if (protocol == null)
                    continue;

                if (!EnforceUserChoice(rule, manager, sid, protocol, progId,
                        userPrefix + UrlAssocRelative + protocol, origin))
                    ok = false;
            }

            return ok;
        }

        private bool EnforceUserChoice(
            RuleBase rule, UserChoiceManager manager,
            string sid, string extension, string progId, string logPath, ChangeOrigin origin)
        {
            UserChoiceSnapshot current;
            try
            {
                current = manager.Capture(extension);
            }
            catch (Exception ex)
            {
                _ctx.WriteLog(rule, logPath, "ProgId", null, progId, "Restore", "failed", origin,
                    "capture failed: " + ex.Message);
                return false;
            }

            if (current.Exists && string.Equals(current.ProgId, progId, StringComparison.OrdinalIgnoreCase))
                return true;

            try
            {
                var now = DateTime.UtcNow;
                var fileTime = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0,
                    DateTimeKind.Utc).ToFileTimeUtc();

                var hash = UserChoiceHashAlgorithm.Compute(extension, sid, progId, fileTime);
                var result = manager.WriteRaw(extension, progId, hash, fileTime);

                _ctx.WriteLog(rule, logPath, "ProgId", current.ProgId, progId, "Restore",
                    result.Success ? "restored" : "failed", origin,
                    result.Success ? "默认应用已还原" : result.Error);
                return result.Success;
            }
            catch (Exception ex)
            {
                _ctx.WriteLog(rule, logPath, "ProgId", current.ProgId, progId, "Restore", "failed",
                    origin, ex.Message);
                _ctx.WriteTrace("default app restore failed: " + ex.Message);
                return false;
            }
        }

        private bool EnsureProgIdValue(RuleBase rule, string progId, string keyPath, string label, ChangeOrigin origin)
        {
            try
            {
                var existing = _ctx.Registry.ReadValue(keyPath, progId);
                if (existing.Exists)
                    return true;

                _ctx.Registry.WriteValue(keyPath, progId, "String", string.Empty);
                _ctx.WriteLog(rule, keyPath, progId, null, string.Empty, "Restore", "restored", origin, label + " 已补回");
                return true;
            }
            catch (Exception ex)
            {
                _ctx.WriteLog(rule, keyPath, progId, null, string.Empty, "Restore", "failed", origin,
                    label + ": " + ex.Message);
                return false;
            }
        }

        private bool EnsureDefaultValue(RuleBase rule, string progId, string keyPath, string label, ChangeOrigin origin)
        {
            try
            {
                var existing = _ctx.Registry.ReadValue(keyPath, string.Empty);
                if (existing.Exists && string.Equals(existing.Data, progId, StringComparison.OrdinalIgnoreCase))
                    return true;

                _ctx.Registry.WriteValue(keyPath, string.Empty, "String", progId);
                _ctx.WriteLog(rule, keyPath, "(默认)", existing.Exists ? existing.Data : null, progId,
                    "Restore", "restored", origin, label + " 已写回");
                return true;
            }
            catch (Exception ex)
            {
                _ctx.WriteLog(rule, keyPath, "(默认)", null, progId, "Restore", "failed", origin,
                    label + ": " + ex.Message);
                return false;
            }
        }
    }
}
