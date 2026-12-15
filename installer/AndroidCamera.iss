; Inno Setup 6.7+ script for the Android USB Camera Setup.exe (Windows 11 x64, per-machine).
; Build it with scripts\build-installer.ps1, which publishes the app and passes:
;   /DAppVersion=1.2.3        version shown and used in the file name (from the tag or Directory.Build.props)
;   /DPublishDir=<folder>     the self-contained publish folder (artifacts\publish)
;   /DOutputDir=<folder>      where AndroidCamera-<version>-win-x64-setup.exe goes
;   /DSign + /Ssigntool=...   optional: sign Setup.exe and the uninstaller with signtool
;
; In-app updates run this Setup with: /SILENT or /VERYSILENT, /SUPPRESSMSGBOXES /NORESTART /NOCANCEL, and /UPDATERESTART
; (or /UPDATERESTART=tray), which starts the updated app again as the original user. Restart Manager stays off
; (/CLOSEAPPLICATIONS does nothing here): PrepareToInstall asks the app to quit through a named event, then stops what is left.
;
; The camera source is registered by the app's own scripts\install-virtual-camera.ps1 (installed next to
; AndroidCamera.exe): it copies AndroidCameraSource.dll to {app}\MediaSource under a per-build name and
; registers CLSID {CE5284AF-13F1-45AC-B1BD-57883B5CED8A} in HKLM; "-Uninstall" removes both.

#if Ver < EncodeVer(6, 7, 0)
  #error Inno Setup 6.7 or later is needed (WizardStyle windows11 and dark mode)
#endif
#ifndef AppVersion
  #error Pass /DAppVersion=x.y.z (scripts\build-installer.ps1 does)
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts"
#endif
; VersionInfoVersion takes numbers only: 1.2.3-beta.1 -> 1.2.3.
#define NumericVersion Copy(AppVersion, 1, Pos("-", AppVersion + "-") - 1)

#define AppName "Android USB Camera"
#define AppExe "AndroidCamera.exe"

