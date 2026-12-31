using System;
using EverDefault.Core.Storage;
using EverDefault.Persistence;

namespace EverDefault.Service.Hosting
{
    /// <summary>
    /// The production stores stage a recoverable pair. Other implementations retain
    /// the compensating write on failure. The caller serializes edits with reloads.
    /// </summary>
    internal static class RuleStoreBatch
    {
        internal static void Commit(IRuleStore rules, IBaselineStore baselines,
            Action editRules, Action editBaselines)
        {
            if (rules is JsonRuleStore jsonRules && baselines is JsonBaselineStore jsonBaselines)
            {
                jsonRules.CommitWith(jsonBaselines, editRules, editBaselines);
                return;
            }

            var original = rules.GetAll();
            baselines.BeginBatch();
            var rulesWritten = false;
            var ending = false;
            try
            {
                editRules();
                rulesWritten = true;
                editBaselines();
                ending = true;
                baselines.EndBatch();
            }
            catch (Exception error)
            {
                Exception cleanupError = null;
                try
                {
                    if (baselines is ICancelableBaselineStore cancellable)
                        cancellable.CancelBatch();
                    else if (!ending)
                        baselines.EndBatch();
                }
                catch (Exception cleanup) { cleanupError = cleanup; }
                if (rulesWritten)
                {
                    try { rules.ReplaceAll(original); }
                    catch (Exception rollback)
                    {
                        throw new AggregateException("基线保存失败，规则回退也失败。请检查磁盘空间和文件权限。",
                            error, rollback);
                    }
                }
                if (cleanupError != null)
                    throw new AggregateException("基线批次无法正常关闭。", error, cleanupError);
                throw;
            }
        }
    }
}
