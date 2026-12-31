using System;
using System.Collections.Generic;
using System.IO.Pipes;
using System.Linq;
using System.Security.AccessControl;
using System.Security.Principal;
using EverDefault.Core.Model;
using EverDefault.Ipc;
using EverDefault.Registry;
using EverDefault.Service.Hosting;
using Xunit;

namespace EverDefault.Tests
{
    public sealed class IpcAuthorizationTests
    {
        private const string UserSid = "S-1-5-21-1-2-3-1001";
        private const string OtherSid = "S-1-5-21-1-2-3-1002";
        private const string WhitelistedUserSid = "S-1-5-21-1-2-3-2001";
        private const string WhitelistedGroupSid = "S-1-5-21-1-2-3-3001";

        private static ClientIdentity Identity(
            string sid,
            bool authenticated = true,
            bool admin = false,
            bool system = false,
            params string[] groups)
        {
            return new ClientIdentity(sid, "user", authenticated, groups, admin, system);
        }

        [Fact]
        public void ServiceMode_ReadOnlyAllowedForAuthenticatedUser()
        {
            var policy = new IpcAuthorizationPolicy(ServiceHostMode.Service, null, UserSid);
            var client = Identity(UserSid);

            Assert.Equal(IpcAccessDecision.Allow, policy.Authorize(IpcProtocol.CommandPing, client));
            Assert.Equal(IpcAccessDecision.Allow, policy.Authorize(IpcProtocol.CommandGetStatus, client));
            Assert.Equal(IpcAccessDecision.Allow, policy.Authorize(IpcProtocol.CommandGetRules, client));
            Assert.Equal(IpcAccessDecision.Allow, policy.Authorize(IpcProtocol.CommandGetLog, client));
            Assert.Equal(IpcAccessDecision.Allow, policy.Authorize(IpcProtocol.CommandGetSettings, client));
        }

        [Fact]
        public void ServiceMode_WriteAndExecuteDeniedForOrdinaryUser()
        {
            var policy = new IpcAuthorizationPolicy(ServiceHostMode.Service, null, UserSid);
            var client = Identity(UserSid);

            var writeCommands = new[]
            {
                IpcProtocol.CommandChangeRules,
                IpcProtocol.CommandSaveRule,
                IpcProtocol.CommandSaveRules,
                IpcProtocol.CommandDeleteRule,
                IpcProtocol.CommandDeleteRules,
                IpcProtocol.CommandReloadRules,
                IpcProtocol.CommandSaveSettings,
                IpcProtocol.CommandSetMonitoring,
                IpcProtocol.CommandPauseAll,
                IpcProtocol.CommandResumeAll,
                IpcProtocol.CommandClearLog,
                IpcProtocol.CommandRunAll,
                IpcProtocol.CommandRunRule,
                IpcProtocol.CommandRunRules,
                IpcProtocol.CommandSaveRuleAndRun,
                IpcProtocol.CommandSaveRulesAndRun,
                IpcProtocol.CommandRestoreLatestNameSpaceBackup,
                IpcProtocol.CommandRestoreNameSpaceBackup
            };

            foreach (var command in writeCommands)
                Assert.Equal(IpcAccessDecision.DenyForbidden, policy.Authorize(command, client));
        }

        [Fact]
        public void ServiceMode_AdminAndSystemAndWhitelistedSidsAllowed()
        {
            var policy = new IpcAuthorizationPolicy(
                ServiceHostMode.Service,
                new[] { WhitelistedUserSid, WhitelistedGroupSid },
                UserSid);

            Assert.Equal(IpcAccessDecision.Allow,
                policy.Authorize(IpcProtocol.CommandSaveSettings, Identity(UserSid, admin: true)));
            Assert.Equal(IpcAccessDecision.Allow,
                policy.Authorize(IpcProtocol.CommandRunAll, Identity("S-1-5-18", system: true)));
            Assert.Equal(IpcAccessDecision.Allow,
                policy.Authorize(IpcProtocol.CommandSaveRule, Identity(WhitelistedUserSid)));
            Assert.Equal(IpcAccessDecision.Allow,
                policy.Authorize(IpcProtocol.CommandRunRule, Identity(UserSid, groups: WhitelistedGroupSid)));
            Assert.Equal(IpcAccessDecision.DenyForbidden,
                policy.Authorize(IpcProtocol.CommandRunRule, Identity(OtherSid)));
        }

