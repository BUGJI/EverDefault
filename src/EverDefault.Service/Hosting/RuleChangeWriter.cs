using System;
using System.Collections.Generic;
using System.Linq;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.Service.Hosting
{
    /// <summary>Serializes rule preconditions, durable edits and publication with host reloads.</summary>
    internal sealed class RuleChangeWriter
    {
        private readonly object _gate;
        private readonly RuleCatalog _catalog;
        private readonly Action _reload;
        private readonly Func<bool> _disposed;
        private RuleCatalogSnapshot _failedRefresh;
        private DateTime _lastDeletionUtc;

        internal RuleChangeWriter(object gate, RuleCatalog catalog, Action reload, Func<bool> disposed)
        {
            _gate = gate;
            _catalog = catalog;
            _reload = reload;
            _disposed = disposed;
        }

        // The conditional path already holds the (reentrant) reload lock.
        internal void Commit(Action write, bool removesRules = false)
        {
            lock (_gate)
            {
                if (_disposed()) throw new ObjectDisposedException(nameof(EngineHost));
                write();
                if (removesRules)
                {
                    // A draft saved after its rule was deleted must not become a new
                    // insertion. Keep the cutoff even if publishing the catalog fails.
                    var now = DateTime.UtcNow;
                    if (now > _lastDeletionUtc) _lastDeletionUtc = now;
                }
                _failedRefresh = _catalog.Current;
                try
                {
                    _reload();
                    if (ReferenceEquals(_catalog.Current, _failedRefresh))
                        throw new InvalidOperationException("后台未发布新的规则列表。");
                    _failedRefresh = null;
                }
                catch (Exception ex) when (!(ex is OutOfMemoryException))
                {
                    // A second edit must not compare against the pre-commit catalog.
                    // Even an explicit reload can recover by publishing a fresh snapshot.
                    _failedRefresh = _catalog.Current;
                    throw new InvalidOperationException(
                        "规则已写入，但后台重新加载失败。请重新加载规则后核对结果。" + ex.Message, ex);
                }
            }
        }

        internal IpcResponse Apply(RuleChange change, DateTime startedUtc,
            Action<IEnumerable<RuleBase>> save, Action<IEnumerable<Guid>> delete,
            Func<IEnumerable<Guid>, RuleCatalogSnapshot, RunNowResult> run,
            Func<RuleCatalogSnapshot, RunNowResult> runAll)
        {
            var saving = change.Kind == RuleChangeKind.Save || change.Kind == RuleChangeKind.SaveAndRun;
            if (!saving && change.Kind != RuleChangeKind.Delete && change.Kind != RuleChangeKind.RunAll &&
                change.Kind != RuleChangeKind.RunSaved && change.Kind != RuleChangeKind.RunSelected)
                return IpcResponse.Fail("invalid rule change");
            if (saving)
            {
                foreach (var item in change.Items)
                {
                    var error = RuleTargetValidator.Validate(item.Value);
                    if (error != null) return IpcResponse.Fail(error);
                }
            }

            var ids = change.Items.Select(item => item.Id).ToList();
            RuleCatalogSnapshot snapshot;
            lock (_gate)
            {
                if (_disposed()) throw new ObjectDisposedException(nameof(EngineHost));
                snapshot = _catalog.Read(out var revision);
                if (change.LegacyCreateOnly && !FreshLegacyBatch(change, startedUtc))
                    return IpcResponse.Fail(RuleChange.UpgradeMessage);
                if (ReferenceEquals(_failedRefresh, snapshot) ||
                    !Matches(change, snapshot, startedUtc, revision))
                    return IpcResponse.Fail(change.LegacyCreateOnly ? RuleChange.UpgradeMessage : RuleChange.ConflictMessage);

                if (change.Kind == RuleChangeKind.Delete)
                {
                    delete(ids);
                    return IpcResponse.Ok();
                }

                if (saving)
                {
                    save(change.Items.Select(item => item.Value));
                    snapshot = _catalog.Read(out revision);
                    if (change.Kind == RuleChangeKind.Save && change.LegacyCreateOnly)
                        return IpcResponse.Ok();
                    if (change.Kind == RuleChangeKind.Save)
                        return IpcResponse.Ok(PipeJson.Serialize(new RuleChangeReceipt
                        {
                            StartedUtc = startedUtc, RulesRevision = revision
                        }));
                }
            }

            // RunChecked tests the exact source snapshot again after waiting for
            // any previous execution. Slow handlers must not hold the reload lock.
            var result = change.Kind == RuleChangeKind.RunAll ? runAll(snapshot) : run(ids, snapshot);
            if (saving) result.Message = "已保存。" + result.Message;
            return IpcResponse.Ok(PipeJson.Serialize(result));
        }

        private bool FreshLegacyBatch(RuleChange change, DateTime startedUtc)
        {
            // 2.x preserves CreatedUtc on edits, but can regenerate UpdatedUtc.
            // Only allow missing IDs created strictly after startup and the last
            // deletion. A clock tie or a delayed batch is deliberately rejected.
            if (startedUtc == default(DateTime) || startedUtc.Kind != DateTimeKind.Utc) return false;
            var floor = startedUtc > _lastDeletionUtc ? startedUtc : _lastDeletionUtc;
            var now = DateTime.UtcNow;
            return change.Items.All(item => item.ExpectMissing && item.Value.CreatedUtc > floor &&
                item.Value.CreatedUtc <= now);
        }

        private static bool Matches(RuleChange change, RuleCatalogSnapshot snapshot,
            DateTime startedUtc, int revision)
        {
            var runSaved = change.Kind == RuleChangeKind.RunSaved;
            if (runSaved || change.Kind == RuleChangeKind.RunAll)
            {
                if (change.Receipt?.IsValid != true || change.Receipt.StartedUtc != startedUtc ||
                    change.Receipt.RulesRevision != revision) return false;
                if (!runSaved) return change.Items.Count == 0;
            }

            foreach (var item in change.Items)
            {
                if (snapshot.IsAmbiguous(item.Id) ||
                    (change.RequireConflict && !snapshot.IsConflicting(item.Id))) return false;
                var current = snapshot.CopyRule(item.Id);
                if (runSaved)
                {
                    if (current == null) return false;
                }
                else if (item.ExpectMissing)
                {
                    if (current != null) return false;
                }
                else if (current == null ||
                    !string.Equals(RuleChange.Fingerprint(current), item.Expected, StringComparison.Ordinal))
                    return false;
            }
            return true;
        }
    }
}
