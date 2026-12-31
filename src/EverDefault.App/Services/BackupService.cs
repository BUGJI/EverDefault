using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.App.Services
{
    /// <summary>Exports and imports the readable JSON protection document.</summary>
    public sealed class BackupService
    {
        private readonly IAppHost _host;
        private readonly Window _owner;
        private readonly Action _pausePolling;
        private readonly Action _resumePolling;

        public BackupService(
            IAppHost host,
            Window owner,
            Action pausePolling,
            Action resumePolling)
        {
            _host = host;
            _owner = owner;
            _pausePolling = pausePolling;
            _resumePolling = resumePolling;
        }

        private bool _busy;

        public void Export()
        {
            _ = RunAsync(ExportAsync, "导出");
        }

        public void Import()
        {
            _ = RunAsync(ImportAsync, "导入");
        }

        private async Task RunAsync(Func<Task> operation, string label)
        {
            if (_busy)
            {
                _host.ShowInfo("正在处理另一份备份，请稍后再试。");
                return;
            }
            _busy = true;
            try { await operation(); }
            catch (Exception ex) when (!(ex is OutOfMemoryException))
            {
                _host.ShowWarning(label + "失败。\n" + ex.Message);
            }
            finally { _busy = false; }
        }

        // Keep the potentially large IPC string out of the closure that waits for
        // the file picker, writes the document and validates it.
        private async Task<List<RuleBase>> ReadExportRulesAsync()
        {
            var response = await _host.SendAsync(IpcProtocol.CommandGetRules, RuleListQuery.Summary);
            if (response?.Success != true)
            {
                _host.ShowInfo("未能读取规则。\n" + response?.Error);
                return null;
            }

            var result = await Task.Run(() => RuleCodec.DeserializeObject<RuleListResult>(response.Payload));
            if (result == null || result.Rules == null)
                throw new InvalidDataException("后台没有返回完整的规则列表。");
            return result.Rules;
        }

        private async Task ExportAsync()
        {
            var rules = await ReadExportRulesAsync();
            if (rules == null) return;
            if (rules.Count == 0)
            {
                _host.ShowInfo("当前没有保护项可导出。");
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
                FileName = "everdefault-protections-" + DateTime.Now.ToString("yyyyMMdd-HHmmss") + ".json",
                OverwritePrompt = false,
                DefaultExt = ".json"
            };

            bool? accepted;
            PausePolling();
            try
            {
                accepted = dialog.ShowDialog(_owner);
            }
            finally
            {
                ResumePolling();
            }

            if (accepted != true)
                return;

            var path = dialog.FileName;
            var overwrite = File.Exists(path);
            if (overwrite && !_host.Confirm("文件已存在，是否用本次备份替换它？\n\n" + path, "替换文件", true))
                return;

            await Task.Run(() => RuleBackupFile.Write(path, rules, overwrite));
            _host.ShowInfo("已导出 " + rules.Count + " 条保护。\n" + path +
                "\n\n文件含明文规则，未包含系统设置、日志、暂停时间或还原基线。");
        }

        private async Task ImportAsync()
        {
            var dialog = new Microsoft.Win32.OpenFileDialog
            {
                Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
                DefaultExt = ".json"
            };

            bool? accepted;
            PausePolling();
            try
            {
                accepted = dialog.ShowDialog(_owner);
            }
            finally
            {
                ResumePolling();
            }

            if (accepted != true)
                return;

            var path = dialog.FileName;
            var preview = await Task.Run(() =>
            {
                var rows = RuleBackupFile.Read(path);
                int enabled = 0, deletes = 0;
                foreach (var rule in rows)
                {
                    if (rule.Enabled) enabled++;
                    if (RuleApply.IsDestructive(rule)) deletes++;
                }
                return new { Rules = rows, Enabled = enabled, Destructive = deletes };
            });
            var rules = preview.Rules;
            if (rules.Count == 0)
            {
                _host.ShowInfo("文件中没有可导入的保护。");
                return;
            }

            var destructive = preview.Destructive;
            var names = string.Join("\n", rules.Take(6).Select(r => "• " +
                PreviewName(string.IsNullOrWhiteSpace(r.Name) ? Display.Module(r.Module) : r.Name)));
            var prompt = "将新增 " + rules.Count + " 条规则，其中 " + preview.Enabled +
                " 条已启用。重复导入会重复创建规则。\n\n" + names +
                (rules.Count > 6 ? "\n…" : "") +
                "\n\n导入后可能立即生效，请仅导入可信来源的备份。" +
                (destructive > 0 ? "\n其中 " + destructive + " 条涉及删除。即使跳过立即应用，已启用的规则仍可由后台执行。" : "");
            if (!_host.Confirm(prompt, "确认导入", destructive > 0))
                return;

            var outcome = await RuleApply.SaveAndRunAsync(_host, rules, showMessages: false);
            _host.Refresh();
            if (!outcome.Saved)
            {
                _host.ShowWarning("未能确认这批 " + rules.Count + " 条规则已保存。请先查看规则列表再决定是否重试。\n" + outcome.Error);
                return;
            }

            var message = "已保存 " + rules.Count + " 条规则。";
            if (outcome.Declined)
                _host.ShowInfo(message + "\n已跳过本次立即应用。");
            else if (!RuleApply.FullyApplied(outcome.Result))
                _host.ShowWarning(message + "\n" + RuleApply.DescribeResult(outcome.Result));
            else
                _host.ShowInfo(message + "\n" + RuleApply.DescribeResult(outcome.Result));
        }

        internal static string PreviewName(string name)
        {
            // Limit untrusted names to one short line in the confirmation dialog.
            var label = new string(name.Take(64).Select(c => char.IsControl(c) ||
                char.GetUnicodeCategory(c) == System.Globalization.UnicodeCategory.Format ||
                c == '\u2028' || c == '\u2029' ? ' ' : c).ToArray());
            if (name.Length <= label.Length) return label;
            if (char.IsHighSurrogate(label[label.Length - 1]))
                label = label.Substring(0, label.Length - 1);
            return label + "…";
        }

        private void PausePolling()
        {
            if (_pausePolling != null)
                _pausePolling();
        }

        private void ResumePolling()
        {
            if (_resumePolling != null)
                _resumePolling();
        }
    }
}
