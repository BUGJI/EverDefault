using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using Newtonsoft.Json.Linq;

namespace EverDefault.App
{
    // A timeout can leave the save committed. Reuse the same identity for the
    // lifetime of the draft and check for that exact rule before a retry.
    internal sealed class NewRuleDraft
    {
        private readonly Guid _id = Guid.NewGuid();
        private bool _submitted;

        internal async Task<RuleBase> PrepareSaveAsync(RuleBase candidate, Func<Task<IpcResponse>> readRules)
        {
            candidate.Id = _id;
            if (!_submitted)
            {
                _submitted = true;
                return null;
            }

            var response = await readRules();
            if (response?.Success != true || string.IsNullOrWhiteSpace(response.Payload))
                throw new InvalidDataException("无法核对上一次保存结果，草稿已保留。" + response?.Error);
            var snapshot = RuleCodec.DeserializeObject<RuleListResult>(response.Payload);
            // RuleListResult initializes Rules to an empty list, even when the
            // reply omitted the property. Only an explicit array proves absence.
            if (snapshot?.Rules == null || snapshot.Rules.Any(rule => rule == null) ||
                (snapshot.Rules.Count == 0 &&
                 !(JObject.Parse(response.Payload).GetValue("Rules", StringComparison.OrdinalIgnoreCase) is JArray)))
                throw new InvalidDataException("后台规则列表不完整，草稿已保留。");
            return snapshot.Rules.SingleOrDefault(rule => rule.Id == _id);
        }
    }

    internal static class RuleDraft
    {
        // Explicitly re-creating a deleted rule keeps its ID but must invalidate
        // pre-deletion fingerprints even when the user kept all editable fields.
        internal static void SetCreationTime(RuleBase draft, RuleBase original, RuleBase expected, DateTime now)
        {
            if (expected != null)
                draft.CreatedUtc = expected.CreatedUtc; // edit or confirmed retry
            else if (original != null)
                draft.CreatedUtc = now == original.CreatedUtc ? now.AddTicks(1) : now;
        }

        // A confirmation dialog pumps dispatcher events. The original row can
        // have been replaced, filtered out or removed by the time it closes.
        internal static RuleRow FindRow(IEnumerable<RuleRow> rows, Guid? id)
        {
            return id.HasValue ? rows?.FirstOrDefault(row => row.Rule.Id == id.Value) : null;
        }

        internal static bool StillCurrent(RuleBase expected, RuleBase latest, bool connected)
        {
            return connected && (expected == null ? latest == null :
                latest != null && expected.CreatedUtc == latest.CreatedUtc && SameContent(expected, latest));
        }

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
