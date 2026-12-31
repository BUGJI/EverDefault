using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using EverDefault.Core.Os;
using EverDefault.Ipc;
using EverDefault.Persistence;
using EverDefault.Registry;
using EverDefault.Registry.Access;
using EverDefault.Registry.Users;
using EverDefault.Service.Hosting;

namespace EverDefault.Service
{
    internal static class Program
    {
        private static void Main(string[] args)
        {
            if (args.Any(a => string.Equals(a, "--ping", StringComparison.OrdinalIgnoreCase)))
            {
                RunPing();
                return;
            }

            if (args.Any(a => string.Equals(a, "--users", StringComparison.OrdinalIgnoreCase)))
            {
                RunUsers();
                return;
            }

            if (args.Any(a => string.Equals(a, "--saverule", StringComparison.OrdinalIgnoreCase)))
            {
                RunSaveRule();
                return;
            }

            if (args.Any(a => string.Equals(a, "--getlog", StringComparison.OrdinalIgnoreCase)))
            {
                RunGetLog();
                return;
            }

            if (args.Any(a => string.Equals(a, "--import", StringComparison.OrdinalIgnoreCase)))
            {
                var index = Array.FindIndex(args, a => string.Equals(a, "--import", StringComparison.OrdinalIgnoreCase));
                RunImport(index >= 0 && index + 1 < args.Length ? args[index + 1] : null);
                return;
            }

            var host = Build();
            var console = Environment.UserInteractive;

            foreach (var arg in args)
            {
                if (string.Equals(arg, "--console", StringComparison.OrdinalIgnoreCase))
                    console = true;
            }

            host.HostMode = console ? ServiceHostMode.User : ServiceHostMode.Service;

            if (console)
            {
                RunConsole(host, GetParentPid(args));
            }
            else
            {
                System.ServiceProcess.ServiceBase.Run(new EverDefaultWindowsService(host));
            }
        }

        private static void RunConsole(EngineHost host, int parentPid)
        {
            host.Trace += message => Console.WriteLine("[" + DateTime.Now.ToString("HH:mm:ss") + "] " + message);
            host.Start();

            Console.WriteLine("EverDefault service running (console mode). Press Ctrl+C to stop.");
            var stop = new ManualResetEvent(false);
            Console.CancelKeyPress += (sender, eventArgs) =>
            {
                eventArgs.Cancel = true;
                stop.Set();
            };

            // When spawned by the tray we are hidden and have no console to close: exit
            // together with the parent so a user-mode engine never lingers as an orphan.
            if (parentPid > 0)
            {
                var watcher = new Thread(() =>
                {
                    while (!stop.WaitOne(2000))
                    {
                        try
                        {
                            Process.GetProcessById(parentPid).Dispose();
                        }
                        catch (ArgumentException)
                        {
                            stop.Set();
                            return;
                        }
                        catch (Exception)
                        {
                            // transient failure; keep watching
                        }
                    }
                });
                watcher.IsBackground = true;
                watcher.Start();
            }

            stop.WaitOne();

            host.Dispose();
        }

        private static int GetParentPid(string[] args)
        {
            var index = Array.FindIndex(
                args, a => string.Equals(a, "--parent", StringComparison.OrdinalIgnoreCase));
            if (index < 0 || index + 1 >= args.Length)
                return 0;

            int pid;
            return int.TryParse(args[index + 1], out pid) ? pid : 0;
        }

