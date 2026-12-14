; remoteflash Inno Setup installer script.
; Packages build/win-release/stage, the clean layout assembled by
; tools/installer/build_installer.ps1 from the published Avalonia client
; (build/win-release/app) plus the service binary.
;
; Usage:
;   ISCC.exe /DBuildHash=<shortsha> [/DAppVersion=x.y.z] [/O<outdir>] remoteflash.iss
;
; CI drives these defines through tools/installer/build_installer.ps1.

#define AppName "remoteflash"
#ifndef AppVersion
  #define AppVersion "0.8.1"
#endif
#ifndef BuildHash
  #define BuildHash "local"
#endif
#ifndef BinDir
  #define BinDir SourcePath + "..\..\build\win-release\stage"
#endif

[Setup]
; Random but fixed AppId - never change it or upgrades stop detecting prior installs.
AppId={{91A6EDD5-3585-435F-A51C-D76504FC63FD}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
VersionInfoVersion={#AppVersion}.0
VersionInfoDescription={#AppName} build {#BuildHash}
AppPublisher=remoteflash
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
OutputBaseFilename=remoteflash-{#AppVersion}-setup
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
UninstallDisplayIcon={app}\remoteflash.exe
SetupIconFile=..\..\avalonia\src\RemoteFlash.App\Assets\appicon.ico
CloseApplications=yes
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
; The service is what makes pre-login, lock-screen and UAC control work. It
; needs a machine-wide (elevated) install, so it is only offered there.
Name: "installservice"; Description: "Install the background service (remote control at logon, lock screen and UAC prompts)"; Flags: unchecked; Check: IsAdminInstallMode

[Files]
; The stage directory is assembled from the published client and the service
; binary, so it contains only files that ship. Keep the exclusions limited to
; build metadata; test binaries, relay servers and old Qt files never reach it.
Source: "{#BinDir}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion; \
  Excludes: "*.txt,*.log,*.err,*.out,vc_redist.x64.exe,*.ilk,*.pdb,*.old"
#if FileExists(BinDir + "\vc_redist.x64.exe")
Source: "{#BinDir}\vc_redist.x64.exe"; DestDir: "{tmp}"; Flags: deleteafterinstall
#endif

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\remoteflash.exe"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\remoteflash.exe"; Tasks: desktopicon

[Run]
#if FileExists(BinDir + "\vc_redist.x64.exe")
; MSVC runtime is not bundled as loose DLLs; the native host/ffi still need it.
; vc_redist is idempotent: /install on a present runtime is a fast no-op repair.
Filename: "{tmp}\vc_redist.x64.exe"; Parameters: "/install /quiet /norestart"; StatusMsg: "Installing Visual C++ runtime..."; Flags: waituntilterminated
#endif
; Must run before the service is started: the service launches the host as
; SYSTEM with state in %ProgramData%, and preserves the installing user's
; device id / identity key / temporary password if they exist.
Filename: "{app}\remoteflash_service.exe"; Parameters: "--install"; StatusMsg: "Installing remoteflash service..."; Flags: runhidden waituntilterminated; Tasks: installservice
Filename: "{app}\remoteflash.exe"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
; Removes the service before the files disappear. The state directory stays:
; it holds the device identity and the password across reinstalls.
Filename: "{app}\remoteflash_service.exe"; Parameters: "--uninstall"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveRemoteFlashService"

[Code]
const
  SYNCHRONIZE = $00100000;
  EVENT_MODIFY_STATE = $0002;
  // Named objects owned by the running client (RemoteFlash.Desktop/SingleInstance.cs).
  ClientMutexName = 'Local\remoteflash-avalonia';
  ClientQuitEventPrefix = 'Local\remoteflash-avalonia-quit-';

function RfOpenEvent(DesiredAccess: DWORD; InheritHandle: BOOL; Name: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall uninstallonly';
function RfOpenMutex(DesiredAccess: DWORD; InheritHandle: BOOL; Name: String): THandle;
  external 'OpenMutexW@kernel32.dll stdcall uninstallonly';
function RfSetEvent(Event: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall uninstallonly';
function RfCloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall uninstallonly';

function ClientRunning(): Boolean;
var
  Mutex: THandle;
begin
  Mutex := RfOpenMutex(SYNCHRONIZE, False, ClientMutexName);
  Result := Mutex <> 0;
  if Result then
    RfCloseHandle(Mutex);
end;

// Asks this user's client started from {app} to exit the same way the tray's
// Quit does, so the share and sessions shut down before files are removed. The
// uninstaller has no Restart Manager support (Setup uses CloseApplications).
// The event is named after the client's exe path, so a portable copy running
// from another directory is not touched.
procedure CloseInstalledClient();
var
  QuitEvent: THandle;
  Waited: Integer;
begin
  QuitEvent := RfOpenEvent(EVENT_MODIFY_STATE, False, ClientQuitEventPrefix +
    GetSHA256OfUnicodeString(Lowercase(ExpandConstant('{app}\remoteflash.exe'))));
  if QuitEvent = 0 then
    Exit;
  RfSetEvent(QuitEvent);
  RfCloseHandle(QuitEvent);
  Waited := 0;
  while ClientRunning() and (Waited < 10000) do
  begin
    Sleep(200);
    Waited := Waited + 200;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
    CloseInstalledClient();
end;

procedure StopServiceBeforeInstall();
var
  ResultCode: Integer;
begin
  // An upgrade must be able to replace the service binary and its running host;
  // the installer re-registers and restarts the service afterwards.
  if FileExists(ExpandConstant('{app}\remoteflash_service.exe')) then
    Exec(ExpandConstant('{app}\remoteflash_service.exe'), '--uninstall', '', SW_HIDE,
         ewWaitUntilTerminated, ResultCode);
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssInstall then
    StopServiceBeforeInstall();
end;
