; TouchCenter installer (Inno Setup 6)
; Per-user install (no admin), the user picks the folder, the uninstaller removes only what it put there.
; Build (from the repository root):
;   ISCC.exe /DMyArch=x64 installer\TouchCenter.iss
;   ISCC.exe /DMyArch=arm64 installer\TouchCenter.iss
; Without /DMyArch the script defaults to x64.

#ifndef MyArch
  #define MyArch "x64"
#endif
#if MyArch == "arm64"
  #define MyArchAllowed "arm64"
  #define MyPublishDir "..\publish\arm64"
#else
  #define MyArchAllowed "x64compatible"
  #define MyPublishDir "..\publish\x64"
#endif

#define MyAppName "触控中心"
#define MyAppVersion "0.5.0"
#define MyAppPublisher "TouchCenter"
#define MyAppExeName "TouchCenter.exe"

[Setup]
AppId={{B6E7D2C4-5F3A-4E8B-9C61-7A2D1F0E3B48}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\TouchCenter
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
; No admin: installs into the user's own profile, startup entry is per-user (same as the app's own switch).
PrivilegesRequired=lowest
OutputDir=..\dist
OutputBaseFilename=TouchCenterSetup-{#MyAppVersion}-{#MyArch}
SetupIconFile=..\Assets\app.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
; Close a running copy before overwriting its exe.
CloseApplications=yes
RestartApplications=no
ArchitecturesAllowed={#MyArchAllowed}
ArchitecturesInstallIn64BitMode={#MyArchAllowed}

[Languages]
; ChineseSimplified.isl is bundled next to this script (Inno Setup 6.5+ Chinese messages,
; from https://github.com/kira-96/Inno-Setup-Chinese-Simplified-Translation).
Name: "chinesesimplified"; MessagesFile: "Languages\ChineseSimplified.isl"

[Tasks]
Name: "autostart"; Description: "开机自启（登录后在托盘运行）"; GroupDescription: "附加任务："
Name: "desktopicon"; Description: "创建桌面快捷方式"; GroupDescription: "附加任务："; Flags: unchecked

[Files]
; Only this one file is ever installed, so only this one file is ever removed.
Source: "{#MyPublishDir}\{#MyAppExeName}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\卸载 {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Same Run-key value the app's own "开机自启" switch uses, so there is never a second entry.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "TouchCenter"; ValueData: """{app}\{#MyAppExeName}"" --tray"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "运行 {#MyAppName}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; Nothing extra: the folder is removed only if empty (Inno's default), user data is never touched by wildcards.

[Code]
// The user's settings live outside the install folder. Ask before deleting them, and delete exactly those
// two folders and nothing else (default answer: keep them).
function InitializeUninstall(): Boolean;
var
  settingsDir: String;
  logDir: String;
begin
  Result := True;
  // Unattended uninstall (/SILENT, /VERYSILENT): never block on a dialog, keep settings and logs.
  if UninstallSilent then exit;
  settingsDir := ExpandConstant('{userappdata}\TouchCenter');
  logDir := ExpandConstant('{localappdata}\TouchCenter');
  if (DirExists(settingsDir) or DirExists(logDir)) then
  begin
    if MsgBox('是否同时删除触控中心的设置和日志？' + #13#10 + #13#10 +
              '选“否”会保留你的按钮布局、快捷启动和其它设置。', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
    begin
      DelTree(settingsDir, True, True, True);
      DelTree(logDir, True, True, True);
    end;
  end;
end;
