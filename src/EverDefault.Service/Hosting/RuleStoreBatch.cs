using System;
using EverDefault.Core.Storage;

namespace EverDefault.Service.Hosting
{
    /// <summary>
    /// Caller serializes edits with reloads. Each store replaces one file atomically.
    /// Compensate for a failed second write, without claiming crash atomicity across files.
    /// </summary>
    internal static class RuleStoreBatch
    {
        internal static void Commit(IRuleStore rules, IBaselineStore baselines,
            Action editRules, Action editBaselines)
        {
            var original = rules.GetAll();
            baselines.BeginBatch();
            var rulesWritten = false;
            try
            {
                editRules();
                rulesWritten = true;
                editBaselines();
                baselines.EndBatch();
            }
            catch (Exception error)
            {
                baselines.CancelBatch();
                if (rulesWritten)
                {
                    try { rules.ReplaceAll(original); }
                    catch (Exception rollback)
                    {
                        throw new AggregateException("基线保存失败，规则回退也失败。请检查磁盘空间和文件权限。",
                            error, rollback);
                    }
                }
                throw;
            }
        }
    }
}
