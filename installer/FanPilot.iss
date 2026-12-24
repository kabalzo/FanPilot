; ============================================================================
;  FanPilot installer (Inno Setup 6.4 or later). tools\build.ps1 publishes the app and compiles this.
;
;  One setup program installs, upgrades (when it is newer than what is installed), repairs or
;  uninstalls FanPilot, with the wizard or from the command line:
;
;    FanPilot-Setup.exe                                    wizard
;    FanPilot-Setup.exe /VERYSILENT /SUPPRESSMSGBOXES      install or upgrade, no UI
;    FanPilot-Setup.exe /UNINSTALL [/VERYSILENT] [/PURGE]  uninstall (/PURGE also deletes settings and history)
;    other switches: /NOTRAY /ALLOWDOWNGRADE /DIR="path" /MERGETASKS="!pawnio,!startup" /LOG="file"
;
;  Exit codes: 0 done, 1 could not start (e.g. a newer version is installed), 2 cancelled,
;  10 installed but the service did not answer within a minute, others as documented by Inno Setup.
;
;  Compile-time switches (for testing the installer itself, side by side with a real install):
;    /DVariant=Test      separate app, service (FanPilotTest), folders and port 47818; leaves the tray alone
;    /DAppVersion=x.y.z  override the version read from the program files
; ============================================================================

#ifndef SourceDir
  #define SourceDir AddBackslash(SourcePath) + "..\dist\FanPilot"
#endif
#define ServiceExe SourceDir + "\FanPilot.Service.exe"
#if !FileExists(ServiceExe)
  #error dist\FanPilot\FanPilot.Service.exe is missing: run tools\build.ps1, which publishes the app first.
#endif
#define NssmExe AddBackslash(SourcePath) + "..\tools\nssm.exe"
#if !FileExists(NssmExe)
  #error tools\nssm.exe is missing: copy the 64-bit nssm.exe (NSSM 2.24, https://nssm.cc) there.
#endif

#ifndef AppVersion
  #define RawVersion GetVersionNumbersString(ServiceExe)
  #define AppVersion Copy(RawVersion, 1, RPos(".", RawVersion) - 1)
#endif

#ifndef Variant
  #define Variant ""
#endif
#define AppTitle "FanPilot" + Variant
#define SvcName  "FanPilot" + Variant
#define DataName "FanPilot" + Variant
#if Variant == ""
  #define AppGuid   "{{8E6B3C1A-5F2D-4C7B-9A41-2D7F0E5B6C93}"
  #define SvcArgs   ""
  #define FixedPort "0"
  #define IsTest    "False"
#else
  #define AppGuid   "{{8E6B3C1A-5F2D-4C7B-9A41-2D7F0E5B6C94}"
  #define SvcArgs   "--data C:\ProgramData\" + DataName + " --port 47818"
  #define FixedPort "47818"
  #define IsTest    "True"
#endif
#define UninstKey "Software\Microsoft\Windows\CurrentVersion\Uninstall\" + Copy(AppGuid, 2) + "_is1"

#define ReleasesUrl "https://github.com/kabalzo/FanPilot/releases"