        private static void RunImport(string file)
        {
            if (string.IsNullOrEmpty(file) || !System.IO.File.Exists(file))
            {
                Console.WriteLine("usage: --import <rules.json>");
                return;
            }

            var document = PipeJson.Deserialize<Core.Model.RuleDocument>(System.IO.File.ReadAllText(file));
            if (document == null || document.Rules == null)
            {
                Console.WriteLine("invalid document");
                return;
            }

            var client = new PipeClient();
            var payload = new System.Collections.Generic.List<Core.Model.RuleBase>();
            foreach (var dto in document.Rules)
            {
                string error;
                var rule = Core.Model.RuleDocumentMapper.ToRule(dto, out error);
                if (rule == null)
                {
                    Console.WriteLine("skip: " + error);
                    continue;
                }

                payload.Add(rule);
            }

            if (payload.Count == 0)
            {
                Console.WriteLine("imported 0/" + document.Rules.Count);
                return;
            }

            var response = client.Send(IpcProtocol.CommandChangeRules, RuleChange.Save(payload, null));
            Console.WriteLine(response.Success
                ? "ok   " + payload.Count + " rule(s)"
                : "FAIL -> " + response.Error);
            Console.WriteLine("imported " + (response.Success ? payload.Count : 0)
                              + "/" + document.Rules.Count);
        }

        private static void RunGetLog()
        {
            var client = new PipeClient();
            var response = client.Send(IpcProtocol.CommandGetLog, new LogQuery { Max = 50 });
            Console.WriteLine(response.Success ? response.Payload : "FAIL: " + response.Error);
        }

        private static void RunSaveRule()
        {
            var client = new PipeClient();
            var rule = new Core.Model.CustomRegistryRule
            {
                Name = "cli-test",
                Mode = Core.Model.RuleMode.Monitor,
                Action = Core.Model.RuleAction.LogOnly,
                OnMismatch = Core.Model.RuleAction.LogOnly,
                MatchType = Core.Model.ValueMatchType.AnyChange,
                KeyPatterns = new System.Collections.Generic.List<string>
                {
                    @"HKEY_CURRENT_USER\Software\EverDefaultTest"
                }
            };

            var response = client.Send(IpcProtocol.CommandChangeRules, RuleChange.Save(new[] { rule }, null));
            Console.WriteLine("saveRule success=" + response.Success + " error=" + (response.Error ?? "-"));

            var list = client.Send(IpcProtocol.CommandGetRules, RuleListQuery.Summary);
            Console.WriteLine("getRules success=" + list.Success);
            Console.WriteLine(list.Payload);

            try
            {
                var parsed = RuleCodec.DeserializeObject<RuleListResult>(list.Payload);
                Console.WriteLine("parsed rules=" + (parsed == null ? -1 : parsed.Rules.Count)
                                  + " modules=" + string.Join(",", parsed.Rules.ConvertAll(r => r.Module.ToString())));
            }
            catch (Exception ex)
            {
                Console.WriteLine("PARSE FAILED: " + ex.Message);
            }
        }

        private static void RunUsers()
        {
            var settings = new JsonSettingsStore().Load();
            var scope = new UserScope(settings.TargetUserScope);
            Console.WriteLine("TargetUserScope=" + settings.TargetUserScope + " IsSystem=" + scope.IsSystem);

            foreach (var sid in scope.Sids)
            {
                var expanded = string.Join("; ", scope.ExpandCurrentUser(
                    @"HKEY_CURRENT_USER\Software\Microsoft\Windows\CurrentVersion\Explorer\FileExts\.pdf\UserChoice"));
                Console.WriteLine("  " + sid + " -> " + expanded);
            }
        }

        private static void RunPing()
        {
            var client = new PipeClient();
            var response = client.Send(IpcProtocol.CommandGetStatus);
            if (!response.Success)
            {
                Console.WriteLine("FAIL: " + response.Error);
                Environment.ExitCode = 1;
                return;
            }

            Console.WriteLine(response.Payload);
        }

        private static EngineHost Build()
        {
            // Resolve an interrupted paired write before loading rules or running migrations.
            RuleFilePair.Recover(DataPaths.RulesFile, DataPaths.BaselinesFile);
            var ruleStore = new JsonRuleStore();
            var baselineStore = new JsonBaselineStore();
            var logStore = new JsonChangeLogStore();
            var settingsStore = new JsonSettingsStore();
            var registry = new RegistryAccess();
            var os = OsInfoDetector.Detect();

            return new EngineHost(ruleStore, baselineStore, logStore, settingsStore, registry, os);
        }
    }
}
