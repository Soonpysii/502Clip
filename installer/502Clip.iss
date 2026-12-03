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
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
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
CloseApplicationsFilter=502Clip.exe
RestartApplications=no
AppMutex=Local\AgyClip_SingleInstance_Mutex_v1

[Languages]
Name: "chinesesimplified"; MessagesFile: "compiler:Default.isl"

[Messages]
SetupAppTitle=502Clip 安装程序
SetupWindowTitle=安装 — 502Clip {#MyAppVersion}
WelcomeLabel1=欢迎安装 [name]
WelcomeLabel2=本向导将在您的电脑上安装 [name/ver]。%n%n• 按软件自动切换剪贴板，支持点击直贴%n• 快速屏幕截图与选区缩放%n• 外部窗口拖入即置顶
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
Name: "autostart"; Description: "开机自动启动 502Clip(&A)"; GroupDescription: "快捷方式与启动选项:"; Flags: unchecked

[Files]
Source: "{#StagingDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\502Clip"; Filename: "{app}\502Clip.exe"
Name: "{autoprograms}\卸载 502Clip"; Filename: "{uninstallexe}"
Name: "{autodesktop}\502Clip"; Filename: "{app}\502Clip.exe"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "502Clip"; ValueData: """{app}\502Clip.exe"""; Flags: uninsdeletevalue; Tasks: autostart

[UninstallDelete]
Type: files; Name: "{app}\502clip-error.log"

[Run]
Filename: "{app}\502Clip.exe"; Description: "立即启动 502Clip"; Flags: nowait postinstall skipifsilent

[Code]
function HasDotNet10DesktopRuntime(): Boolean;
var
  Names: TArrayOfString;
  I: Integer;
  SubKey: String;
  FindRec: TFindRec;
begin
  Result := False;
  SubKey := 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App';
  if RegGetValueNames(HKLM, SubKey, Names) then
  begin
    for I := 0 to GetArrayLength(Names) - 1 do
    begin
      if Pos('10.', Names[I]) = 1 then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
  if DirExists(ExpandConstant('{pf64}\dotnet\shared\Microsoft.WindowsDesktop.App')) then
  begin
    if FindFirst(ExpandConstant('{pf64}\dotnet\shared\Microsoft.WindowsDesktop.App\10.*'), FindRec) then
    begin
      FindClose(FindRec);
      Result := True;
    end;
  end;
end;

function InitializeSetup(): Boolean;
var
  ErrorCode: Integer;
begin
  Result := True;
  if not HasDotNet10DesktopRuntime() then
  begin
    if MsgBox('运行 502Clip 需要 Microsoft .NET 10 Desktop Runtime (x64)。是否立即打开官方下载页面？', mbConfirmation, MB_YESNO) = IDYES then
      ShellExec('open', 'https://dotnet.microsoft.com/download/dotnet/10.0', '', '', SW_SHOWNORMAL, ewNoWait, ErrorCode);
  end;
end;