[Setup]
; Keep the AppId: it links upgrades and the uninstall entry across versions.
AppId={{7A3F1C2E-5B8D-4E6A-9C21-0D4B8E7F6A13}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher=jf3tt
AppPublisherURL=https://github.com/jf3tt/android-camera
AppSupportURL=https://github.com/jf3tt/android-camera/issues
AppUpdatesURL=https://github.com/jf3tt/android-camera/releases
VersionInfoVersion={#NumericVersion}
VersionInfoTextVersion={#AppVersion}
VersionInfoProductTextVersion={#AppVersion}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} Setup
; Per-machine: one UAC prompt, Program Files, HKLM camera registration.
PrivilegesRequired=admin
DefaultDirName={autopf}\{#AppName}
; install-virtual-camera.ps1 always uses %ProgramFiles%\Android USB Camera, so the folder is fixed.
DisableDirPage=yes
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
; x64 only: Frame Server loads the x64 camera source natively, which an Arm64 Windows cannot do.
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
; Windows 11 (build 22000) is needed for MFCreateVirtualCamera.
MinVersion=10.0.22000
WizardStyle=modern dynamic windows11
WizardImageFile=wizard-large-100.png,wizard-large-200.png
WizardSmallImageFile=wizard-small-100.png,wizard-small-200.png
WizardImageFileDynamicDark=wizard-large-100.png,wizard-large-200.png
WizardSmallImageFileDynamicDark=wizard-small-100.png,wizard-small-200.png
SetupIconFile=..\src\AndroidCamera.App\Assets\AppIcon.ico
UninstallDisplayIcon={app}\{#AppExe}
UninstallDisplayName={#AppName}
; The installer stops the running app itself (PrepareToInstall), so no Restart Manager page.
CloseApplications=no
RestartApplications=no
Compression=lzma2/ultra64
SolidCompression=yes
LZMANumBlockThreads=4
OutputDir={#OutputDir}
OutputBaseFilename=AndroidCamera-{#AppVersion}-win-x64-setup
SetupLogging=yes
#ifdef Sign
SignTool=signtool
SignedUninstaller=yes
#endif

[Languages]
Name: "en"; MessagesFile: "compiler:Default.isl"

[CustomMessages]
AutostartTask=Start with &Windows (in the notification area)
StartupGroup=Startup:
RegisteringCamera=Registering the Windows virtual camera...
RegisterFailed=The virtual camera could not be registered (code %1). The Android stream will not work until it is. See the setup log, then run Setup again.
UnregisterFailed=The virtual camera files could not be removed completely: Windows Camera Frame Server still uses them. Restart Windows and delete "%1" if it remains.
UninstallTitle=Uninstall Android USB Camera
UninstallPrompt=Android USB Camera and its virtual camera will be removed from this computer.
PurgeUserData=Also delete my &settings (%APPDATA%\AndroidCamera)
UninstallButton=&Uninstall
CancelButton=Cancel

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked
Name: "autostart"; Description: "{cm:AutostartTask}"; GroupDescription: "{cm:StartupGroup}"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Registry]
; Collect local crash dumps on native crashes (WER LocalDumps); removed on uninstall.
Root: HKLM64; Subkey: "Software\Microsoft\Windows\Windows Error Reporting\LocalDumps\{#AppExe}"; Flags: uninsdeletekey
Root: HKLM64; Subkey: "Software\Microsoft\Windows\Windows Error Reporting\LocalDumps\{#AppExe}"; ValueType: expandsz; ValueName: "DumpFolder"; ValueData: "%LOCALAPPDATA%\AndroidCamera\dumps"
Root: HKLM64; Subkey: "Software\Microsoft\Windows\Windows Error Reporting\LocalDumps\{#AppExe}"; ValueType: dword; ValueName: "DumpType"; ValueData: "2"
Root: HKLM64; Subkey: "Software\Microsoft\Windows\Windows Error Reporting\LocalDumps\{#AppExe}"; ValueType: dword; ValueName: "DumpCount"; ValueData: "3"

[Run]
; The same entry the app's "Start with Windows" setting writes (AutostartRegistration): HKCU of the user who ran Setup.
Filename: "{sys}\reg.exe"; Parameters: "add ""HKCU\Software\Microsoft\Windows\CurrentVersion\Run"" /v ""{#AppName}"" /t REG_SZ /d ""\""{app}\{#AppExe}\"" --tray"" /f"; Flags: runhidden runasoriginaluser; Tasks: autostart
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent runasoriginaluser

[Code]
const
  SourceClsidKey = 'SOFTWARE\Classes\CLSID\{CE5284AF-13F1-45AC-B1BD-57883B5CED8A}';
  SoftcamClsid = '{0BAF4DC7-17D2-4CF1-9571-358EB472BC9E}';
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';

  { Set by the running app's UpdateQuitSignal (Local\ = this Windows session); EVENT_MODIFY_STATE. }
  QuitEventName = 'Local\AndroidUsbCameraQuitForSetup';
  EVENT_MODIFY_STATE = $0002;

var
  PurgeUserData: Boolean;

function OpenEvent(DesiredAccess: DWORD; InheritHandle: BOOL; Name: String): THandle;
  external 'OpenEventW@kernel32.dll stdcall';
function SetEvent(Event: THandle): BOOL;
  external 'SetEvent@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): BOOL;
  external 'CloseHandle@kernel32.dll stdcall';

function PowerShellExe: String;
begin
  Result := ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe');
end;

function RunPowerShell(const Params: String): Integer;
begin
  Log('powershell ' + Params);
  if not ExecAndLogOutput(PowerShellExe, '-NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass ' + Params,
                          '', SW_HIDE, ewWaitUntilTerminated, Result, nil) then
    Log('powershell could not start: ' + SysErrorMessage(Result));
  Log('powershell exit code ' + IntToStr(Result));
end;

{ Stops AndroidCamera.exe processes. OnlyApp limits it to copies started from the installed folder. }
procedure StopApp(OnlyApp: Boolean);
var
  Filter: String;
begin
  Filter := '';
  if OnlyApp then
    Filter := ' | Where-Object { $_.Path -and $_.Path.StartsWith(''' + ExpandConstant('{app}\') + ''', ''OrdinalIgnoreCase'') }';
  RunPowerShell('-Command "Get-Process AndroidCamera -ErrorAction SilentlyContinue' + Filter +
                ' | ForEach-Object { Stop-Process -Id $_.Id -Force; $_.WaitForExit(10000) | Out-Null }; exit 0"');
end;

{ The adb server the app starts from its extracted scrcpy copy keeps those files open. }
procedure StopAdb;
begin
  RunPowerShell('-Command "Get-Process adb -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith(''' +
                ExpandConstant('{localappdata}\AndroidCamera\') + ''', ''OrdinalIgnoreCase'') } | Stop-Process -Force; exit 0"');
end;

{ Asks a running app to stop its stream and exit (UpdateQuitSignal), and waits up to 15 seconds for it. }
procedure AskAppToQuit;
var
  Event: THandle;
begin
  Event := OpenEvent(EVENT_MODIFY_STATE, False, QuitEventName);
  if Event = 0 then Exit;
  Log('Asking the running app to quit');
  SetEvent(Event);
  CloseHandle(Event);
  RunPowerShell('-Command "Get-Process AndroidCamera -ErrorAction SilentlyContinue | Where-Object { $_.Path -and $_.Path.StartsWith(''' +
                ExpandConstant('{app}') + ''', ''OrdinalIgnoreCase'') } | ForEach-Object { $_.WaitForExit(15000) | Out-Null }; exit 0"');
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  AskAppToQuit;
  StopApp(True);
end;

{ /UPDATERESTART or /UPDATERESTART=tray, only in silent mode (the in-app updater). }
function UpdateRestartValue(var Value: String): Boolean;
var
  I: Integer;
  P: String;
begin
  Result := False;
  for I := 1 to ParamCount do
  begin
    P := ParamStr(I);
    if CompareText(P, '/UPDATERESTART') = 0 then
    begin
      Value := '';
      Result := True;
    end
    else if CompareText(Copy(P, 1, 15), '/UPDATERESTART=') = 0 then
    begin
      Value := Lowercase(Copy(P, 16, MaxInt));
      Result := True;
    end;
  end;
end;

function UpdateRestartRequested: Boolean;
var
  Value: String;
begin
  Result := WizardSilent and UpdateRestartValue(Value);
end;

function UpdateRestartParams(Param: String): String;
var
  Value: String;
begin
  Result := '';
  if UpdateRestartValue(Value) and (Value = 'tray') then
    Result := '--tray';
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  if CurStep = ssPostInstall then
  begin
    WizardForm.StatusLabel.Caption := CustomMessage('RegisteringCamera');
    Code := RunPowerShell('-File "' + ExpandConstant('{app}\install-virtual-camera.ps1') + '"');
    if Code <> 0 then
      SuppressibleMsgBox(FmtMessage(CustomMessage('RegisterFailed'), [IntToStr(Code)]), mbError, MB_OK, IDOK)
    else if not RegKeyExists(HKLM64, SourceClsidKey + '\InprocServer32') then
      SuppressibleMsgBox(FmtMessage(CustomMessage('RegisterFailed'), ['-']), mbError, MB_OK, IDOK);
    { In-app update: start the new version again once the camera is registered, as the non-elevated user who started Setup. }
    if UpdateRestartRequested then
    begin
      Log('Starting the updated app');
      if not ExecAsOriginalUser(ExpandConstant('{app}\{#AppExe}'), UpdateRestartParams(''), ExpandConstant('{app}'), SW_SHOWNORMAL, ewNoWait, Code) then
        Log('The updated app could not be started: ' + SysErrorMessage(Code));
    end;
  end;
end;

function CmdLineParamExists(const Name: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), Name) = 0 then
    begin
      Result := True;
      Exit;
    end;
end;

{ The uninstaller has no wizard pages, so a small dialog asks about the settings (unchecked by default).
  Silent uninstalls keep them unless /PURGEUSERDATA is passed. }
function InitializeUninstall: Boolean;
var
  Form: TSetupForm;
  Prompt: TNewStaticText;
  Purge: TNewCheckBox;
  OkButton, CancelButton: TNewButton;
begin
  PurgeUserData := CmdLineParamExists('/PURGEUSERDATA');
  Result := True;
  if UninstallSilent then Exit;
  Form := CreateCustomForm(ScaleX(420), ScaleY(150), False, True);
  try
    Form.Caption := CustomMessage('UninstallTitle');
    Prompt := TNewStaticText.Create(Form);
    Prompt.Parent := Form;
    Prompt.AutoSize := False;
    Prompt.WordWrap := True;
    Prompt.SetBounds(ScaleX(16), ScaleY(16), Form.ClientWidth - ScaleX(32), ScaleY(36));
    Prompt.Caption := CustomMessage('UninstallPrompt');
    Purge := TNewCheckBox.Create(Form);
    Purge.Parent := Form;
    Purge.SetBounds(ScaleX(16), ScaleY(60), Form.ClientWidth - ScaleX(32), ScaleY(20));
    Purge.Caption := CustomMessage('PurgeUserData');
    Purge.Checked := PurgeUserData;
    OkButton := TNewButton.Create(Form);
    OkButton.Parent := Form;
    OkButton.SetBounds(Form.ClientWidth - ScaleX(16 + 90 + 8 + 90), Form.ClientHeight - ScaleY(16 + 25), ScaleX(90), ScaleY(25));
    OkButton.Caption := CustomMessage('UninstallButton');
    OkButton.ModalResult := mrOk;
    OkButton.Default := True;
    CancelButton := TNewButton.Create(Form);
    CancelButton.Parent := Form;
    CancelButton.SetBounds(Form.ClientWidth - ScaleX(16 + 90), Form.ClientHeight - ScaleY(16 + 25), ScaleX(90), ScaleY(25));
    CancelButton.Caption := CustomMessage('CancelButton');
    CancelButton.ModalResult := mrCancel;
    CancelButton.Cancel := True;
    Form.ActiveControl := OkButton;
    Result := Form.ShowModal = mrOk;
    PurgeUserData := Purge.Checked;
  finally
    Form.Free;
  end;
end;

{ Removes the "Start with Windows" value of every loaded user profile when it points to this installation. }
procedure RemoveAutostartEntries;
var
  Users: TArrayOfString;
  I: Integer;
  Key, Value: String;
begin
  if not RegGetSubkeyNames(HKU64, '', Users) then Exit;
  for I := 0 to GetArrayLength(Users) - 1 do
  begin
    Key := Users[I] + '\' + RunKey;
    if RegQueryStringValue(HKU64, Key, '{#AppName}', Value) and
       (Pos(Lowercase(ExpandConstant('{app}\{#AppExe}')), Lowercase(Value)) > 0) then
    begin
      Log('Removing autostart entry of ' + Users[I]);
      RegDeleteValue(HKU64, Key, '{#AppName}');
    end;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Script: String;
begin
  if CurUninstallStep = usUninstall then
  begin
    { install-virtual-camera.ps1 -Uninstall refuses while any AndroidCamera.exe runs. }
    StopApp(False);
    Script := '-File "' + ExpandConstant('{app}\install-virtual-camera.ps1') + '" -Uninstall';
    if RunPowerShell(Script) <> 0 then
    begin
      { Frame Server still holds the DLL: restart it (it starts again on demand) and retry once. }
      RunPowerShell('-Command "Stop-Service FrameServerMonitor,FrameServer -Force -ErrorAction SilentlyContinue"');
      if RunPowerShell(Script) <> 0 then
        SuppressibleMsgBox(FmtMessage(CustomMessage('UnregisterFailed'), [ExpandConstant('{app}\MediaSource')]), mbError, MB_OK, IDOK);
    end;
    RemoveAutostartEntries;
    { The per-user DirectShow filter (softcam) the app registers for Windows 10 and the iPhone path. }
    RegDeleteKeyIncludingSubkeys(HKCU64, 'Software\Classes\CLSID\{860BB310-5D01-11D0-BD3B-00A0C911CE86}\Instance\' + SoftcamClsid);
    RegDeleteKeyIncludingSubkeys(HKCU64, 'Software\Classes\CLSID\' + SoftcamClsid);
  end
  else if CurUninstallStep = usPostUninstall then
  begin
    { Cache, log, extracted scrcpy and the filter DLL; settings live in %APPDATA% and are kept unless asked. }
    StopAdb;
    DelTree(ExpandConstant('{localappdata}\AndroidCamera'), True, True, True);
    if PurgeUserData then
      DelTree(ExpandConstant('{userappdata}\AndroidCamera'), True, True, True);
  end;
end;
