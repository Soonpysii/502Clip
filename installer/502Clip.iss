#ifndef MyAppVersion
  #define MyAppVersion "1.0.0"
#endif
#ifndef StagingDir
  #define StagingDir "staging"
#endif
#ifndef OutputName
  #define OutputName "502Clip-Setup-" + MyAppVersion
#endif

[Setup]
AppId={{7E8B1A92-4F55-4E6D-9B2C-502C119A0001}
AppName=502Clip
AppVersion={#MyAppVersion}
AppVerName=502Clip {#MyAppVersion}
AppPublisher=SoonpySii
AppPublisherURL=https://github.com/Soonpysii/502Clip
AppSupportURL=https://github.com/Soonpysii/502Clip
DefaultDirName={autopf}\502Clip
DefaultGroupName=502Clip
DisableProgramGroupPage=yes
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=commandline
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
SetupIconFile=..\src\AgyClip\Resources\502Clip.ico
UninstallDisplayIcon={app}\502Clip.exe
UninstallDisplayName=502Clip
WizardStyle=modern
Compression=lzma2/ultra64
SolidCompression=yes
OutputDir=output
OutputBaseFilename={#OutputName}
CloseApplications=force
CloseApplicationsFilter=502Clip.exe,502clip-cli.exe
RestartApplications=no
AppMutex=Local\AgyClip_SingleInstance_Mutex_v1
ChangesEnvironment=yes

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl"

[Messages]
SetupAppTitle=502Clip 安装程序
SetupWindowTitle=安装 — 502Clip {#MyAppVersion}
WelcomeLabel1=欢迎安装 [name]
WelcomeLabel2=本向导将在您的电脑上安装 [name/ver]。%n%n• 按软件自动切换剪贴板，支持点击直贴%n• 快速屏幕截图、录屏与选区缩放%n• 局域网隔空快传、远程桌面与跨屏键鼠
ClickNext=单击“下一步”继续，或单击“取消”退出安装程序。
ButtonNext=下一步(&N) >
ButtonBack=< 上一步(&B)
ButtonCancel=取消
ButtonInstall=立即安装(&I)
ButtonFinish=完成(&F)
ButtonBrowse=浏览(&R)...
WizardSelectDir=选择安装位置
SelectDirDesc=您想将 [name] 安装到哪里？
SelectDirLabel3=安装程序将把 [name] 安装到以下文件夹中。
SelectDirBrowseLabel=要继续，请单击“下一步”。如果想选择其他文件夹，请单击“浏览”。
WizardSelectTasks=选择附加任务
SelectTasksDesc=您想要执行哪些附加任务？
SelectTasksLabel2=选择安装 [name] 时要执行的附加任务，然后单击“下一步”。
WizardReady=准备安装
ReadyLabel1=安装程序现已准备好在您的电脑上安装 [name]。
ReadyLabel2a=单击“安装”继续，如果要查看或更改任何设置，请单击“上一步”。
WizardInstalling=正在安装
InstallingLabel=正在您的电脑上安装 [name]，请稍候...
FinishedHeadingLabel=502Clip 安装完成
FinishedLabelNoIcons=安装程序已在您的电脑上完成 [name] 的安装。
FinishedLabel=安装程序已在您的电脑上完成 [name] 的安装。您可以通过桌面或开始菜单快捷方式启动。
ClickFinish=单击“完成”退出安装向导。
ExitSetupMessage=安装尚未完成。如果现在退出，将不会安装此程序。%n%n您确定要退出安装吗？
UninstallAppTitle=卸载 502Clip
UninstallAppFullTitle=卸载 502Clip
ConfirmUninstall=确定要从电脑上移除 %1 吗？用户剪贴板数据将被保留。
UninstalledAll=%1 已成功移除。
UninstalledMost=%1 已卸载完成，用户数据保留在安装目录中。

[Tasks]
Name: "desktopicon"; Description: "创建桌面快捷方式(&D)"; GroupDescription: "快捷方式与启动选项:"
Name: "autostart"; Description: "开机自动启动 502Clip(&A)"; GroupDescription: "快捷方式与启动选项:"
Name: "elevationservice"; Description: "安装并启用系统级远控服务（支持远程与跨屏操作 UAC 及管理员窗口）(&S)"; GroupDescription: "快捷方式与启动选项:"; Check: IsAdminInstallMode
Name: "addtopath"; Description: "将 502clip-cli 加入环境变量 PATH（供终端与 AI Agent 调用）(&P)"; GroupDescription: "快捷方式与启动选项:"

[Files]
Source: "{#StagingDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\502Clip"; Filename: "{app}\502Clip.exe"
Name: "{autoprograms}\卸载 502Clip"; Filename: "{uninstallexe}"
Name: "{autodesktop}\502Clip"; Filename: "{app}\502Clip.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "502Clip"; ValueData: """{app}\502Clip.exe"" --autostart"; Flags: uninsdeletevalue; Tasks: autostart

[UninstallDelete]
Type: files; Name: "{app}\502clip-error.log"

[UninstallRun]
Filename: "{app}\502Clip.exe"; Parameters: "--uninstall-service"; Flags: runhidden waituntilterminated; RunOnceId: "Uninstall502ClipService"; Check: IsAdminInstallMode

[Run]
Filename: "{app}\502Clip.exe"; Parameters: "--install-service"; StatusMsg: "正在启动系统级远控服务..."; Flags: runhidden waituntilterminated; Tasks: elevationservice; Check: IsAdminInstallMode
Filename: "{app}\502Clip.exe"; Description: "立即启动 502Clip"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
const
  SC_MANAGER_CONNECT = $0001;
  SERVICE_STOP = $0020;
  SERVICE_QUERY_STATUS = $0004;
  SERVICE_CONTROL_STOP = $00000001;
  SERVICE_STOPPED = $00000001;

type
  TServiceStatus = record
    dwServiceType: Cardinal;
    dwCurrentState: Cardinal;
    dwControlsAccepted: Cardinal;
    dwWin32ExitCode: Cardinal;
    dwServiceSpecificExitCode: Cardinal;
    dwCheckPoint: Cardinal;
    dwWaitHint: Cardinal;
  end;

var
  CapturedLegacyDataDir: String;

function OpenSCManagerW(lpMachineName, lpDatabaseName: String; dwDesiredAccess: Cardinal): THandle;
  external 'OpenSCManagerW@advapi32.dll stdcall';
function OpenServiceW(hSCManager: THandle; lpServiceName: String; dwDesiredAccess: Cardinal): THandle;
  external 'OpenServiceW@advapi32.dll stdcall';
function ControlService(hService: THandle; dwControl: Cardinal; var lpServiceStatus: TServiceStatus): Integer;
  external 'ControlService@advapi32.dll stdcall';
function QueryServiceStatus(hService: THandle; var lpServiceStatus: TServiceStatus): Integer;
  external 'QueryServiceStatus@advapi32.dll stdcall';
function CloseServiceHandle(hSCObject: THandle): Integer;
  external 'CloseServiceHandle@advapi32.dll stdcall';

procedure StopElevationServiceIfRunning();
var
  hScm, hSvc: THandle;
  Status: TServiceStatus;
  Tries: Integer;
begin
  hScm := OpenSCManagerW('', '', SC_MANAGER_CONNECT);
  if hScm = 0 then
    Exit;
  try
    hSvc := OpenServiceW(hScm, '502ClipService', SERVICE_STOP or SERVICE_QUERY_STATUS);
    if hSvc = 0 then
      Exit;
    try
      if (QueryServiceStatus(hSvc, Status) <> 0) and (Status.dwCurrentState <> SERVICE_STOPPED) then
      begin
        ControlService(hSvc, SERVICE_CONTROL_STOP, Status);
        for Tries := 0 to 39 do
        begin
          Sleep(200);
          if (QueryServiceStatus(hSvc, Status) <> 0) and (Status.dwCurrentState = SERVICE_STOPPED) then
            Break;
        end;
        Sleep(300);
      end;
    finally
      CloseServiceHandle(hSvc);
    end;
  finally
    CloseServiceHandle(hScm);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if IsAdminInstallMode then
    StopElevationServiceIfRunning();
end;

function HasDotNet48(): Boolean;
var
  ReleaseVer: Cardinal;
begin
  Result := False;
  if RegQueryDWordValue(HKLM, 'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', ReleaseVer) then
  begin
    // 528040 = .NET Framework 4.8 (pre-installed on Windows 10 1903+ and all Windows 11)
    Result := ReleaseVer >= 528040;
  end;
end;

function ExtractExeDirFromCommand(const Cmd: String): String;
var
  S, LowerS, ExePath: String;
  EndPos: Integer;
begin
  Result := '';
  S := Trim(Cmd);
  if S = '' then
    Exit;
  if S[1] = '"' then
  begin
    Delete(S, 1, 1);
    EndPos := Pos('"', S);
    if EndPos > 1 then
      ExePath := Copy(S, 1, EndPos - 1)
    else
      Exit;
  end
  else
  begin
    LowerS := Lowercase(S);
    EndPos := Pos('.exe', LowerS);
    if EndPos > 0 then
      ExePath := Copy(S, 1, EndPos + 3)
    else
    begin
      EndPos := Pos(' ', S);
      if EndPos > 0 then
        ExePath := Copy(S, 1, EndPos - 1)
      else
        ExePath := S;
    end;
  end;
  Result := ExtractFileDir(Trim(ExePath));
end;

function TryCandidateLegacyDir(const Dir: String; const TargetLocalDir: String): Boolean;
var
  CleanDir: String;
begin
  Result := False;
  CleanDir := RemoveBackslashUnlessRoot(Trim(Dir));
  if CleanDir = '' then
    Exit;
  if CompareText(CleanDir, TargetLocalDir) = 0 then
    Exit;
  if FileExists(AddBackslash(CleanDir) + '502clip.db') then
  begin
    CapturedLegacyDataDir := CleanDir;
    Result := True;
  end;
end;

procedure CaptureLegacyDataSourceDir();
var
  TargetLocalDir, Val: String;
begin
  CapturedLegacyDataDir := '';
  TargetLocalDir := RemoveBackslashUnlessRoot(ExpandConstant('{localappdata}\502Clip'));

  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7E8B1A92-4F55-4E6D-9B2C-502C119A0001}_is1', 'InstallLocation', Val) then
    if TryCandidateLegacyDir(Val, TargetLocalDir) then Exit;
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{7E8B1A92-4F55-4E6D-9B2C-502C119A0001}_is1', 'Inno Setup: App Path', Val) then
    if TryCandidateLegacyDir(Val, TargetLocalDir) then Exit;
  if RegQueryStringValue(HKCU, 'Software\Microsoft\Windows\CurrentVersion\Run', '502Clip', Val) then
    if TryCandidateLegacyDir(ExtractExeDirFromCommand(Val), TargetLocalDir) then Exit;
  if RegQueryStringValue(HKCU, 'Software\502Clip', 'LastDataDir', Val) then
    if TryCandidateLegacyDir(Val, TargetLocalDir) then Exit;
  TryCandidateLegacyDir(ExpandConstant('{localappdata}\Programs\502Clip'), TargetLocalDir);
end;

function NormalizeDirForPath(const Dir: String): String;
begin
  Result := RemoveBackslashUnlessRoot(Trim(Dir));
end;

procedure AddDirToPath(const Dir: String);
var
  RootKey: Integer;
  SubKey, OldPath, NewPath, CleanDir, Remaining, Part: String;
  SepPos: Integer;
begin
  CleanDir := NormalizeDirForPath(Dir);
  if CleanDir = '' then Exit;
  if IsAdminInstallMode then
  begin
    RootKey := HKLM;
    SubKey := 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment';
  end
  else
  begin
    RootKey := HKCU;
    SubKey := 'Environment';
  end;

  if not RegQueryStringValue(RootKey, SubKey, 'Path', OldPath) then
    OldPath := '';

  Remaining := OldPath;
  while Remaining <> '' do
  begin
    SepPos := Pos(';', Remaining);
    if SepPos > 0 then
    begin
      Part := Copy(Remaining, 1, SepPos - 1);
      Delete(Remaining, 1, SepPos);
    end
    else
    begin
      Part := Remaining;
      Remaining := '';
    end;
    if CompareText(NormalizeDirForPath(Part), CleanDir) = 0 then
      Exit;
  end;

  NewPath := Trim(OldPath);
  if NewPath = '' then
    NewPath := CleanDir
  else if Copy(NewPath, Length(NewPath), 1) = ';' then
    NewPath := NewPath + CleanDir
  else
    NewPath := NewPath + ';' + CleanDir;

  RegWriteExpandStringValue(RootKey, SubKey, 'Path', NewPath);
end;

procedure RemoveDirFromPath(const Dir: String);
var
  RootKey: Integer;
  SubKey, OldPath, NewPath, CleanDir, Remaining, Part, CleanPart: String;
  SepPos: Integer;
  Changed: Boolean;
begin
  CleanDir := NormalizeDirForPath(Dir);
  if CleanDir = '' then Exit;
  if IsAdminInstallMode then
  begin
    RootKey := HKLM;
    SubKey := 'SYSTEM\CurrentControlSet\Control\Session Manager\Environment';
  end
  else
  begin
    RootKey := HKCU;
    SubKey := 'Environment';
  end;

  if not RegQueryStringValue(RootKey, SubKey, 'Path', OldPath) then
    Exit;

  NewPath := '';
  Changed := False;
  Remaining := OldPath;
  while Remaining <> '' do
  begin
    SepPos := Pos(';', Remaining);
    if SepPos > 0 then
    begin
      Part := Copy(Remaining, 1, SepPos - 1);
      Delete(Remaining, 1, SepPos);
    end
    else
    begin
      Part := Remaining;
      Remaining := '';
    end;
    CleanPart := NormalizeDirForPath(Part);
    if CleanPart = '' then
      Continue;
    if CompareText(CleanPart, CleanDir) = 0 then
      Changed := True
    else if NewPath = '' then
      NewPath := Trim(Part)
    else
      NewPath := NewPath + ';' + Trim(Part);
  end;

  if Changed then
    RegWriteExpandStringValue(RootKey, SubKey, 'Path', NewPath);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
  begin
    if (CapturedLegacyDataDir <> '') and
       (not FileExists(ExpandConstant('{localappdata}\502Clip\502clip.db'))) then
    begin
      RegWriteStringValue(HKCU, 'Software\502Clip', 'LegacyDataSourceDir', CapturedLegacyDataDir);
      if IsAdminInstallMode then
        RegWriteStringValue(HKLM, 'Software\502Clip', 'LegacyDataSourceDir', CapturedLegacyDataDir);
    end;
    if WizardIsTaskSelected('addtopath') then
      AddDirToPath(ExpandConstant('{app}'));
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usPostUninstall then
    RemoveDirFromPath(ExpandConstant('{app}'));
end;

function InitializeSetup(): Boolean;
var
  ErrorCode: Integer;
begin
  Result := True;
  CaptureLegacyDataSourceDir();
  if not HasDotNet48() then
  begin
    if MsgBox('运行 502Clip 需要 Microsoft .NET Framework 4.8（Win10 1903+ / Win11 已内置）。是否立即打开官方下载页面？', mbConfirmation, MB_YESNO) = IDYES then
      ShellExec('open', 'https://dotnet.microsoft.com/download/dotnet-framework/net48', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
  end;
end;