        [Fact]
        public void ServiceMode_UnknownAndUnauthenticatedDenied()
        {
            var policy = new IpcAuthorizationPolicy(ServiceHostMode.Service, null, UserSid);

            Assert.Equal(IpcAccessDecision.DenyForbidden,
                policy.Authorize("deleteEverything", Identity(UserSid, admin: true)));
            Assert.Equal(IpcAccessDecision.DenyUnauthenticated,
                policy.Authorize(IpcProtocol.CommandPing, Identity(UserSid, authenticated: false)));
            Assert.Equal(IpcAccessDecision.DenyUnauthenticated,
                policy.Authorize(IpcProtocol.CommandPing, null));
        }

        [Fact]
        public void UserMode_OnlyOwningUserAllowedForAllCommands()
        {
            var policy = new IpcAuthorizationPolicy(ServiceHostMode.User, null, UserSid);

            Assert.Equal(IpcAccessDecision.Allow,
                policy.Authorize(IpcProtocol.CommandSaveSettings, Identity(UserSid)));
            Assert.Equal(IpcAccessDecision.Allow,
                policy.Authorize(IpcProtocol.CommandRunAll, Identity(UserSid)));
            Assert.Equal(IpcAccessDecision.DenyForbidden,
                policy.Authorize(IpcProtocol.CommandPing, Identity(OtherSid)));
            Assert.Equal(IpcAccessDecision.DenyForbidden,
                policy.Authorize(IpcProtocol.CommandPing, Identity(OtherSid, admin: true)));
        }

        [Fact]
        public void PipeSecurity_SeparatePoliciesForUserAndServiceModes()
        {
            var service = PipeSecurityFactory.Create(ServiceHostMode.Service);
            var serviceRules = service.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<PipeAccessRule>()
                .ToList();

            var authenticated = serviceRules.Single(r => r.IdentityReference.Value
                == WellKnownSidStrings.AuthenticatedUsers);
            Assert.True(authenticated.PipeAccessRights.HasFlag(PipeAccessRights.ReadWrite));
            Assert.False(authenticated.PipeAccessRights.HasFlag(PipeAccessRights.CreateNewInstance));
            Assert.Contains(serviceRules, r => r.IdentityReference.Value == WellKnownSidStrings.LocalSystem
                && r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));

            var currentSid = WindowsIdentity.GetCurrent().User.Value;
            var user = PipeSecurityFactory.Create(ServiceHostMode.User);
            var userRules = user.GetAccessRules(true, true, typeof(SecurityIdentifier))
                .Cast<PipeAccessRule>()
                .ToList();
            Assert.DoesNotContain(userRules, r => r.IdentityReference.Value
                == WellKnownSidStrings.AuthenticatedUsers);
            Assert.Contains(userRules, r => r.IdentityReference.Value == currentSid
                && r.PipeAccessRights.HasFlag(PipeAccessRights.FullControl));
        }