[Setup]
AppId={#AppGuid}
AppName={#AppTitle}
AppVersion={#AppVersion}
AppVerName={#AppTitle} {#AppVersion}
AppPublisher=FanPilot
AppPublisherURL=https://github.com/kabalzo/FanPilot
AppSupportURL=https://github.com/kabalzo/FanPilot/issues
AppUpdatesURL={#ReleasesUrl}
AppComments=Hardware monitor and fan control
VersionInfoVersion={#AppVersion}
VersionInfoDescription={#AppTitle} Setup
DefaultDirName={autopf}\{#AppTitle}
DisableProgramGroupPage=yes
DisableDirPage=auto
DisableWelcomePage=no
UsePreviousAppDir=yes
UsePreviousTasks=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#SourcePath}..
OutputBaseFilename={#AppTitle}-Setup
SetupIconFile={#SourcePath}..\assets\fanpilot.ico
UninstallDisplayIcon={app}\FanPilot.exe
UninstallDisplayName={#AppTitle}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern dynamic
CloseApplications=no
RestartApplications=no
SetupLogging=yes
ShowLanguageDialog=no

[Messages]
WelcomeLabel2=This installs [name/ver] on your computer: a background service that reads every sensor, logs history and drives your fans, and a tray icon with the dashboard.%n%nYour fans stay on BIOS control until you change them.

[Tasks]
#if Variant == ""
Name: startup; Description: "Show the FanPilot tray icon when I sign in"
Name: desktopicon; Description: "Create a desktop shortcut"; Flags: unchecked
#endif
Name: pawnio; Description: "Install the PawnIO driver (needed for motherboard sensors and fan headers)"; Check: not PawnIOInstalled

[InstallDelete]
; Web UI: replace it as a whole so no file from an older version lingers.
Type: filesandordirs; Name: "{app}\wwwroot"
; Left over from installs made with install.bat (1.2.0 and earlier).
Type: files; Name: "{app}\install.bat"
Type: files; Name: "{app}\uninstall.bat"

[UninstallDelete]
; Updates downloaded by the service.
Type: filesandordirs; Name: "{app}\updates"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "nssm.exe,*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#NssmExe}"; DestDir: "{app}"; Flags: ignoreversion

#if Variant == ""
[Icons]
Name: "{autoprograms}\FanPilot"; Filename: "{app}\FanPilot.exe"; Comment: "Temperatures, fans and history"
Name: "{autodesktop}\FanPilot"; Filename: "{app}\FanPilot.exe"; Comment: "Temperatures, fans and history"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "FanPilot"; ValueData: """{app}\FanPilot.exe"" --background"; Flags: uninsdeletevalue; Tasks: startup
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "FanPilot"; Flags: deletevalue; Tasks: not startup

[Run]
; Started as the signed-in user, not as administrator.
Filename: "{app}\FanPilot.exe"; Description: "Open FanPilot"; Flags: nowait postinstall runasoriginaluser skipifsilent
Filename: "{app}\FanPilot.exe"; Parameters: "--background"; Flags: nowait runasoriginaluser; Check: StartTrayWhenSilent
#endif

[Code]
const
  SvcName = '{#SvcName}';
  UninstKey = '{#UninstKey}';
  IsTest = {#IsTest};
  FixedPort = {#FixedPort};
  RunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
  ExitServiceNotReady = 10;

var
  InstalledVersion: String;  // from a previous run of this installer; '' if none
  LegacyInstall: Boolean;    // a service installed by install.bat (no uninstall entry)
  ServiceNotReady: Boolean;
  Purge: Boolean;
  DownloadPage: TDownloadWizardPage;

procedure ExitProcess(uExitCode: Cardinal); external 'ExitProcess@kernel32.dll stdcall';

// ---------------------------------------------------------------- helpers

// True if a switch such as /PURGE was given (any letter case).
function HasParam(const Name: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 1 to ParamCount do
    if CompareText(ParamStr(I), Name) = 0 then
    begin
      Result := True;
      exit;
    end;
end;

function RunHidden(const FileName, Params: String): Integer;
begin
  if not Exec(FileName, Params, '', SW_HIDE, ewWaitUntilTerminated, Result) then Result := -1;
  Log(Format('Run: %s %s -> %d', [FileName, Params, Result]));
end;

function Sc(const Params: String): Integer;
begin
  Result := RunHidden(ExpandConstant('{sys}\sc.exe'), Params);
end;

function Nssm(const Params: String): Integer;
begin
  Result := RunHidden(ExpandConstant('{app}\nssm.exe'), Params);
end;

function ServiceExists: Boolean;
begin
  Result := Sc('query ' + SvcName) = 0;
end;

function ServiceStopped: Boolean;
begin
  Result := RunHidden(ExpandConstant('{cmd}'), '/C ' + ExpandConstant('{sys}\sc.exe') + ' query ' + SvcName +
    ' | ' + ExpandConstant('{sys}\find.exe') + ' "STOPPED" >nul') = 0;
end;

function PawnIOInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM64, 'SYSTEM\CurrentControlSet\Services\PawnIO');
end;

function HasRuntime(const Name: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := FindFirst(ExpandConstant('{commonpf64}\dotnet\shared\' + Name + '\10.*'), FindRec);
  if Result then FindClose(FindRec);
end;

function StartTrayWhenSilent: Boolean;
begin
  Result := WizardSilent and not HasParam('/NOTRAY');
end;

function NextNumber(var S: String): Integer;
var
  P: Integer;
begin
  P := Pos('.', S);
  if P = 0 then begin Result := StrToIntDef(S, 0); S := ''; end
  else begin Result := StrToIntDef(Copy(S, 1, P - 1), 0); S := Copy(S, P + 1, Length(S)); end;
end;

// -1, 0 or 1 as A is older than, the same as, or newer than B.
function CompareVersions(A, B: String): Integer;
var
  I, X, Y: Integer;
begin
  Result := 0;
  for I := 1 to 4 do
  begin
    X := NextNumber(A);
    Y := NextNumber(B);
    if X <> Y then
    begin
      if X > Y then Result := 1 else Result := -1;
      exit;
    end;
  end;
end;

// The tray and the service lock the program files: close them (fans return to BIOS control while stopped).
procedure StopFanPilot;
var
  I: Integer;
  App: String;
begin
  App := ExpandConstant('{app}');
  if not IsTest and FileExists(App + '\FanPilot.exe') then
  begin
    RunHidden(App + '\FanPilot.exe', '--exit');
    Sleep(1500);
  end;
  if ServiceExists then
  begin
    if FileExists(App + '\nssm.exe') then Nssm('stop ' + SvcName) else Sc('stop ' + SvcName);
    for I := 1 to 30 do
    begin
      if ServiceStopped then break;
      Sleep(1000);
    end;
  end;
  // Anything still running from this folder (e.g. another user's tray).
  RunHidden(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -ExecutionPolicy Bypass -Command "Get-Process FanPilot,FanPilot.Service -ErrorAction SilentlyContinue | ' +
    'Where-Object { $_.Path -like ''' + App + '\*'' } | Stop-Process -Force; exit 0"');
end;

function ReadPort: Integer;
var
  Json: AnsiString;
  S: String;
  P, I: Integer;
begin
  Result := 47815;
  if FixedPort <> 0 then begin Result := FixedPort; exit; end;
  if not LoadStringFromFile(ExpandConstant('{commonappdata}\{#DataName}\config.json'), Json) then exit;
  S := String(Json);
  P := Pos('"port":', S);
  if P = 0 then exit;
  P := P + 7;
  while (P <= Length(S)) and (S[P] = ' ') do P := P + 1;
  I := P;
  while (I <= Length(S)) and (S[I] >= '0') and (S[I] <= '9') do I := I + 1;
  Result := StrToIntDef(Copy(S, P, I - P), 47815);
end;

function ServiceReady(Port: Integer): Boolean;
var
  Http: Variant;
  Status: Integer;
  Body: String;
begin
  Result := False;
  try
    Http := CreateOleObject('WinHttp.WinHttpRequest.5.1');
    Http.SetTimeouts(1000, 1000, 1000, 2000);
    Http.Open('GET', 'http://127.0.0.1:' + IntToStr(Port) + '/api/status', False);
    Http.Send('');
    Status := Http.Status;
    Body := Http.ResponseText;
    Result := (Status = 200) and (Pos('"ready":true', Body) > 0);
  except
    Result := False;
  end;
end;

function WaitReady(Seconds: Integer): Boolean;
var
  I, Port: Integer;
begin
  Port := ReadPort;
  for I := 1 to Seconds * 2 do
  begin
    if ServiceReady(Port) then begin Result := True; exit; end;
    Sleep(500);
  end;
  Result := False;
end;

procedure SetStatus(const Text: String);
begin
  Log(Text);
  WizardForm.StatusLabel.Caption := Text;
  WizardForm.FilenameLabel.Caption := '';
  WizardForm.Refresh;
end;

// ---------------------------------------------------------------- service

procedure ConfigureService;
var
  App, Logs, Exe, Args: String;
begin
  App := ExpandConstant('{app}');
  Logs := ExpandConstant('{commonappdata}\{#DataName}\logs');
  ForceDirectories(Logs);
  Exe := App + '\FanPilot.Service.exe';
  if not ServiceExists then Nssm(Format('install %s "%s"', [SvcName, Exe]));
  Nssm(Format('set %s Application "%s"', [SvcName, Exe]));
  Nssm(Format('set %s AppDirectory "%s"', [SvcName, App]));
  Args := '{#SvcArgs}';
  // (Not "nssm reset": NSSM 2.24 crashes resetting a value that is already empty.)
  if Args = '' then RegWriteExpandStringValue(HKLM64, 'SYSTEM\CurrentControlSet\Services\' + SvcName + '\Parameters', 'AppParameters', '')
  else Nssm(Format('set %s AppParameters "%s"', [SvcName, Args]));
  Nssm(Format('set %s DisplayName "%s"', [SvcName, '{#AppTitle}']));
  Nssm(Format('set %s Description "%s"', [SvcName, 'FanPilot hardware monitor and fan control. Dashboard: http://localhost:' + IntToStr(ReadPort)]));
  Nssm('set ' + SvcName + ' Start SERVICE_AUTO_START');
  Nssm('set ' + SvcName + ' ObjectName LocalSystem');
  Nssm('set ' + SvcName + ' Type SERVICE_WIN32_OWN_PROCESS');
  Nssm('set ' + SvcName + ' AppPriority ABOVE_NORMAL_PRIORITY_CLASS');
  // Graceful stop: Ctrl+C, then WM_CLOSE to its hidden window. Both hand the fans back to the BIOS.
  Nssm('set ' + SvcName + ' AppStopMethodSkip 0');
  Nssm('set ' + SvcName + ' AppStopMethodConsole 8000');
  Nssm('set ' + SvcName + ' AppStopMethodWindow 5000');
  Nssm('set ' + SvcName + ' AppStopMethodThreads 3000');
  // Restart if it exits (it also exits on purpose, code 3, to restart from the dashboard).
  Nssm('set ' + SvcName + ' AppExit Default Restart');
  Nssm('set ' + SvcName + ' AppRestartDelay 3000');
  Nssm('set ' + SvcName + ' AppThrottle 10000');
  Nssm(Format('set %s AppStdout "%s\service.log"', [SvcName, Logs]));
  Nssm(Format('set %s AppStderr "%s\service.log"', [SvcName, Logs]));
  Nssm('set ' + SvcName + ' AppStdoutCreationDisposition 4');
  Nssm('set ' + SvcName + ' AppStderrCreationDisposition 4');
  Nssm('set ' + SvcName + ' AppRotateFiles 1');
  Nssm('set ' + SvcName + ' AppRotateOnline 1');
  Nssm('set ' + SvcName + ' AppRotateBytes 5242880');
  Nssm('set ' + SvcName + ' AppNoConsole 0');
  // If NSSM itself ever fails, Windows restarts the service.
  Sc('failure ' + SvcName + ' reset= 86400 actions= restart/5000/restart/10000/restart/30000');
  Sc('failureflag ' + SvcName + ' 1');
end;

procedure StartService;
begin
  SetStatus('Starting the FanPilot service (reading the hardware takes about 10 seconds)...');
  Nssm('start ' + SvcName);
  if WaitReady(60) then exit;
  Log('The service did not answer; retrying without a console window.');
  Nssm('stop ' + SvcName);
  Nssm('set ' + SvcName + ' AppNoConsole 1');
  Nssm('start ' + SvcName);
  if WaitReady(60) then exit;
  ServiceNotReady := True;
  SuppressibleMsgBox('FanPilot is installed, but its service did not answer within two minutes.' + #13#10#13#10 +
    'The log is in ' + ExpandConstant('{commonappdata}\{#DataName}\logs\service.log') + '.', mbError, MB_OK, IDOK);
end;

procedure InstallPawnIO;
var
  Code: Integer;
begin
  SetStatus('Installing the PawnIO driver...');
  if Exec(ExpandConstant('{cmd}'), '/C winget install --id namazso.PawnIO -e --silent --accept-package-agreements --accept-source-agreements --disable-interactivity',
      '', SW_HIDE, ewWaitUntilTerminated, Code) and PawnIOInstalled then
    Log('PawnIO installed.')
  else
    SuppressibleMsgBox('The PawnIO driver could not be installed automatically (winget ' + IntToStr(Code) + ').' + #13#10#13#10 +
      'CPU, GPU and drive sensors work without it. For motherboard sensors and fan headers, install it from https://pawnio.eu and restart the FanPilot service.',
      mbInformation, MB_OK, IDOK);
end;

// ---------------------------------------------------------------- uninstall via setup

function RunUninstaller: Integer;
var
  Cmd, Params: String;
begin
  Result := 0;
  if not RegQueryStringValue(HKLM64, UninstKey, 'UninstallString', Cmd) then
  begin
    Log('FanPilot is not installed: nothing to uninstall.');
    exit;
  end;
  Params := '/NORESTART';
  if HasParam('/VERYSILENT') then Params := Params + ' /VERYSILENT'
  else if HasParam('/SILENT') then Params := Params + ' /SILENT';
  if HasParam('/SUPPRESSMSGBOXES') then Params := Params + ' /SUPPRESSMSGBOXES';
  if HasParam('/PURGE') then Params := Params + ' /PURGE';
  if not Exec(RemoveQuotes(Cmd), Params, '', SW_SHOW, ewWaitUntilTerminated, Result) then Result := 1;
  Log(Format('Uninstaller exited with %d', [Result]));
end;

// ---------------------------------------------------------------- setup events

function InitializeSetup: Boolean;
var
  Cmp, Choice: Integer;
begin
  Result := True;
  if not RegQueryStringValue(HKLM64, UninstKey, 'DisplayVersion', InstalledVersion) then InstalledVersion := '';
  LegacyInstall := (InstalledVersion = '') and ServiceExists;

  if HasParam('/UNINSTALL') then
    ExitProcess(RunUninstaller);

  if InstalledVersion <> '' then
  begin
    Cmp := CompareVersions('{#AppVersion}', InstalledVersion);
    if (Cmp < 0) and not HasParam('/ALLOWDOWNGRADE') then
    begin
      Log(Format('Installed version %s is newer than %s: not downgrading.', [InstalledVersion, '{#AppVersion}']));
      SuppressibleMsgBox(Format('A newer version of FanPilot (%s) is already installed; this setup is version %s.' + #13#10#13#10 +
        'To install this older version anyway, run setup with /ALLOWDOWNGRADE.', [InstalledVersion, '{#AppVersion}']), mbError, MB_OK, IDOK);
      Result := False;
      exit;
    end;
    if (Cmp = 0) and not WizardSilent then
    begin
      Choice := TaskDialogMsgBox('FanPilot {#AppVersion} is already installed.',
        'Repair reinstalls the program and its service settings; your fan profiles, settings and history are kept.' + #13#10 +
        'Uninstall removes FanPilot from this PC.', mbConfirmation, MB_YESNOCANCEL, ['Repair', 'Uninstall'], 0);
      if Choice = IDNO then ExitProcess(RunUninstaller);
      if Choice <> IDYES then begin Result := False; exit; end;
    end;
  end;
end;

procedure ReleasesLinkClick(Sender: TObject; const Link: string; LinkType: TSysLinkType);
var
  Code: Integer;
begin
  // As the signed-in user, not as administrator.
  ShellExecAsOriginalUser('open', '{#ReleasesUrl}', '', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

// "Releases on GitHub" at the bottom left of every page.
procedure AddReleasesLink;
var
  Link: TNewLinkLabel;
begin
  Link := TNewLinkLabel.Create(WizardForm);
  Link.Parent := WizardForm;
  Link.Caption := '<a>Releases on GitHub</a>';
  Link.OnLinkClick := @ReleasesLinkClick;
  Link.UseVisualStyle := True; // a link colour that is readable in dark mode
  Link.Left := WizardForm.ClientWidth - WizardForm.CancelButton.Left - WizardForm.CancelButton.Width;
  Link.Top := WizardForm.CancelButton.Top + (WizardForm.CancelButton.Height - Link.Height) div 2;
  Link.Anchors := [akLeft, akBottom];
end;

procedure InitializeWizard;
begin
  AddReleasesLink;
  DownloadPage := CreateDownloadPage(SetupMessage(msgWizardPreparing), 'Downloading the .NET 10 runtime that FanPilot needs...', nil);
  DownloadPage.ShowBaseNameInsteadOfUrl := True;
  if InstalledVersion <> '' then
    WizardForm.WelcomeLabel2.Caption := Format('FanPilot %s is installed. This updates it to %s.', [InstalledVersion, '{#AppVersion}']) + #13#10#13#10 +
      'Your fan profiles, settings and history are kept. The fans return to BIOS control for a few seconds while the service restarts.'
  else if LegacyInstall then
    WizardForm.WelcomeLabel2.Caption := 'An earlier FanPilot installation was found. This updates it to {#AppVersion} and adds it to Apps & features.' + #13#10#13#10 +
      'Your fan profiles, settings and history are kept.';
end;

function NeedRuntimes: Boolean;
begin
  Result := not HasRuntime('Microsoft.AspNetCore.App') or not HasRuntime('Microsoft.WindowsDesktop.App');
end;

function InstallRuntime(const FileName, Title: String): Boolean;
var
  Code: Integer;
begin
  DownloadPage.SetText('Installing ' + Title + '...', '');
  Result := Exec(ExpandConstant('{tmp}\' + FileName), '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, Code)
    and ((Code = 0) or (Code = 3010) or (Code = 1638));
  Log(Format('%s installer exited with %d', [Title, Code]));
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if (CurPageID <> wpReady) or not NeedRuntimes then exit;
  DownloadPage.Clear;
  if not HasRuntime('Microsoft.AspNetCore.App') then
    DownloadPage.Add('https://aka.ms/dotnet/10.0/aspnetcore-runtime-win-x64.exe', 'aspnetcore-runtime.exe', '');
  if not HasRuntime('Microsoft.WindowsDesktop.App') then
    DownloadPage.Add('https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe', 'windowsdesktop-runtime.exe', '');
  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
      if not HasRuntime('Microsoft.AspNetCore.App') then
        Result := InstallRuntime('aspnetcore-runtime.exe', 'ASP.NET Core Runtime 10');
      if Result and not HasRuntime('Microsoft.WindowsDesktop.App') then
        Result := InstallRuntime('windowsdesktop-runtime.exe', '.NET Desktop Runtime 10');
      if not Result then
        SuppressibleMsgBox('The .NET 10 runtime could not be installed. Install the ASP.NET Core Runtime 10 and the .NET Desktop Runtime 10 from https://dotnet.microsoft.com/download/dotnet/10.0, then run setup again.',
          mbCriticalError, MB_OK, IDOK);
    except
      if not DownloadPage.AbortedByUser then
        SuppressibleMsgBox(AddPeriod(Format('Download failed: %s: %s', [DownloadPage.LastBaseNameOrUrl, GetExceptionMessage])), mbCriticalError, MB_OK, IDOK);
      Result := False;
    end;
  finally
    DownloadPage.Hide;
  end;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := '';
  if InstalledVersion <> '' then Result := 'Update FanPilot ' + InstalledVersion + ' to {#AppVersion}' + NewLine + NewLine
  else if LegacyInstall then Result := 'Update the existing FanPilot installation to {#AppVersion}' + NewLine + NewLine;
  if NeedRuntimes then Result := Result + 'Download and install the .NET 10 runtime' + NewLine + NewLine;
  Result := Result + MemoDirInfo + NewLine + NewLine + 'Service:' + NewLine + Space + SvcName + ' (starts automatically, runs as LocalSystem)';
  if MemoTasksInfo <> '' then Result := Result + NewLine + NewLine + MemoTasksInfo;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  StopFanPilot;
end;

procedure CurStepChanged(CurStep: TSetupStep);
begin
  if CurStep <> ssPostInstall then exit;
  if WizardIsTaskSelected('pawnio') then InstallPawnIO;
  SetStatus('Registering the FanPilot service...');
  ConfigureService;
  StartService;
end;

function GetCustomSetupExitCode: Integer;
begin
  if ServiceNotReady then Result := ExitServiceNotReady else Result := 0;
end;

// ---------------------------------------------------------------- uninstall events

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
begin
  if CurUninstallStep = usUninstall then
  begin
    Purge := HasParam('/PURGE');
    if not Purge and not UninstallSilent then
      Purge := SuppressibleMsgBox('Also delete FanPilot''s settings, fan profiles and history?' + #13#10#13#10 +
        'Choose No to keep them for a later reinstall.', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES;
    StopFanPilot;
    if ServiceExists then Nssm('remove ' + SvcName + ' confirm');
    if ServiceExists then Sc('delete ' + SvcName);
    if not IsTest then RegDeleteValue(HKCU, RunKey, 'FanPilot');
  end;
  if CurUninstallStep = usPostUninstall then
  begin
    if Purge then
    begin
      DelTree(ExpandConstant('{commonappdata}\{#DataName}'), True, True, True);
      if not IsTest then DelTree(ExpandConstant('{localappdata}\FanPilot'), True, True, True);
    end;
  end;
end;
