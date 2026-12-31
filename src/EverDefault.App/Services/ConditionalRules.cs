using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App
{
    internal static class ConditionalRules
    {
        internal static Task<IpcResponse> SaveAsync(IAppConnection host, IEnumerable<RuleBase> values,
            IEnumerable<RuleBase> expected, bool requireConflict = false, bool run = false,
            Func<bool> canSubmit = null) =>
            SubmitAsync(host, () => RuleChange.Save(values, expected, run, requireConflict), canSubmit);

        internal static Task<IpcResponse> DeleteAsync(IAppConnection host, IEnumerable<RuleBase> expected) =>
            SubmitAsync(host, () => RuleChange.Delete(expected));

        internal static Task<IpcResponse> RunSelectedAsync(IAppConnection host, IEnumerable<RuleBase> expected) =>
            SubmitAsync(host, () => RuleChange.RunSelected(expected));

        internal static Task<IpcResponse> RunSavedAsync(IAppConnection host, IEnumerable<Guid> ids,
            RuleChangeReceipt receipt) => SubmitAsync(host, () => RuleChange.RunSaved(ids, receipt));

        internal static Task<IpcResponse> RunAllAsync(IAppConnection host, RuleChangeReceipt receipt) =>
            SubmitAsync(host, () => RuleChange.RunAll(receipt));

        private static async Task<IpcResponse> SubmitAsync(IAppConnection host, Func<RuleChange> prepare,
            Func<bool> canSubmit = null)
        {
            if (!host.ServiceRunning) return IpcResponse.Fail("后台服务未连接，请连接后再试。");
            try
            {
                var change = await Task.Run(prepare);
                if (!host.ServiceRunning || canSubmit?.Invoke() == false)
                    return IpcResponse.Fail("操作已取消，请重新确认。");
                var reply = await host.SendAsync(IpcProtocol.CommandChangeRules, change);
                if (reply == null) return IpcResponse.Fail("未收到后台响应，请刷新并核对规则后再试。");
                // Never retry with a legacy unconditional write, even after a timeout.
                if (!reply.Success && (reply.Error == "access denied" ||
                    reply.Error?.StartsWith("unknown command", StringComparison.OrdinalIgnoreCase) == true))
                    return IpcResponse.Fail("后台拒绝了规则校验请求。请检查权限，并确认后台与客户端已同步升级并重启。");
                return reply;
            }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                return IpcResponse.Fail("未能确认操作结果，请刷新并核对规则后再试。" + ex.Message);
            }
        }
    }
}
