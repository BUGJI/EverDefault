using System;
using EverDefault.Core.Model;
using EverDefault.Ipc;

namespace EverDefault.Service.Hosting
{
    /// <summary>Translates pipe requests into EngineHost operations.</summary>
    public sealed class IpcDispatcher
    {
        private readonly EngineHost _host;
        private readonly Action<string> _trace;

        public IpcDispatcher(EngineHost host, Action<string> trace = null)
        {
            _host = host;
            _trace = trace;
        }

        public IpcResponse Handle(IpcRequest request, ClientIdentity client)
        {
            if (request == null || string.IsNullOrEmpty(request.Command))
                return IpcResponse.Fail("empty request");

            var policy = _host.AuthorizationPolicy;
            var decision = policy.Authorize(request.Command, client);
            if (decision != IpcAccessDecision.Allow)
            {
                var clientSid = client != null ? client.SafeDescription : "unknown";
                if (_trace != null)
                {
                    _trace("ipc authorization denied: command=" + request.Command
                           + " client=" + clientSid
                           + " reason=" + decision);
                }

                return IpcResponse.Fail(decision == IpcAccessDecision.DenyUnauthenticated
                    ? "authentication required"
                    : "access denied");
            }

            try
            {
                switch (request.Command)
                {
                    case IpcProtocol.CommandPing:
                        return IpcResponse.Ok("\"pong\"");

                    case IpcProtocol.CommandGetStatus:
                        return IpcResponse.Ok(PipeJson.Serialize(_host.GetStatus()));

                    case IpcProtocol.CommandGetRules:
                        var list = PipeJson.Deserialize<RuleListQuery>(request.Payload);
                        return IpcResponse.Ok(RuleCodec.SerializeObject(_host.GetRules(list?.PreviewConflicts == true)));

                    case IpcProtocol.CommandChangeRules:
                        return _host.ChangeRules(RuleChange.Parse(request.Payload));

                    case IpcProtocol.CommandSaveRule:
                    case IpcProtocol.CommandSaveRules:
                    case IpcProtocol.CommandSaveRuleAndRun:
                    case IpcProtocol.CommandSaveRulesAndRun:
                        return _host.ChangeRules(RuleChange.ParseLegacySave(request.Command, request.Payload));

                    // These requests only contain IDs (or no payload at all). Neither
                    // the last poll nor the pipe user identifies the confirmed version.
                    case IpcProtocol.CommandDeleteRule:
                    case IpcProtocol.CommandDeleteRules:
                    case IpcProtocol.CommandRunRule:
                    case IpcProtocol.CommandRunRules:
                    case IpcProtocol.CommandRunAll:
                        return IpcResponse.Fail(RuleChange.UpgradeMessage);

                    case IpcProtocol.CommandGetLog:
                        var query = string.IsNullOrEmpty(request.Payload)
                            ? new LogQuery()
                            : PipeJson.Deserialize<LogQuery>(request.Payload);
                        var entries = _host.GetLog(query.Max, query.RuleId, query.AfterId);
                        return IpcResponse.Ok(PipeJson.Serialize(new LogPage
                        {
                            Entries = new System.Collections.Generic.List<ChangeLogEntry>(entries),
                            LastId = _host.GetLogLastId()
                        }));

                    case IpcProtocol.CommandClearLog:
                        _host.ClearLog();
                        return IpcResponse.Ok();

                    case IpcProtocol.CommandGetConflicts:
                        var page = PipeJson.Deserialize<ConflictPageQuery>(request.Payload);
                        return IpcResponse.Ok(PipeJson.Serialize(_host.GetConflicts(page)));

                    case IpcProtocol.CommandGetSettings:
                        return IpcResponse.Ok(PipeJson.Serialize(_host.GetSettings()));

                    case IpcProtocol.CommandSaveSettings:
                        var next = SettingsWrite.Parse(request.Payload, out var expected);
                        if (expected == null) return IpcResponse.Fail(RuleChange.UpgradeMessage);
                        _host.SaveSettings(next, expected);
                        return IpcResponse.Ok();

                    case IpcProtocol.CommandSetMonitoring:
                        _host.SetMonitoring(bool.Parse(PipeJson.Deserialize<string>(request.Payload)));
                        return IpcResponse.Ok();

                    case IpcProtocol.CommandReloadRules:
                        _host.Reload();
                        return IpcResponse.Ok();

                    case IpcProtocol.CommandPauseAll:
                        _host.PauseAll(PipeJson.Deserialize<int>(request.Payload));
                        return IpcResponse.Ok();

                    case IpcProtocol.CommandResumeAll:
                        _host.ResumeAll();
                        return IpcResponse.Ok();

                    case IpcProtocol.CommandScanNamespaces:
                        return IpcResponse.Ok(PipeJson.Serialize(
                            new NameSpaceScanResult { Entries = _host.ScanNameSpaces() }));

                    case IpcProtocol.CommandListNameSpaceBackups:
                        return IpcResponse.Ok(PipeJson.Serialize(new NameSpaceBackupListResult
                        {
                            Backups = _host.ListNameSpaceBackups()
                        }));

                    case IpcProtocol.CommandRestoreLatestNameSpaceBackup:
                        return IpcResponse.Ok(PipeJson.Serialize(_host.RestoreLatestNameSpaceBackup()));

                    case IpcProtocol.CommandRestoreNameSpaceBackup:
                        return IpcResponse.Ok(PipeJson.Serialize(
                            _host.RestoreNameSpaceBackup(PipeJson.Deserialize<string>(request.Payload))));

                    default:
                        return IpcResponse.Fail("unknown command: " + request.Command);
                }
            }
            catch (Exception ex)
            {
                return IpcResponse.Fail(ex.Message);
            }
        }
    }
}