        [Fact]
        public void RuleTargetValidator_RejectsMalformedOrRootlessTargets()
        {
            var valid = new CustomRegistryRule
            {
                KeyPatterns = new List<string> { @"HKCU\Software\Example" },
                ValueName = "V"
            };
            Assert.Null(RuleTargetValidator.Validate(valid));

            var noTargets = new CustomRegistryRule { ValueName = "V" };
            Assert.NotNull(RuleTargetValidator.Validate(noTargets));

            var unknownHive = new CustomRegistryRule
            {
                KeyPatterns = new List<string> { @"NOT_A_HIVE\Software\Example" }
            };
            Assert.NotNull(RuleTargetValidator.Validate(unknownHive));

            var bareHive = new CustomRegistryRule
            {
                KeyPatterns = new List<string> { "HKEY_CURRENT_USER" }
            };
            Assert.NotNull(RuleTargetValidator.Validate(bareHive));

            var missingPolicy = new CustomRegistryRule
            {
                KeyPatterns = new List<string> { @"HKCU\Software\Example" },
                Action = RuleAction.WritePolicy
            };
            Assert.NotNull(RuleTargetValidator.Validate(missingPolicy));
        }

        [Fact]
        public void PipeServer_AuthenticatesClientAndPassesIdentityToHandler()
        {
            var pipeName = "EverDefault.Test." + Guid.NewGuid().ToString("N");
            ClientIdentity observed = null;
            var logs = new List<string>();
            using (var server = new PipeServer(
                pipeName,
                ServiceHostMode.User,
                (request, client) =>
                {
                    observed = client;
                    return IpcResponse.Ok("\"ok\"");
                }))
            {
                server.Log += logs.Add;
                server.Start();
                var response = new PipeClient(pipeName).Send(
                    new IpcRequest { Command = IpcProtocol.CommandPing });

                Assert.True(response.Success, response.Error + " logs=" + string.Join("; ", logs));
                Assert.NotNull(observed);
                Assert.True(observed.IsAuthenticated);
                Assert.Equal(WindowsIdentity.GetCurrent().User.Value, observed.UserSid);
            }
        }

        [Fact]
        public void Dispatcher_DeniesOrdinaryUserWriteBeforeMutatingHost()
        {
            using (var dir = new TempDirectory())
            using (var host = new EngineHost(
                new EverDefault.Persistence.JsonRuleStore(dir.File("rules.json")),
                new EverDefault.Persistence.JsonBaselineStore(dir.File("baselines.json")),
                new EverDefault.Persistence.JsonChangeLogStore(dir.File("changlog.json")),
                new EverDefault.Persistence.JsonSettingsStore(dir.File("settings.json")),
                new EverDefault.Registry.Access.RegistryAccess(),
                OsInfoDetector.Detect()))
            {
                host.HostMode = ServiceHostMode.Service;
                host.Reload();

                var dispatcher = new IpcDispatcher(host);
                var denied = dispatcher.Handle(
                    new IpcRequest
                    {
                        Command = IpcProtocol.CommandSaveSettings,
                        Payload = PipeJson.Serialize(new AppSettings { MonitoringEnabled = false })
                    },
                    Identity(UserSid));
                Assert.False(denied.Success);
                Assert.Equal("access denied", denied.Error);

                var allowedRead = dispatcher.Handle(
                    new IpcRequest { Command = IpcProtocol.CommandGetSettings },
                    Identity(UserSid));
                Assert.True(allowedRead.Success);
                Assert.True(host.GetSettings().MonitoringEnabled);

                var legacyWrite = dispatcher.Handle(
                    new IpcRequest
                    {
                        Command = IpcProtocol.CommandSaveSettings,
                        Payload = PipeJson.Serialize(new AppSettings { MonitoringEnabled = false })
                    },
                    Identity(UserSid, admin: true));
                Assert.False(legacyWrite.Success);
                Assert.Equal(RuleChange.UpgradeMessage, legacyWrite.Error);
                Assert.True(host.GetSettings().MonitoringEnabled);

                var allowedWrite = dispatcher.Handle(
                    new IpcRequest
                    {
                        Command = IpcProtocol.CommandSaveSettings,
                        Payload = PipeJson.Serialize(SettingsWrite.Create(
                            new AppSettings { MonitoringEnabled = false }, host.GetSettings()))
                    },
                    Identity(UserSid, admin: true));
                Assert.True(allowedWrite.Success);
                Assert.False(host.GetSettings().MonitoringEnabled);
            }
        }
    }
}
