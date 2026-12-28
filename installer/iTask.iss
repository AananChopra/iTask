; iTask installer (Inno Setup 6). Build with installer\build.ps1, which publishes the app and
; passes AppVersion, Arch (x64 / arm64) and PublishDir.

#ifndef AppVersion
  #define AppVersion "0.0.0"
#endif
#ifndef Arch
  #define Arch "x64"
#endif
#ifndef PublishDir
  #error PublishDir must point at a self-contained publish of iTask (see build.ps1)
#endif

[Setup]
AppId={{8C4B0E6A-3F1D-4B7E-9A52-1D6E2F7C9B31}
AppName=iTask
AppVersion={#AppVersion}
AppVerName=iTask {#AppVersion}
VersionInfoVersion={#AppVersion}
VersionInfoProductName=iTask
AppPublisher=Aanan Chopra
AppPublisherURL=https://github.com/AananChopra/iTask
AppSupportURL=https://github.com/AananChopra/iTask
; Per-user install: no admin prompt, and iTask runs as the user anyway.
PrivilegesRequired=lowest
DefaultDirName={localappdata}\Programs\iTask
DisableDirPage=yes
DisableProgramGroupPage=yes
DefaultGroupName=iTask
UninstallDisplayName=iTask
UninstallDisplayIcon={app}\iTask.exe
SetupIconFile=..\src\Assets\iTask.ico
; iTask's icon in the wizard's corner (Setup picks the size for the display's scaling).
WizardSmallImageFile=wizard-small-55.png,wizard-small-69.png,wizard-small-83.png,wizard-small-110.png
OutputDir=..\artifacts
OutputBaseFilename=iTask-Setup-{#AppVersion}-{#Arch}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern
; Windows 11 only.
MinVersion=10.0.22000
#if Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
; We stop a running iTask ourselves (cleanly, so it puts the taskbar back first).
CloseApplications=no
RestartApplications=no
#ifdef SignRelease
SignTool=iTaskRelease
SignedUninstaller=yes
#endif

[Tasks]
Name: "startup"; Description: "Start iTask when Windows starts"

[InstallDelete]
; Upgrades: clear out the previous version's files so no stale DLLs linger.
Type: filesandordirs; Name: "{app}\*"; Check: IsManualInstall

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\iTask"; Filename: "{app}\iTask.exe"

[Registry]
; iTask turns this into a sign-in task the first time it runs (see StartupRegistration.cs).
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "iTask"; \
    ValueData: """{app}\iTask.exe"""; Tasks: startup; Flags: uninsdeletevalue; Check: IsManualInstall
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "iTask"; \
    Tasks: not startup; Flags: deletevalue uninsdeletevalue; Check: IsManualInstall
; Record uninstall cleanup without changing a fallback Run entry during an automatic upgrade.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "iTask"; \
    Flags: uninsdeletevalue; Check: IsAutomaticUpdate

[Run]
Filename: "{app}\iTask.exe"; Description: "Start iTask now"; Flags: nowait postinstall skipifsilent

; Not starting with Windows: also remove the sign-in task iTask makes out of the Run value.
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /F /TN ""iTask sign-in ({username})"""; Tasks: not startup; \
    Flags: runhidden; Check: IsManualInstall

[UninstallRun]
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /F /TN ""iTask sign-in ({username})"""; Flags: runhidden; \
    RunOnceId: "DeleteSignInTask"
; Stops iTask (if running) and makes sure the Windows taskbar is back before the files go.
Filename: "{app}\iTask.exe"; Parameters: "--restore-taskbar"; Flags: runhidden waituntilterminated; \
    RunOnceId: "RestoreTaskbar"

[UninstallDelete]
; iTask has only just exited when the files go, which can leave the folder behind.
Type: dirifempty; Name: "{app}"

[Code]
const
  EVENT_MODIFY_STATE = $0002;
  SYNCHRONIZE = $00100000;

var
  UpdateBackup, UpdateIncomplete, UpdateAppDir: String;
  UpdateStopped, UpdateBackedUp, UpdateInstalled: Boolean;

function IsManualInstall(): Boolean;
var
  I: Integer;
begin
  Result := True;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), '/ITASKUPDATE') = 0 then
    begin
      Result := False;
      Exit;
    end;
end;

function IsAutomaticUpdate(): Boolean;
begin
  Result := not IsManualInstall();
end;

function OpenEvent(DesiredAccess: Cardinal; InheritHandle: Boolean; Name: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Event: THandle): Boolean;
  external 'SetEvent@kernel32.dll stdcall';
function OpenMutex(DesiredAccess: Cardinal; InheritHandle: Boolean; Name: String): THandle;
  external 'OpenMutexW@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';
function CreateEvent(EventAttributes: Cardinal; ManualReset, InitialState: Boolean; Name: String): THandle;
  external 'CreateEventW@kernel32.dll stdcall';
function ResetEvent(Event: THandle): Boolean;
  external 'ResetEvent@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall';

// Asks a running iTask (from any folder) to quit cleanly, the same way "iTask.exe --quit" does,
// and waits for it to exit. Returns False if it is still running after 10 seconds.
function QuitRunningITask(): Boolean;
var
  Event, Mutex: THandle;
  I: Integer;
begin
  Result := True;
  Event := OpenEvent(EVENT_MODIFY_STATE, False, 'Local\iTask.Quit');
  if Event = 0 then
    Exit; // not running
  SetEvent(Event);
  CloseHandle(Event);
  for I := 1 to 50 do
  begin
    Mutex := OpenMutex(SYNCHRONIZE, False, 'Local\iTask.SingleInstance');
    if Mutex = 0 then
      Exit; // gone
    CloseHandle(Mutex);
    Sleep(200);
  end;
  Result := False;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  I: Integer;
begin
  if not IsManualInstall() then
  begin
    UpdateAppDir := ExpandConstant('{app}');
    UpdateBackup := UpdateAppDir + '.update-backup';
    UpdateIncomplete := UpdateAppDir + '.update-incomplete';
    if (CompareText(UpdateAppDir, ExpandConstant('{localappdata}\Programs\iTask')) <> 0) or
       (not FileExists(UpdateAppDir + '\iTask.exe')) or DirExists(UpdateBackup) or DirExists(UpdateIncomplete) then
    begin
      Result := 'The existing iTask installation could not be prepared for an automatic update.';
      Exit;
    end;
  end;

  if not QuitRunningITask() then
  begin
    Result := 'iTask is still running and did not close. Quit it from its top-left menu, then run setup again.';
    Exit;
  end;

  if not IsManualInstall() then
  begin
    UpdateStopped := True;
    // Keep the intact previous app on the same volume. Windows can still be releasing
    // the last executable handles after the instance mutex disappears.
    for I := 1 to 20 do
    begin
      UpdateBackedUp := RenameFile(UpdateAppDir, UpdateBackup);
      if UpdateBackedUp then
        Exit;
      Sleep(100);
    end;
    Result := 'Could not back up the existing iTask installation.';
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep = ssDone then
    UpdateInstalled := True;
end;

procedure DeinitializeSetup();
var
  LaunchCode: Integer;
  Ready: THandle;
begin
  if not UpdateStopped then
    Exit;

  if UpdateBackedUp and not UpdateInstalled then
  begin
    if DirExists(UpdateAppDir) and not RenameFile(UpdateAppDir, UpdateIncomplete) then
    begin
      Log('Could not move the incomplete update. The previous installation is at ' + UpdateBackup);
      Exit;
    end;
    if not RenameFile(UpdateBackup, UpdateAppDir) then
    begin
      Log('Could not restore the previous installation from ' + UpdateBackup);
      Exit;
    end;
    Log('Restored the previous iTask installation.');
    if DirExists(UpdateIncomplete) then
      DelTree(UpdateIncomplete, True, True, True);
  end;

  if not UpdateInstalled then
  begin
    if not Exec(UpdateAppDir + '\iTask.exe', '', UpdateAppDir, SW_SHOWNORMAL, ewNoWait, LaunchCode) then
      Log('Could not restart the previous iTask installation. Windows error ' + IntToStr(LaunchCode));
    Exit;
  end
  else begin
    Ready := CreateEvent(0, True, False, 'Local\iTask.UpdateReady');
    if Ready <> 0 then
      ResetEvent(Ready);
    try
      if not Exec(UpdateAppDir + '\iTask.exe', '--update-start', UpdateAppDir, SW_SHOWNORMAL, ewNoWait, LaunchCode) then
        Log('Could not restart iTask. Windows error ' + IntToStr(LaunchCode))
      else if (Ready <> 0) and (WaitForSingleObject(Ready, 45000) = 0) then
      begin
        if UpdateBackedUp then
          DelTree(UpdateBackup, True, True, True);
      end
      else
        Log('iTask did not confirm startup. The previous installation is at ' + UpdateBackup);
    finally
      if Ready <> 0 then
        CloseHandle(Ready);
    end;
  end;
end;
