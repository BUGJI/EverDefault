using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using EverDefault.Core.Engine;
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

        public void Export()
        {
            _ = ExportAsync();
        }

        public void Import()
        {
            _ = ImportAsync();
        }

        private async Task ExportAsync()
        {
            var response = await _host.SendAsync(IpcProtocol.CommandGetRules);
            if (!response.Success)
            {
                _host.ShowInfo("后台保护未运行，无法导出：" + response.Error);
                return;
            }

            var result = RuleCodec.DeserializeObject<RuleListResult>(response.Payload);
            if (result == null || result.Rules.Count == 0)
            {
                _host.ShowInfo("当前没有保护项可导出。");
                return;
            }

            var dialog = new Microsoft.Win32.SaveFileDialog
            {
                Filter = "JSON 文件 (*.json)|*.json|所有文件 (*.*)|*.*",
                FileName = "everdefault-protections.json",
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

            try
            {
                var document = RuleDocumentMapper.ToDocument(result.Rules);
                File.WriteAllText(dialog.FileName, PipeJson.Serialize(document));
                _host.ShowInfo("已导出 " + result.Rules.Count + " 条保护：\n" + dialog.FileName);
            }
            catch (Exception ex)
            {
                _host.ShowWarning("导出失败：" + ex.Message);
            }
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

            RuleDocument document;
            try
            {
                document = PipeJson.Deserialize<RuleDocument>(File.ReadAllText(dialog.FileName));
            }
            catch (Exception ex)
            {
                _host.ShowWarning("文件解析失败：" + ex.Message);
                return;
            }

            if (document == null || document.Rules == null || document.Rules.Count == 0)
            {
                _host.ShowInfo("文件中没有可导入的保护。");
                return;
            }

            var succeeded = 0;
            var errors = new List<string>();
            var rules = new List<RuleBase>();

            foreach (var dto in document.Rules)
            {
                string error;
                var rule = RuleDocumentMapper.ToRule(dto, out error);
                if (rule == null)
                {
                    errors.Add(error);
                    continue;
                }

                rules.Add(rule);
            }

            SaveApplyOutcome outcome = null;
            if (rules.Count > 0)
            {
                outcome = await RuleApply.SaveAndRunAsync(
                    _host, rules, showMessages: false);
                if (outcome.Saved)
                    succeeded = rules.Count;
                else
                    errors.Add("批量导入失败: " + outcome.Error);
            }

            _host.Refresh();

            var message = "导入完成：成功 " + succeeded + " 条";
            if (outcome != null && outcome.Saved)
            {
                if (outcome.Declined)
                    message += "\n删除类保护已导入，但未立即应用。";
                else if (outcome.Result != null)
                    message += "\n" + outcome.Result.Message;
            }

            if (errors.Count > 0)
                message += "，失败 " + errors.Count + " 条：\n" + string.Join("\n", errors.Take(8));

            if (errors.Count > 0)
                _host.ShowWarning(message);
            else
                _host.ShowInfo(message);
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
