#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif
#ifndef SourceDir
  #define SourceDir "..\dist\release\staging"
#endif
#ifndef OutputDir
  #define OutputDir "..\dist\release"
#endif
#ifndef OutputBaseFilename
  #define OutputBaseFilename "yuSnip-Setup"
#endif

#define AppName "yuSnip"
#define AppExeName "yuSnip.exe"
#define AppPublisher "yuSnip"

[Setup]
AppId={{9A3E5B4C-7D1F-4C2E-8B6A-3E5F9C1D2A7B}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
VersionInfoVersion={#AppVersion}.0
VersionInfoProductName={#AppName}
DefaultDirName={localappdata}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableDirPage=no
UsePreviousAppDir=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=commandline dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename={#OutputBaseFilename}
SetupIconFile=..\src\ScreenCaptureTool\Assets\Black.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
WizardStyle=modern
Compression=lzma2/normal
SolidCompression=yes
CloseApplications=force
CloseApplicationsFilter=*.exe,*.dll
ChangesEnvironment=yes

[Messages]
SetupWindowTitle=安装 %1
UninstallAppTitle=卸载 %1
UninstallAppFullTitle=卸载 %1
ButtonNext=下一步(&N) >
ButtonBack=< 上一步(&B)
ButtonCancel=取消
ButtonInstall=立即安装(&I)
ButtonFinish=完成(&F)
ButtonBrowse=浏览(&R)...
ButtonYes=是(&Y)
ButtonNo=否(&N)
ButtonOK=确定
WelcomeLabel1=欢迎使用 [name] 安装向导
WelcomeLabel2=本程序将在您的电脑上安装 [name/ver]。%n%n默认安装到当前用户目录，无需管理员权限；您也可以在下一步自定义安装路径。
WizardSelectDir=选择安装位置
SelectDirDesc=[name] 将安装在以下文件夹中。
SelectDirLabel3=安装程序将把 [name] 安装在以下文件夹中。
SelectDirBrowseLabel=如要继续，请点击“下一步”。如需选择其他盘符或文件夹，请点击“浏览”。
DiskSpaceMBLabel=至少需要 [mb] MB 的可用磁盘空间。
WizardSelectTasks=选择附加任务
SelectTasksDesc=您希望安装程序执行哪些附加任务？
SelectTasksLabel2=选择安装 [name] 时要执行的附加任务，然后点击“下一步”。
WizardReady=准备安装
ReadyLabel1=安装程序已准备好在您的电脑上安装 [name]。
ReadyLabel2a=点击“立即安装”继续安装，或点击“上一步”更改设置。
WizardInstalling=正在安装
InstallingLabel=请稍候，正在安装 [name]...
FinishedHeadingLabel=[name] 安装完成
FinishedLabel=安装程序已在您的电脑上完成 [name] 的安装。
FinishedLabelNoIcons=安装程序已在您的电脑上完成 [name] 的安装。
ClickFinish=点击“完成”退出安装向导。
ConfirmUninstall=确定要彻底卸载 %1 吗？
UninstalledAll=%1 已成功卸载。

[CustomMessages]
TaskDesktopIcon=创建桌面快捷方式
TaskAutostart=开机自动启动 yuSnip
TaskAddPath=将安装目录添加到用户环境变量 PATH（支持命令行直接调用 yuSnip）
RunAfterInstall=立即启动 yuSnip
GroupShortcuts=快捷方式：
GroupIntegration=系统集成：
RemoveUserDataPrompt=是否同时删除您的个人配置、历史记录和已下载的离线模型？%n%n%1%n%n选择“否”将保留这些数据，便于日后重新安装时继续使用。

[Tasks]
Name: "desktopicon"; Description: "{cm:TaskDesktopIcon}"; GroupDescription: "{cm:GroupShortcuts}"
Name: "autostart"; Description: "{cm:TaskAutostart}"; GroupDescription: "{cm:GroupIntegration}"; Flags: unchecked
Name: "addpath"; Description: "{cm:TaskAddPath}"; GroupDescription: "{cm:GroupIntegration}"

[Files]
Source: "{#SourceDir}\{#AppExeName}"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceDir}\app\*"; DestDir: "{app}\app"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\{#AppName}"; ValueType: string; ValueName: "InstallDir"; ValueData: "{app}"; Flags: uninsdeletekey
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExeName}"""; Tasks: autostart; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExeName}"; Description: "{cm:RunAfterInstall}"; WorkingDir: "{app}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#AppExeName}"; WorkingDir: "{app}"; Flags: nowait skipifnotsilent; Check: ShouldRelaunchSilent

[Code]
const
  EnvKey = 'Environment';

function ShouldRelaunchSilent: Boolean;
var
  i: Integer;
begin
  Result := False;
  for i := 1 to ParamCount do
  begin
    if CompareText(ParamStr(i), '/RELAUNCH') = 0 then
    begin
      Result := True;
      Exit;
    end;
  end;
end;

function NormalizeDir(const Dir: String): String;
begin
  Result := RemoveBackslashUnlessRoot(Trim(Dir));
end;

procedure AddToUserPath(const Dir: String);
var
  OrigPath, Target, CheckOrig, CheckTarget: String;
begin
  Target := NormalizeDir(Dir);
  if Target = '' then Exit;
  if not RegQueryStringValue(HKEY_CURRENT_USER, EnvKey, 'Path', OrigPath) then
    OrigPath := '';
  CheckOrig := ';' + Uppercase(OrigPath) + ';';
  CheckTarget := ';' + Uppercase(Target) + ';';
  if Pos(CheckTarget, CheckOrig) > 0 then Exit;
  if OrigPath = '' then
    OrigPath := Target
  else if Copy(OrigPath, Length(OrigPath), 1) = ';' then
    OrigPath := OrigPath + Target
  else
    OrigPath := OrigPath + ';' + Target;
  RegWriteExpandStringValue(HKEY_CURRENT_USER, EnvKey, 'Path', OrigPath);
end;

procedure RemoveFromUserPath(const Dir: String);
var
  OrigPath, Target, Remaining, Segment, NewPath: String;
  P: Integer;
  Changed: Boolean;
begin
  Target := Uppercase(NormalizeDir(Dir));
  if Target = '' then Exit;
  if not RegQueryStringValue(HKEY_CURRENT_USER, EnvKey, 'Path', OrigPath) then Exit;
  Remaining := OrigPath;
  NewPath := '';
  Changed := False;
  while Remaining <> '' do
  begin
    P := Pos(';', Remaining);
    if P > 0 then
    begin
      Segment := Copy(Remaining, 1, P - 1);
      Remaining := Copy(Remaining, P + 1, Length(Remaining) - P);
    end
    else
    begin
      Segment := Remaining;
      Remaining := '';
    end;
    if Uppercase(NormalizeDir(Segment)) = Target then
    begin
      Changed := True;
    end
    else if Segment <> '' then
    begin
      if NewPath <> '' then NewPath := NewPath + ';';
      NewPath := NewPath + Segment;
    end;
  end;
  if Changed then
    RegWriteExpandStringValue(HKEY_CURRENT_USER, EnvKey, 'Path', NewPath);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  ResultCode: Integer;
begin
  Result := '';
  if Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM yuSnip.Core.exe', '', SW_HIDE, ewWaitUntilTerminated, ResultCode) then
  begin
    if ResultCode = 0 then
      Sleep(400);
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if (CurStep = ssInstall) and ShouldRelaunchSilent then
    Sleep(800);
  if (CurStep = ssPostInstall) and WizardIsTaskSelected('addpath') then
    AddToUserPath(ExpandConstant('{app}'));
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: String;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    RemoveFromUserPath(ExpandConstant('{app}'));
    if not UninstallSilent then
    begin
      DataDir := ExpandConstant('{userappdata}\{#AppName}');
      if DirExists(DataDir) then
      begin
        if MsgBox(FmtMessage(CustomMessage('RemoveUserDataPrompt'), [DataDir]),
                  mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
        begin
          DelTree(DataDir, True, True, True);
        end;
      end;
    end;
  end;
end;
