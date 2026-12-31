using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App
{
    internal sealed class SaveApplyOutcome
    {
        public bool Saved;

        public bool Declined;

        public RunNowResult Result;

        public string Error;
    }

    /// <summary>
    /// Saves rules and applies the same rules once, so an edit takes effect immediately.
    /// Destructive rules (namespace cleanup / delete) need explicit confirmation first.
    /// </summary>
    internal static class RuleApply
    {
        public static bool IsDestructive(RuleBase rule)
        {
            if (rule == null)
                return false;

            if (rule.Module == RuleModule.NameSpace)
                return true;

            var custom = rule as CustomRegistryRule;
            return custom != null && (custom.Action == RuleAction.Delete
                                      || custom.OnMismatch == RuleAction.Delete);
        }

        public static async Task<SaveApplyOutcome> SaveAndRunAsync(
            IAppHost host, IEnumerable<RuleBase> rules,
            string savedMessage = null, bool showMessages = true)
        {
            var outcome = new SaveApplyOutcome();
            var list = (rules ?? Enumerable.Empty<RuleBase>())
                .Where(r => r != null)
                .ToList();
            if (list.Count == 0)
            {
                outcome.Error = "没有可保存的规则。";
                if (showMessages) ShowOutcome(host, outcome, savedMessage);
                return outcome;
            }

            try { await SendAndReadAsync(host, list, outcome); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                outcome.Error = ex.Message;
                if (outcome.Saved)
                    outcome.Result = new RunNowResult { Message = "未能确认应用结果，请查看活动记录。\n" + ex.Message };
            }
            if (showMessages) ShowOutcome(host, outcome, savedMessage);
            return outcome;
        }

        private static async Task SendAndReadAsync(IAppHost host, List<RuleBase> list, SaveApplyOutcome outcome)
        {
            var payload = list.Count == 1
                ? new List<string> { RuleCodec.Serialize(list[0]) }
                : await Task.Run(() => list.Select(RuleCodec.Serialize).ToList());
            var destructive = list.Any(IsDestructive);
            IpcResponse response;

            if (destructive)
            {
                // Save first so the edit is kept even when the user declines the apply.
                response = list.Count == 1
                    ? await host.SendAsync(IpcProtocol.CommandSaveRule, payload[0])
                    : await host.SendAsync(IpcProtocol.CommandSaveRules, payload);

                outcome.Saved = response.Success;
                outcome.Error = response.Error;
                if (!outcome.Saved)
                    return;

                if (!host.Confirm(
                    "已保存。\n\n其中包含会删除注册表项的保护，立即应用可能会移除匹配到的项目。\n\n是否立即应用？",
                    "立即应用", true))
                {
                    outcome.Declined = true;
                    return;
                }

                var ids = list.Select(r => r.Id.ToString()).ToList();
                response = list.Count == 1
                    ? await host.SendAsync(IpcProtocol.CommandRunRule, ids[0])
                    : await host.SendAsync(IpcProtocol.CommandRunRules, ids);
            }
            else
            {
                response = list.Count == 1
                    ? await host.SendAsync(IpcProtocol.CommandSaveRuleAndRun, payload[0])
                    : await host.SendAsync(IpcProtocol.CommandSaveRulesAndRun, payload);

                outcome.Saved = response.Success;
                outcome.Error = response.Error;
            }

            if (response.Success)
            {
                outcome.Result = PipeJson.Deserialize<RunNowResult>(response.Payload);
            }
            else
            {
                outcome.Error = response.Error;
                if (outcome.Saved)
                {
                    outcome.Result = new RunNowResult
                    {
                        Message = "已保存，但应用失败：" + response.Error
                    };
                }
            }

        }

        internal static bool FullyApplied(RunNowResult result)
        {
            return result != null && result.Started && result.Queued > 0 &&
                   result.Succeeded == result.Queued && result.Failed == 0 &&
                   result.Partial == 0 && result.Skipped == 0;
        }

        internal static string DescribeResult(RunNowResult result)
        {
            if (result == null)
                return "后台未返回应用结果，请查看活动记录。";
            if (result.Started && (result.Queued <= 0 ||
                (long)result.Succeeded + result.Partial + result.Failed != result.Queued))
                return "后台返回的执行数量不完整，请查看活动记录核对。";
            if (!string.IsNullOrWhiteSpace(result.Message))
                return result.Message;
            if (!result.Started)
                return "本次未执行。";
            return "成功 " + result.Succeeded + " 条，部分完成 " + result.Partial +
                   " 条，跳过 " + result.Skipped + " 条，失败 " + result.Failed + " 条。";
        }

        private static void ShowOutcome(
            IAppHost host, SaveApplyOutcome outcome, string savedMessage)
        {
            if (!outcome.Saved)
            {
                host.ShowWarning("保存失败：" + (outcome.Error ?? "未知错误"));
                return;
            }

            if (outcome.Declined)
            {
                host.ShowInfo(Join(savedMessage, "已保存，未立即应用。"));
                return;
            }

            var result = outcome.Result;
            var text = Join(savedMessage ?? "已保存。", DescribeResult(result));
            if (FullyApplied(result))
                host.ShowInfo(text);
            else
                host.ShowWarning(text);
        }

        private static string Join(string first, string second)
        {
            if (string.IsNullOrEmpty(first))
                return second ?? string.Empty;

            if (string.IsNullOrEmpty(second))
                return first;

            return first + "\n" + second;
        }
    }
}
