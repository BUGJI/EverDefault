# Named-pipe IPC authorization

The engine listens on `EverDefault.Service.v1`. Authorization is enforced in two layers:

1. **Pipe DACL** (`PipeSecurityFactory`): limits who can open the pipe.
2. **Server-side client authentication + command policy** (`PipeClientAuthenticator`,
   `IpcAuthorizationPolicy`, enforced by `IpcDispatcher`): limits what an authenticated client may
   do. UI visibility and client-side checks are not trusted.

## Client identity

After the first request frame is received, the server calls `ImpersonateNamedPipeClient`, obtains
the impersonated Windows token via `WindowsIdentity.GetCurrent(true)`, records the user SID,
group SIDs, SYSTEM flag and effective administrator role, and immediately calls `RevertToSelf`.
The identity is attached to that pipe connection and passed to the dispatcher for every command.

## Per-user mode (`--console` / tray-spawned engine)

- Pipe DACL: only the owning interactive user SID (and SYSTEM for cleanup) has access.
- Policy: only an authenticated client whose user SID equals the engine process user SID may call
  any command. Another local user, even an administrator, is rejected. The engine runs with the
  user's own privileges, so commands do not cross a privilege boundary.

## Service mode (installed Windows service, normally LocalSystem)

- Pipe DACL: `SYSTEM` and `Administrators` have full control; `Authenticated Users` has
  `ReadWrite` only (no `CreateNewInstance`).
- Policy:
  - **Read-only** commands are allowed for any authenticated client: `ping`, `getStatus`,
    `getRules`, `getLog`, `getConflicts`, `getSettings`, `scanNamespaces`,
    `listNameSpaceBackups`.
  - **User-scoped** (`saveRule`, `saveRules`, `deleteRule`, `deleteRules`, `reloadRules`) and
    **privileged** (`saveSettings`, `setMonitoring`, `pauseAll`, `resumeAll`, `clearLog`, `runAll`,
    `runRule`, `runRules`, `saveRuleAndRun`, `saveRulesAndRun`,
    `restoreLatestNameSpaceBackup`, `restoreNameSpaceBackup`) commands are allowed only when the
    client is SYSTEM, an elevated member of Administrators, or matches an explicitly configured
    SID/group.
  - Unknown commands are rejected for everyone (fail closed).
- Explicit extra identities are configured in `%ProgramData%\EverDefault\settings.json` (or the
  active test settings file) as a `serviceAuthorizedSids` array of user or group SIDs. Invalid or
  empty entries are ignored. Only grant this to identities you trust to change rules that operate
  as SYSTEM.
- Rule payloads are validated before saving/executing (`RuleTargetValidator`): registry targets
  must be well-formed keys below a known hive, custom rules must have at least one target, and
  `WritePolicy` requires a policy key.
- Authorization failures are traced with command name, client SID and decision reason only; no
  payload, rule content or personal data is logged.
