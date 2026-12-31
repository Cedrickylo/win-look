; WinLook installer (Inno Setup 6.6+). Build: installer\build.ps1
#define AppName "WinLook"
#ifndef AppVersion
  #error "AppVersion must be provided (run installer\build.ps1 or pass /DAppVersion=x.y.z to ISCC)."
#endif
#define AppExe "WinLook.exe"
#define WorkerExe "WinLook.Preview.exe"
#define SourceDir "..\publish\x64"

[Setup]
AppId={{7C1B6F52-3D2A-4E8B-9A41-5B0E6D3F8A21}
AppName={#AppName}
AppVersion={#AppVersion}
AppPublisher={#AppName}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
SetupIconFile=..\src\WinLook\Assets\WinLook.ico
OutputDir=..\dist
OutputBaseFilename=WinLook-Setup-{#AppVersion}-x64
Compression=lzma2/ultra64
SolidCompression=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.22000
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
; Dark wizard
WizardStyle=modern dark
CloseApplications=force
CloseApplicationsFilter=*.*
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked
Name: "startup"; Description: "Start {#AppName} when I sign in to Windows"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExe}"""; Flags: uninsdeletevalue; Tasks: startup

[Run]
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#AppExe}"; Flags: nowait skipifnotsilent; Check: IsAutoUpdate

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/F /T /IM {#WorkerExe}"; Flags: runhidden skipifdoesntexist; RunOnceId: "KillWinLookWorker"
Filename: "{sys}\taskkill.exe"; Parameters: "/F /T /IM {#AppExe}"; Flags: runhidden skipifdoesntexist; RunOnceId: "KillWinLook"

[Code]
function IsAutoUpdate(): Boolean;
begin
  Result := ExpandConstant('{param:AUTOUPDATE|0}') <> '0';
end;

procedure StopRunningWinLook();
var
  ResultCode: Integer;
begin
  { Try a graceful close first so WinLook removes its tray icon and releases hooks cleanly }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(250);
  { Force-terminate worker and host processes if still alive }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM {#WorkerExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /T /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(250);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningWinLook();
  Result := '';
end;
