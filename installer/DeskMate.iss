; DeskMate 安装包脚本（Inno Setup 6.3+）
;
; 打包流程见同目录 build-installer.ps1：先 dotnet publish 到 artifacts\publish，
; 再用本脚本把那份产物压成单个安装程序。
;
; 安装到当前用户目录（不触发 UAC）：DeskMate 只需要写 HKCU 的启动项和
; %APPDATA%\DeskMate 的数据目录，不需要管理员权限。

#define AppName "DeskMate"
#define AppVersion "1.0.0"
#define AppExe "DeskMate.exe"
#define AppPublisher "DeskMate"
#define AppUrl "https://github.com/luruicheng891/Deskmate"

[Setup]
; AppId 一旦发布就不要改：升级与卸载都靠它认人。
AppId={{8E2F4C51-3A7D-4C2B-9E6F-1D5A7B3C9E20}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}
AppUpdatesURL={#AppUrl}
DefaultDirName={localappdata}\Programs\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir=..\artifacts\installer
OutputBaseFilename=DeskMate-Setup-{#AppVersion}
SetupIconFile=..\src\DeskMate.App\Resources\Icons\DeskMate.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName} 桌面管家
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
; 安装结束不自动重启系统：本程序不替换任何被占用的系统文件。
CloseApplications=no
RestartApplications=no
VersionInfoVersion=1.0.0.0
VersionInfoCompany={#AppPublisher}
VersionInfoDescription={#AppName} 安装程序
VersionInfoProductName={#AppName}

[Languages]
Name: "chinesesimplified"; MessagesFile: "lang\ChineseSimplified.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; 单文件自包含发布：DeskMate.exe + 5 个 WPF 原生 dll。符号文件不带。
Source: "..\artifacts\publish\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "*.pdb,*.xml"

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{group}\卸载 {#AppName}"; Filename: "{uninstallexe}"
Name: "{userdesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
; 开机自启只写 HKCU\...\Run 下的 DeskMate 一个值；卸载时把它一起删掉，
; 否则卸载后每次开机都会有人试图拉起一个不存在的 exe。
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "DeskMate"; Flags: uninsdeletevalue

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[Code]
{ ------------------------------------------------------------------
  「保留右侧托盘」模式会把系统任务栏裁成只剩托盘那一段（SetWindowRgn）。
  正常退出由程序自己还原；但如果进程被杀、或卸载时程序还开着，
  任务栏会一直缺一块。装/卸之前在这里兜底还原一次，避免把用户的
  系统界面弄坏。
  ------------------------------------------------------------------ }
function FindWindowW(lpClassName, lpWindowName: string): THandle;
  external 'FindWindowW@user32.dll stdcall';
function SetWindowRgn(hWnd: THandle; hRgn: THandle; bRedraw: Boolean): Integer;
  external 'SetWindowRgn@user32.dll stdcall';
function ShowWindow(hWnd: THandle; nCmdShow: Integer): Boolean;
  external 'ShowWindow@user32.dll stdcall';
function DwmSetWindowAttribute(hwnd: THandle; dwAttribute: DWORD; var pvAttribute: Integer; cbAttribute: DWORD): HRESULT;
  external 'DwmSetWindowAttribute@dwmapi.dll stdcall';

const
  DWMWA_CLOAK = 13;

procedure RestoreNativeTaskbar();
var
  Taskbar: THandle;
  Uncloak: Integer;
begin
  Taskbar := FindWindowW('Shell_TrayWnd', '');
  if Taskbar <> 0 then
  begin
    { 区域传 0 = 恢复完整窗口矩形；取消 DWM 隐身并确保窗口处于显示状态。 }
    SetWindowRgn(Taskbar, 0, True);
    Uncloak := 0;
    DwmSetWindowAttribute(Taskbar, DWMWA_CLOAK, Uncloak, SizeOf(Uncloak));
    ShowWindow(Taskbar, SW_SHOW);
  end;
end;

function IsDeskMateRunning(): Boolean;
begin
  Result := CheckForMutexes('DeskMate.SingleInstance.v1');
end;

procedure StopRunningDeskMate();
var
  ResultCode: Integer;
begin
  { 先结束主程序，让看门狗（若在运行）把原始自动隐藏状态还原，再兜底清理看门狗。 }
  Exec(ExpandConstant('{cmd}'), '/c taskkill /IM {#AppExe} /F /T', '',
       SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(350);
  Exec(ExpandConstant('{cmd}'), '/c taskkill /IM DeskMateGuard.exe /F /T', '',
       SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  if IsDeskMateRunning() then
  begin
    if not WizardSilent then
    begin
      if MsgBox('检测到 DeskMate 正在运行，安装前会先退出它（安装完成后可自动重新启动）。继续吗？',
                mbConfirmation, MB_YESNO) = IDNO then
      begin
        Result := '安装已取消：请先从托盘菜单退出 DeskMate 再重新安装。';
        Exit;
      end;
    end;

    StopRunningDeskMate();
    RestoreNativeTaskbar();
  end;

  Result := '';
end;

function InitializeUninstall(): Boolean;
begin
  if IsDeskMateRunning() then
  begin
    if not UninstallSilent then
    begin
      if MsgBox('卸载前会先退出正在运行的 DeskMate，并还原系统任务栏。继续吗？',
                mbConfirmation, MB_YESNO) = IDNO then
      begin
        Result := False;
        Exit;
      end;
    end;

    StopRunningDeskMate();
  end;

  RestoreNativeTaskbar();
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if CurUninstallStep = usPostUninstall then
  begin
    DataDir := ExpandConstant('{userappdata}\DeskMate');
    if DirExists(DataDir) and (not UninstallSilent) then
    begin
      if MsgBox('是否同时删除个人配置、便签内容与日志文件？' + #13#10 +
                '目录：' + DataDir + #13#10#13#10 +
                '选「否」将保留个人数据，方便以后重新安装时继续使用。',
                mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
