# Installer service-management verification

`EverDefault.iss` now checks `Exec` launch results and `sc.exe` exit codes, polls the Service
Control Manager for `STOPPED` / `RUNNING` / deletion with bounded timeouts, distinguishes
service-not-found (`1060`) from real failures, and rolls back a partially created service before
aborting setup.

## Compile check

```powershell
& 'C:\Program Files (x86)\Inno Setup 7\ISCC.exe' /DMyAppVersion=2.0.4 installer\EverDefault.iss
```

The script must compile without errors. The installation log (`/LOG=...`) records every `sc.exe`
exit code, output snippet, state-poll result, rollback, and timeout message.

## Scenario matrix

Run each case on a disposable Windows VM (tested on Windows 8.1 / 10 / 11 VMs during development):

| Scenario | Setup | Expected result |
| --- | --- | --- |
| First install | No `EverDefault` service | `sc query` returns `1060`; installer creates service, waits for `RUNNING`, setup succeeds. |
| Upgrade/reinstall | Existing `EverDefault` service running | `PrepareToInstall` stops, waits for `STOPPED`, deletes, waits until `1060`, then copies files and installs. |
| Service not found | No service | Stop/delete paths treat `1060` as success (nothing to remove); install continues. |
| Service not started | Existing stopped service | `sc stop` returns `1062` (`SC_NOT_STARTED`) and delete proceeds. |
| Access denied (pre-install) | Run setup without elevation / deny service control | `sc stop`/`delete` returns `5`; `PrepareToInstall` returns an error and aborts before touching files. |
| Access denied (post-install) | Revoke service creation rights after elevation | `sc create` returns `5`; installer aborts with the exit code and log details; no success page. |
| Start timeout/failure | Service binary fails to start or SCM never reaches `RUNNING` | Installer waits up to 15 seconds, stops/deletes the partially created service, aborts setup with recent `sc query` state. |
| Config failure/rollback | `sc description` or `sc failure` returns non-zero | Installer deletes the just-created service and aborts. |
| Uninstall | Installed service | Stops, waits for `STOPPED`, deletes, waits for `1060`; then asks whether to remove data. If stop/delete fails, uninstall aborts and shows the error. |

Manual checks:

```cmd
sc.exe query EverDefault
echo %errorlevel%   :: 1060 when absent, 0 when present
sc.exe stop EverDefault
echo %errorlevel%   :: 1062 when not started, 5 when access denied
```
