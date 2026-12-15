; WakeGuard installer (Inno Setup 6).
; Built by the release workflow from the single-file self-contained executable, which it copies to
; Installer\Source\WakeGuard.exe before compiling. Installs to Program Files, adds a Start Menu
; shortcut and a Windows uninstaller, and supports silent in-app updates (/UPDATE=1 /UPDATEPID=<pid>).
#define AppName "WakeGuard"
#define AppExeName "WakeGuard.exe"
#define AppId "6E0B3F2A-8C1D-4B7E-9A55-2F4C7D9E1B63"
#define AppUrl "https://github.com/Daddysucc/WakeGuard"
#define AppVersion GetEnv("INSTALLER_APP_VERSION")
#if AppVersion == ""
  #define AppVersion "0.0.0"
#endif
; The version without any label (e.g. 1.0.1), as Windows shows it in the file's properties
#define AppVersionNumber GetEnv("INSTALLER_APP_VERSION_NUMBER")
; Architecture of the packaged app: x64 or arm64 (no restriction when not set)
#define AppArchitecture GetEnv("INSTALLER_APP_ARCHITECTURE")

[Setup]
#if AppArchitecture == "x64"
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#elif AppArchitecture == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#endif
AppId={{{#AppId}}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppName}
AppPublisherURL={#AppUrl}
AppSupportURL={#AppUrl}/issues
AppUpdatesURL={#AppUrl}/releases
VersionInfoProductName={#AppName}
VersionInfoProductTextVersion={#AppVersion}
#if AppVersionNumber != ""
VersionInfoVersion={#AppVersionNumber}
VersionInfoProductVersion={#AppVersionNumber}
#endif
; WakeGuard always runs elevated, so it installs for all users (and registers its launcher task, below)
PrivilegesRequired=admin
; Files can't be replaced while WakeGuard is running (the app's single-instance mutex)
AppMutex=Local\WakeGuard_SingleInstance_Mutex_v1
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
DisableWelcomePage=yes
DisableReadyPage=yes
WizardStyle=modern
SetupIconFile=..\src\WakeGuard.App\Assets\WakeGuard.ico
UninstallDisplayIcon={app}\{#AppExeName}
UninstallDisplayName={#AppName}
Compression=lzma2/max
SolidCompression=yes
OutputDir=bin
OutputBaseFilename=WakeGuard-Installer

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "startwithwindows"; Description: "Start {#AppName} with Windows"; GroupDescription: "Startup:"; Check: not IsExistingInstall
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
; Marks this copy as installed, so that the app updates itself with the installer
Source: ".installed"; DestDir: "{app}"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; DestName: "LICENSE.txt"; Flags: ignoreversion
Source: "Source\{#AppExeName}"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExeName}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExeName}"; Tasks: desktopicon

[Run]
; Registers the "WakeGuard Launcher" task (highest privileges, this user), so that opening WakeGuard starts it
; elevated without a UAC prompt. Runs elevated, as part of the installation.
Filename: "{app}\{#AppExeName}"; Parameters: "--register-launcher"; Flags: runhidden waituntilterminated; StatusMsg: "Registering WakeGuard to start with administrator rights..."
; Fresh installs enable "Start WakeGuard with Windows" by default; upgrades refresh the path only if still enabled.
Filename: "{app}\{#AppExeName}"; Parameters: "--install-startup-task"; Tasks: startwithwindows; Check: not IsExistingInstall; Flags: runhidden waituntilterminated; StatusMsg: "Configuring WakeGuard to start with Windows..."
Filename: "{app}\{#AppExeName}"; Parameters: "--install-startup-task --if-exists"; Check: IsExistingInstall; Flags: runhidden waituntilterminated; StatusMsg: "Refreshing WakeGuard startup task..."
Filename: "{app}\{#AppExeName}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent
; When the app updates itself (installing silently), it's started again afterwards in the tray
Filename: "{app}\{#AppExeName}"; Parameters: "--tray"; Flags: nowait; Check: IsUpdating

[UninstallRun]
; Puts back any temporary system changes Heuristic made (request overrides, disarmed wake devices), even if the
; app was killed instead of closed. Runs before the files are removed.
Filename: "{app}\{#AppExeName}"; Parameters: "--revert-temporary-mitigations"; Flags: runhidden waituntilterminated; RunOnceId: "RevertTemporaryMitigations"
; Removes the "Start with Windows" logon task that WakeGuard registers in Task Scheduler
Filename: "{app}\{#AppExeName}"; Parameters: "--uninstall-startup-task"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveStartupTask"
; Removes the "WakeGuard Launcher" task that starts WakeGuard elevated without a UAC prompt
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /TN ""WakeGuard Launcher"" /F"; Flags: runhidden waituntilterminated; RunOnceId: "RemoveLauncherTask"

[UninstallDelete]
; Leftovers from in-place updates (settings and history in %ProgramData%\WakeGuard are kept)
Type: files; Name: "{app}\*.old"
Type: files; Name: "{app}\*.new"

[Code]
const
  // Access right needed to wait for a process to exit
  ProcessSynchronizeAccess = $00100000;

var
  // Set once the installation has finished, so that a failed update can start the app again
  IsInstalled: Boolean;
  // Set at InitializeSetup so fresh-install vs. upgrade checks stay stable across ssInstall
  WasAlreadyInstalled: Boolean;

function OpenProcess(DesiredAccess: DWORD; InheritHandle: BOOL; ProcessId: DWORD): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: DWORD): DWORD;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

// Whether the app started this installer to update itself (see UpdateHandoff in the app)
function IsUpdating(): Boolean;
begin
  Result := ExpandConstant('{param:UPDATE|0}') = '1';
end;

function DetectExistingInstall(): Boolean;
var
  UninstallKey: String;
begin
  if IsUpdating() then
  begin
    Result := True;
    Exit;
  end;

  UninstallKey := 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{' + '{#AppId}' + '}_is1';
  Result := RegKeyExists(HKLM, UninstallKey) or RegKeyExists(HKCU, UninstallKey);
end;

function IsExistingInstall(): Boolean;
begin
  Result := WasAlreadyInstalled;
end;

// Waits for the app that started this update to close, so that its files can be replaced
procedure WaitForUpdatingAppToExit();
var
  ProcessId: Integer;
  Handle: THandle;
begin
  ProcessId := StrToIntDef(ExpandConstant('{param:UPDATEPID|0}'), 0);
  if ProcessId <= 0 then
    Exit;

  Handle := OpenProcess(ProcessSynchronizeAccess, False, ProcessId);
  if Handle = 0 then
    Exit;

  try
    WaitForSingleObject(Handle, 60000);
  finally
    CloseHandle(Handle);
  end;
end;

function InitializeSetup(): Boolean;
begin
  WasAlreadyInstalled := DetectExistingInstall();

  if IsUpdating() then
    WaitForUpdatingAppToExit();

  Result := True;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssPostInstall then
    IsInstalled := True;
end;

// If an update didn't install (e.g. it failed, or was cancelled), the app closed for nothing,
// so the version that's still installed is started again
procedure DeinitializeSetup();
var
  ExecutablePath: String;
  ResultCode: Integer;
begin
  if not IsUpdating() or IsInstalled then
    Exit;

  try
    ExecutablePath := ExpandConstant('{app}\{#AppExeName}');
    if FileExists(ExecutablePath) then
      Exec(ExecutablePath, '', '', SW_SHOWNORMAL, ewNoWait, ResultCode);
  except
    // Setup ended before the installation folder was known
    Log('Could not start the app again: ' + GetExceptionMessage());
  end;
end;
