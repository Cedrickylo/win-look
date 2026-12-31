; WinLook installer (Inno Setup 6.6+). Build: installer\build.ps1
#define AppName "WinLook"
#ifndef AppVersion
  #error "AppVersion must be provided (run installer\build.ps1 or pass /DAppVersion=x.y.z to ISCC)."
#endif
#define AppExe "WinLook.exe"
#define WorkerExe "WinLook.Preview.exe"
#define SourceDir "..\publish\x64"
#ifdef OfflineBundle
  #ifndef PrereqDir
    #define PrereqDir "prereqs\x64"
  #endif
  #define InstallerFilename "WinLook-Setup-Offline-" + AppVersion + "-x64"
#else
  #define InstallerFilename "WinLook-Setup-" + AppVersion + "-x64"
#endif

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
OutputBaseFilename={#InstallerFilename}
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

[InstallDelete]
; Clean up stale binaries/resources from older self-contained releases so framework-dependent WinUI loads cleanly.
Type: files; Name: "{app}\WinLook.pri"
Type: files; Name: "{app}\Microsoft.ui.xaml.dll"
Type: files; Name: "{app}\Microsoft.UI.Xaml.Controls.dll"
Type: files; Name: "{app}\Microsoft.UI.Xaml.Controls.pri"
Type: files; Name: "{app}\Microsoft.UI.Xaml.Internal.dll"
Type: files; Name: "{app}\Microsoft.UI.Xaml.Phone.dll"
Type: files; Name: "{app}\Microsoft.ui.xaml.resources.19h1.dll"
Type: files; Name: "{app}\Microsoft.ui.xaml.resources.common.dll"
Type: files; Name: "{app}\Microsoft.WindowsAppRuntime.dll"
Type: files; Name: "{app}\Microsoft.WindowsAppRuntime.pri"
Type: files; Name: "{app}\Microsoft.UI.pri"
Type: files; Name: "{app}\Microsoft.UI.dll"
Type: files; Name: "{app}\Microsoft.UI.Input.dll"
Type: files; Name: "{app}\Microsoft.UI.Windowing.dll"
Type: files; Name: "{app}\Microsoft.UI.Windowing.Core.dll"
Type: files; Name: "{app}\Microsoft.UI.Composition.OSSupport.dll"
Type: files; Name: "{app}\Microsoft.UI.Designer.dll"
Type: files; Name: "{app}\DWriteCore.dll"
Type: files; Name: "{app}\dcompi.dll"
Type: files; Name: "{app}\dwmcorei.dll"
Type: files; Name: "{app}\DwmSceneI.dll"
Type: files; Name: "{app}\WinUIEdit.dll"
Type: files; Name: "{app}\CoreMessagingXP.dll"
Type: files; Name: "{app}\wuceffectsi.dll"
Type: files; Name: "{app}\marshal.dll"
Type: files; Name: "{app}\MRM.dll"
Type: files; Name: "{app}\pdfium.dll"
Type: files; Name: "{app}\Docnet.Core.dll"
Type: files; Name: "{app}\Magick.Native-Q8-x64.dll"
Type: files; Name: "{app}\Magick.NET-Q8-x64.dll"
Type: files; Name: "{app}\Magick.NET.Core.dll"
Type: files; Name: "{app}\WebView2Loader.dll"
Type: files; Name: "{app}\Microsoft.Web.WebView2.Core.dll"
Type: files; Name: "{app}\Microsoft.Web.WebView2.Core.Projection.dll"
Type: files; Name: "{app}\RestartAgent.exe"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
#ifdef OfflineBundle
Source: "{#PrereqDir}\dotnet-runtime-11-win-x64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall nocompression; Check: NeedsDotNet11
Source: "{#PrereqDir}\windowsappruntimeinstall-x64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall nocompression; Check: NeedsWinAppRuntime2
#endif

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\{#AppExe}"""; Flags: uninsdeletevalue; Tasks: startup

[Run]
#ifdef OfflineBundle
Filename: "{tmp}\dotnet-runtime-11-win-x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Installing Microsoft .NET 11 Runtime (offline)..."; Flags: shellexec waituntilterminated; Check: NeedsDotNet11
Filename: "{tmp}\windowsappruntimeinstall-x64.exe"; Parameters: "--quiet"; StatusMsg: "Installing Windows App Runtime 2.7 (offline)..."; Flags: shellexec waituntilterminated; Check: NeedsWinAppRuntime2
#else
Filename: "winget.exe"; Parameters: "install --id Microsoft.DotNet.Runtime.11 --exact --silent --accept-package-agreements --accept-source-agreements"; StatusMsg: "Installing Microsoft .NET 11 Runtime via winget..."; Flags: runhidden waituntilterminated skipifdoesntexist; Check: NeedsDotNet11
Filename: "winget.exe"; Parameters: "install --id Microsoft.WindowsAppRuntime.2 --exact --silent --accept-package-agreements --accept-source-agreements"; StatusMsg: "Installing Windows App Runtime 2.7 via winget..."; Flags: runhidden waituntilterminated skipifdoesntexist; Check: NeedsWinAppRuntime2
#endif
Filename: "{app}\{#AppExe}"; Description: "Launch {#AppName}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\{#AppExe}"; Flags: nowait skipifnotsilent; Check: IsAutoUpdate

[UninstallRun]
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM {#WorkerExe}"; Flags: runhidden skipifdoesntexist; RunOnceId: "KillWinLookWorker"
Filename: "{sys}\taskkill.exe"; Parameters: "/F /IM {#AppExe}"; Flags: runhidden skipifdoesntexist; RunOnceId: "KillWinLook"

[Code]
function IsAutoUpdate(): Boolean;
begin
  Result := ExpandConstant('{param:AUTOUPDATE|0}') <> '0';
end;

function HasDotNet11Runtime(): Boolean;
var
  FindRec: TFindRec;
  SharedDir: String;
  ValueNames: TArrayOfString;
  I: Integer;
begin
  Result := False;

  SharedDir := ExpandConstant('{commonpf64}\dotnet\shared\Microsoft.NETCore.App\11.*');
  if FindFirst(SharedDir, FindRec) then
  begin
    try
      repeat
        if (FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY) <> 0 then
        begin
          Result := True;
          Exit;
        end;
      until not FindNext(FindRec);
    finally
      FindClose(FindRec);
    end;
  end;

  if RegGetValueNames(HKLM64, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.NETCore.App', ValueNames) then
  begin
    for I := 0 to GetArrayLength(ValueNames) - 1 do
    begin
      if Pos('11.', ValueNames[I]) = 1 then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;

  if RegGetValueNames(HKLM32, 'SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.NETCore.App', ValueNames) then
  begin
    for I := 0 to GetArrayLength(ValueNames) - 1 do
    begin
      if Pos('11.', ValueNames[I]) = 1 then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
end;

function IsWinAppRuntime27OrNewerKey(const KeyName: String): Boolean;
var
  LowerName: String;
  Rest, VerPart, Part: String;
  UnderscorePos, DotPos: Integer;
  Major, Minor, Build: Integer;
begin
  Result := False;
  LowerName := Lowercase(KeyName);

  if (Pos('microsoft.windowsappruntime.2_', LowerName) <> 1) or (Pos('_x64_', LowerName) = 0) then
    Exit;

  Rest := Copy(LowerName, Length('microsoft.windowsappruntime.2_') + 1, MaxInt);
  UnderscorePos := Pos('_', Rest);
  if UnderscorePos <= 1 then
    Exit;

  VerPart := Copy(Rest, 1, UnderscorePos - 1);

  DotPos := Pos('.', VerPart);
  if DotPos <= 1 then Exit;
  Part := Copy(VerPart, 1, DotPos - 1);
  Major := StrToIntDef(Part, 0);
  VerPart := Copy(VerPart, DotPos + 1, MaxInt);

  DotPos := Pos('.', VerPart);
  if DotPos <= 1 then Exit;
  Part := Copy(VerPart, 1, DotPos - 1);
  Minor := StrToIntDef(Part, 0);
  VerPart := Copy(VerPart, DotPos + 1, MaxInt);

  DotPos := Pos('.', VerPart);
  if DotPos > 1 then
    Part := Copy(VerPart, 1, DotPos - 1)
  else
    Part := VerPart;
  Build := StrToIntDef(Part, 0);

  Result := (Major > 2) or ((Major = 2) and (Minor > 7)) or ((Major = 2) and (Minor = 7) and (Build >= 2));
end;

function HasWinAppRuntime2(): Boolean;
var
  Subkeys: TArrayOfString;
  I: Integer;
begin
  Result := False;

  if RegGetSubkeyNames(HKCU, 'Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages', Subkeys) then
  begin
    for I := 0 to GetArrayLength(Subkeys) - 1 do
    begin
      if IsWinAppRuntime27OrNewerKey(Subkeys[I]) then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;

  if RegGetSubkeyNames(HKLM64, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Appx\AppxAllUserStore\Applications', Subkeys) then
  begin
    for I := 0 to GetArrayLength(Subkeys) - 1 do
    begin
      if IsWinAppRuntime27OrNewerKey(Subkeys[I]) then
      begin
        Result := True;
        Exit;
      end;
    end;
  end;
end;

function NeedsDotNet11(): Boolean;
begin
  Result := (not IsAutoUpdate()) and (not HasDotNet11Runtime());
end;

function NeedsWinAppRuntime2(): Boolean;
begin
  Result := (not IsAutoUpdate()) and (not HasWinAppRuntime2());
end;

procedure StopRunningWinLook();
var
  ResultCode: Integer;
begin
  { Try a graceful close first so WinLook removes its tray icon and releases hooks cleanly }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(400);
  { Force-terminate worker and host processes if still alive.
    IMPORTANT: Never pass /T for WinLook.exe — during in-app auto-updates, this installer
    is a child process of WinLook.exe, so /T would terminate the installer itself! }
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#WorkerExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExe}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(300);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  StopRunningWinLook();
  Result := '';
end;
