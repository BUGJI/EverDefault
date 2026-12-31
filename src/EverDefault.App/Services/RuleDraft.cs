using System;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App
{
    internal static class RuleDraft
    {
        // Basic mode may split one selection into several rules with fresh defaults.
        // Never let that turn a disabled or log-only draft into enabled rules.
        internal static string BasicSaveError(bool editingExisting, bool hasAdvancedEdits, int count)
        {
            if (count <= 1) return null;
            if (editingExisting)
                return "编辑现有保护时只能保存一条规则。要分别创建多个目标，请使用“添加保护”。";
            if (hasAdvancedEdits)
                return "当前选择会生成多条规则，可能丢失高级配置并默认启用。请减少目标并先保存一条，再分别添加其他保护。";
            return null;
        }

        // A save can update timestamps. Only editable settings and pause state affect the draft.
        internal static bool SameContent(RuleBase previous, RuleBase current)
        {
            if (previous == null || current == null) return false;
            if (ReferenceEquals(previous, current)) return true;
            return previous.Id == current.Id && previous.PausedUntilUtc == current.PausedUntilUtc &&
                string.Equals(PipeJson.Serialize(RuleDocumentMapper.ToDto(previous)),
                    PipeJson.Serialize(RuleDocumentMapper.ToDto(current)), StringComparison.Ordinal);
        }

        // Basic configuration only rebuilds the target. Its defaults must not reset a
        // disabled rule, change a schedule, or discard a custom label on a tab switch.
        internal static void KeepAdvancedOptions(RuleBase previous, RuleBase target)
        {
            if (previous == null || target == null || previous.Module != target.Module)
                return;
            if (!string.IsNullOrWhiteSpace(previous.Name))
                target.Name = previous.Name;
            target.Mode = previous.Mode;
            target.Action = previous.Action;
            target.Enabled = previous.Enabled;
            target.IntervalSeconds = previous.IntervalSeconds;
            target.PausedUntilUtc = previous.PausedUntilUtc;
            target.MinOs = previous.MinOs;
            target.MaxOs = previous.MaxOs;
            target.Priority = previous.Priority;

            var app = previous as DefaultAppRule;
            var edited = target as DefaultAppRule;
            if (app != null && edited != null)
            {
                edited.ManageFileAssociation = app.ManageFileAssociation;
                edited.ManageOpenWith = app.ManageOpenWith;
            }
        }
    }
}
