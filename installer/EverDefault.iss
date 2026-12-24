; EverDefault installer script (Inno Setup 6)
; Compile with build-installer.cmd (which builds dist\ first).

#define MyAppName "EverDefault"
; 版本号的唯一来源是仓库根的 Directory.Build.props（<Version>）：
; build-installer.cmd 会读取它并以 ISCC /DMyAppVersion=<版本> 传入，
; 下面这段仅在直接编译本脚本（不经 build-installer.cmd）时作为兜底默认值。
#ifndef MyAppVersion
  #define MyAppVersion "2.0.4"
#endif
#define MyAppExeName "EverDefault.App.exe"
#define MyServiceExeName "EverDefault.Service.exe"
#define MyServiceName "EverDefault"

[Setup]
AppId={{6B2D5F3A-9C41-4E7B-A8D2-1F0C3E5A7B90}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher=EverDefault
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
AllowNoIcons=yes
OutputDir=Output
OutputBaseFilename=EverDefault-Setup-{#MyAppVersion}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=6.1sp1
UninstallDisplayIcon={app}\{#MyAppExeName}
SetupIconFile=..\src\EverDefault.App\Assets\logo.ico

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务:"

[Files]
Source: "..\dist\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{autoprograms}\{#MyAppName}\使用说明"; Filename: "{app}\README.txt"
Name: "{autoprograms}\{#MyAppName}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "运行 {#MyAppName}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
const
  SC_NOT_FOUND = 1060;
  SC_NOT_STARTED = 1062;
  SC_ALREADY_RUNNING = 1056;
  SC_ALREADY_EXISTS = 1073;
  SC_MARKED_FOR_DELETE = 1072;
  SERVICE_STOP_TIMEOUT_MS = 15000;
  SERVICE_START_TIMEOUT_MS = 15000;
  SERVICE_DELETE_TIMEOUT_MS = 15000;

function ServiceName: String;
begin
  Result := '{#MyServiceName}';
end;

function ServiceExePath: String;
begin
  Result := ExpandConstant('{app}\{#MyServiceExeName}');
end;

{ Runs sc.exe with output captured to a temporary file and returns its exit code.
  -1 means Exec itself failed to launch the helper process. }
function RunSc(const Params: String; var Output: String): Integer;
var
  CmdExe, ScExe, TmpFile, CmdLine: String;
  RawOutput: AnsiString;
  Code: Integer;
begin
  Output := '';
  CmdExe := ExpandConstant('{sys}\cmd.exe');
  ScExe := ExpandConstant('{sys}\sc.exe');
  TmpFile := ExpandConstant('{tmp}\everdefault-sc-output.txt');
  DeleteFile(TmpFile);

  { cmd /c ""<sc.exe>" <params> > "<tmp>" 2>&1" }
  CmdLine := '/c ""' + ScExe + '" ' + Params + ' > "' + TmpFile + '" 2>&1"';
  if not Exec(CmdExe, CmdLine, '', SW_HIDE, ewWaitUntilTerminated, Code) then
  begin
    Log('Failed to launch sc.exe for: ' + Params);
    Result := -1;
    Exit;
  end;

  if FileExists(TmpFile) then
  begin
    LoadStringFromFile(TmpFile, RawOutput);
    Output := RawOutput;
    DeleteFile(TmpFile);
  end;

  Log('sc.exe ' + Params + ' -> exit ' + IntToStr(Code)
      + '; output=' + Trim(Output));
  Result := Code;
end;

function QueryServiceState(var Output: String): Integer;
begin
  Result := RunSc('query ' + ServiceName, Output);
end;

function OutputLooksLikeRunning(const Output: String): Boolean;
begin
  Result := Pos('RUNNING', Uppercase(Output)) > 0;
end;

function OutputLooksLikeStopped(const Output: String): Boolean;
begin
  Result := Pos('STOPPED', Uppercase(Output)) > 0;
end;

{ Polls the Service Control Manager until the expected state is observed.
  Returns False on timeout or if the service disappears while waiting. }
function WaitForServiceState(const DesiredState: String; TimeoutMs: Integer;
  var LastOutput: String): Boolean;
var
  Remaining, Code: Integer;
begin
  Result := False;
  Remaining := TimeoutMs;
  while Remaining > 0 do
  begin
    Code := QueryServiceState(LastOutput);
    if Code = SC_NOT_FOUND then
      Exit;

    if (Code = 0) then
    begin
      if (DesiredState = 'RUNNING') and OutputLooksLikeRunning(LastOutput) then
      begin
        Result := True;
        Exit;
      end;
      if (DesiredState = 'STOPPED') and OutputLooksLikeStopped(LastOutput) then
      begin
        Result := True;
        Exit;
      end;
    end;

    Sleep(500);
    Remaining := Remaining - 500;
  end;
end;

function WaitForServiceDeletion(TimeoutMs: Integer; var LastOutput: String): Boolean;
var
  Remaining, Code: Integer;
begin
  Result := False;
  Remaining := TimeoutMs;
  while Remaining > 0 do
  begin
    Code := QueryServiceState(LastOutput);
    if Code = SC_NOT_FOUND then
    begin
      Result := True;
      Exit;
    end;

    Sleep(500);
    Remaining := Remaining - 500;
  end;
end;

function ErrorSuffix(const Output: String): String;
var
  S: String;
begin
  S := Trim(Output);
  if Length(S) > 400 then
    S := Copy(S, 1, 400) + '...';
  Result := S;
end;

{ Stops the tray app, then stops and deletes the old Windows service.
  Returns an empty string on success (including when the service does not exist). }
function StopServiceAndApp: String;
var
  Code, DummyCode: Integer;
  Output, ServiceOutput: String;
begin
  Result := '';

  { Best effort: close the tray UI so files are not locked during upgrade. }
  if not Exec(ExpandConstant('{sys}\taskkill.exe'), '/im {#MyAppExeName} /f', '',
       SW_HIDE, ewWaitUntilTerminated, DummyCode) then
    Log('taskkill launch failed (continuing)')
  else if (DummyCode <> 0) and (DummyCode <> 128) then
    Log('taskkill returned ' + IntToStr(DummyCode) + ' (continuing)');

  Code := QueryServiceState(ServiceOutput);
  if Code = SC_NOT_FOUND then
  begin
    Log('Service ' + ServiceName + ' is not installed; nothing to stop or delete.');
    Exit;
  end;
  if Code <> 0 then
  begin
    Result := '无法查询服务状态（sc query 退出码 ' + IntToStr(Code) + '）：'
      + ErrorSuffix(ServiceOutput);
    Log('StopServiceAndApp failed: ' + Result);
    Exit;
  end;

  { Stop the service and wait for STOPPED. }
  Code := RunSc('stop ' + ServiceName, Output);
  if Code = -1 then
  begin
    Result := '无法启动服务控制命令 sc.exe stop。';
    Log('StopServiceAndApp failed: ' + Result);
    Exit;
  end;

  if Code = SC_NOT_FOUND then
  begin
    Log('Service disappeared while stopping; continuing to create a fresh service.');
  end
  else if (Code <> 0) and (Code <> SC_NOT_STARTED) then
  begin
    Result := '停止服务失败（sc stop 退出码 ' + IntToStr(Code) + '）：'
      + ErrorSuffix(Output);
    Log('StopServiceAndApp failed: ' + Result);
    Exit;
  end
  else
  begin
    if not WaitForServiceState('STOPPED', SERVICE_STOP_TIMEOUT_MS, ServiceOutput) then
    begin
      { A concurrent uninstall/delete can make the service vanish while waiting. }
      if QueryServiceState(ServiceOutput) = SC_NOT_FOUND then
        Log('Service was deleted while waiting for it to stop.')
      else
      begin
        Result := '等待服务停止超时（' + IntToStr(SERVICE_STOP_TIMEOUT_MS)
          + ' 毫秒）。最近状态：' + ErrorSuffix(ServiceOutput);
        Log('StopServiceAndApp failed: ' + Result);
        Exit;
      end;
    end;
  end;

  { Delete the service and wait for the SCM to actually forget it. }
  Code := RunSc('delete ' + ServiceName, Output);
  if Code = SC_NOT_FOUND then
  begin
    Log('Service already absent when deleting.');
    Exit;
  end;
  if Code <> 0 then
  begin
    Result := '删除旧服务失败（sc delete 退出码 ' + IntToStr(Code) + '）：'
      + ErrorSuffix(Output);
    Log('StopServiceAndApp failed: ' + Result);
    Exit;
  end;

  if not WaitForServiceDeletion(SERVICE_DELETE_TIMEOUT_MS, ServiceOutput) then
  begin
    Result := '等待旧服务删除完成超时（' + IntToStr(SERVICE_DELETE_TIMEOUT_MS)
      + ' 毫秒）。最近状态：' + ErrorSuffix(ServiceOutput);
    Log('StopServiceAndApp failed: ' + Result);
  end;
end;

{ Rolls back a partially installed service; used when a later service-management
  command fails. Errors are logged but the original failure is returned to the caller. }
procedure RollbackServiceInstall;
var
  Err: String;
begin
  Log('Rolling back service installation...');
  Err := StopServiceAndApp;
  if Err <> '' then
    Log('Rollback warning: ' + Err);
end;

{ Creates, configures, and starts the Windows service. Returns an empty string on success. }
function InstallService: String;
var
  Code: Integer;
  Output, ServiceOutput, BinPath, Arguments: String;
begin
  Result := '';
  BinPath := ServiceExePath;

  if not FileExists(BinPath) then
  begin
    Result := '找不到服务程序：' + BinPath;
    Log('InstallService failed: ' + Result);
    Exit;
  end;

  Code := QueryServiceState(ServiceOutput);
  if Code = 0 then
  begin
    Result := '服务 ' + ServiceName + ' 仍然存在，无法完成全新安装。'
      + '请先运行卸载程序或删除旧服务。状态：' + ErrorSuffix(ServiceOutput);
    Log('InstallService failed: ' + Result);
    Exit;
  end;
  if Code <> SC_NOT_FOUND then
  begin
    Result := '查询服务是否存在失败（sc query 退出码 ' + IntToStr(Code) + '）：'
      + ErrorSuffix(ServiceOutput);
    Log('InstallService failed: ' + Result);
    Exit;
  end;

  { 1. Create the service. }
  Arguments := 'create ' + ServiceName + ' binPath= "' + BinPath
    + '" start= auto DisplayName= "EverDefault Registry Guard"';
  Code := RunSc(Arguments, Output);
  if Code <> 0 then
  begin
    if Code = SC_ALREADY_EXISTS then
      Result := '创建服务失败：服务已存在（sc create 退出码 ' + IntToStr(Code) + '）。'
    else
      Result := '创建服务失败（sc create 退出码 ' + IntToStr(Code) + '）：'
        + ErrorSuffix(Output);
    Log('InstallService failed: ' + Result);
    Exit;
  end;

  { 2. Description. }
  Code := RunSc('description ' + ServiceName
    + ' "EverDefault：守住你选择的默认程序和系统设置，被其他程序改动时自动改回。"', Output);
  if Code <> 0 then
  begin
    Result := '设置服务描述失败（sc description 退出码 ' + IntToStr(Code) + '）：'
      + ErrorSuffix(Output);
    Log('InstallService failed: ' + Result);
    RollbackServiceInstall;
    Exit;
  end;

  { 3. Failure recovery policy. }
  Code := RunSc('failure ' + ServiceName
    + ' reset= 86400 actions= restart/5000/restart/5000/restart/5000', Output);
  if Code <> 0 then
  begin
    Result := '设置服务失败恢复策略失败（sc failure 退出码 ' + IntToStr(Code) + '）：'
      + ErrorSuffix(Output);
    Log('InstallService failed: ' + Result);
    RollbackServiceInstall;
    Exit;
  end;

  { 4. Start and verify the service reaches RUNNING. }
  Code := RunSc('start ' + ServiceName, Output);
  if (Code <> 0) and (Code <> SC_ALREADY_RUNNING) then
  begin
    Result := '启动服务失败（sc start 退出码 ' + IntToStr(Code) + '）：'
      + ErrorSuffix(Output);
    Log('InstallService failed: ' + Result);
    RollbackServiceInstall;
    Exit;
  end;

  if not WaitForServiceState('RUNNING', SERVICE_START_TIMEOUT_MS, ServiceOutput) then
  begin
    Result := '等待服务启动超时（' + IntToStr(SERVICE_START_TIMEOUT_MS)
      + ' 毫秒）。最近状态：' + ErrorSuffix(ServiceOutput);
    Log('InstallService failed: ' + Result);
    RollbackServiceInstall;
    Exit;
  end;

  Log('Service ' + ServiceName + ' installed and verified RUNNING.');
end;

procedure AskRemoveData;
var
  DataDir: String;
begin
  DataDir := ExpandConstant('{commonappdata}\EverDefault');
  if DirExists(DataDir) then
  begin
    if MsgBox('是否一并删除用户数据？' + #13#10 + DataDir + #13#10 + #13#10 +
              '选择“否”会保留规则、基线、日志和设置，方便日后重装。',
              mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      DelTree(DataDir, True, True, True);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Err: String;
begin
  Err := StopServiceAndApp;
  if Err <> '' then
  begin
    Log('PrepareToInstall aborted: ' + Err);
    Result := Err + #13#10#13#10 + '安装已中止，未修改现有安装。';
    Exit;
  end;
  Result := '';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Err: String;
begin
  if CurStep = ssPostInstall then
  begin
    Err := InstallService;
    if Err <> '' then
    begin
      Log('Post-install service setup failed; aborting setup: ' + Err);
      RaiseException(Err + #13#10#13#10 + '服务安装失败，安装未完成。详细信息已写入安装日志。');
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Err: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    Err := StopServiceAndApp;
    if Err <> '' then
    begin
      Log('Uninstall failed: ' + Err);
      RaiseException('无法停止或删除服务：' + #13#10 + Err + #13#10#13#10
        + '卸载已中止。请以管理员身份重试或先手动停止服务。');
    end;
    AskRemoveData;
  end;
end;
