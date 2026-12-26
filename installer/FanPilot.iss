; ============================================================================
;  FanPilot installer (Inno Setup 6.6 or later). tools\build.ps1 publishes the app and compiles this.
;
;  One setup program installs, upgrades (when it is newer than what is installed), repairs or
;  uninstalls FanPilot, with the wizard or from the command line. Versions before 2.0.0 have to be uninstalled first (see OldestUpgrade):
;
;    FanPilot-Setup.exe                                    wizard
;    FanPilot-Setup.exe /VERYSILENT /SUPPRESSMSGBOXES      install or upgrade, no UI
;    FanPilot-Setup.exe /UNINSTALL [/VERYSILENT] [/PURGE]  uninstall (/PURGE also deletes settings and history)
;    other switches: /NOTRAY /ALLOWDOWNGRADE /DIR="path" /MERGETASKS="!pawnio,!startup" /LOG="file"
;
;  Exit codes: 0 done, 1 could not start (e.g. a newer version is installed), 2 cancelled,
;  10 installed but the service did not answer within two minutes, others as documented by Inno Setup.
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

; Older ones had folders that others could write to. Nothing in those can be trusted, so they are not upgraded.
#define OldestUpgrade "2.0.0"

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
; Stopping halfway would leave a mix of two versions.
AllowCancelDuringInstall=no
VersionInfoVersion={#AppVersion}
VersionInfoDescription={#AppTitle} Setup
DefaultDirName={autopf}\{#AppTitle}
DisableProgramGroupPage=yes
DisableDirPage=auto
DisableWelcomePage=no
UsePreviousAppDir=yes
UsePreviousTasks=yes
PrivilegesRequired=admin
ArchitecturesAllowed=x64os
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
SetupMutex=Global\{#AppTitle}Setup
ShowLanguageDialog=no

[Messages]
WelcomeLabel2=This installs [name/ver] on your computer: a background service that reads every sensor, logs history and drives your fans, and a tray icon with the dashboard.%n%nYour fans stay on BIOS control until you change them.

[Tasks]
#if Variant == ""
; Only the first time (see SetStartWithWindows): later it is a setting of the tray icon, which an update must not undo.
Name: startup; Description: "Show the FanPilot tray icon when I sign in"; Check: not Upgrading
Name: desktopicon; Description: "Create a desktop shortcut"; Flags: unchecked
#endif
Name: pawnio; Description: "Install the PawnIO driver (needed for the CPU temperature, motherboard sensors and fan headers)"; Check: not PawnIOInstalled

[UninstallDelete]
; Updates downloaded by the service.
Type: filesandordirs; Name: "{app}\updates"
; Written by NSSM.
Type: filesandordirs; Name: "{app}\logs"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Excludes: "nssm.exe,*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs; AfterInstall: RememberFile
Source: "{#NssmExe}"; DestDir: "{app}"; Flags: ignoreversion
; For stopping the service before anything is installed.
Source: "{#NssmExe}"; Flags: dontcopy

#if Variant == ""
[Icons]
Name: "{autoprograms}\FanPilot"; Filename: "{app}\FanPilot.exe"; Comment: "Temperatures, fans and history"
Name: "{autodesktop}\FanPilot"; Filename: "{app}\FanPilot.exe"; Comment: "Temperatures, fans and history"; Tasks: desktopicon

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
  // Where Windows notes that a user turned a start entry off, for example in Task Manager.
  ApprovedKey = 'Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run';
  EventKey = 'SYSTEM\CurrentControlSet\Services\EventLog\Application\NSSM';
  ExitServiceNotReady = 10;

var
  InstalledVersion: String;  // from a previous run of this installer; '' if none
  ServiceNotReady: Boolean;
  FolderOpen: Boolean;
  Answered: Boolean;
  SetAside: String;          // where the settings of an unprotected data folder are now
  ProgramAside: String;      // the same for the program folder
  Purge: Boolean;
  DownloadPage: TDownloadWizardPage;
  NewFiles: TStringList;     // what this setup installed
  NssmInstalled: Boolean;    // the one in the program folder is the one from this setup
  MustStart: Boolean;        // the service was stopped and not started again yet
  TrayWasOpen: Boolean;      // this user's tray icon was closed

procedure ExitProcess(uExitCode: Cardinal); external 'ExitProcess@kernel32.dll stdcall';
function SetVariable(Name: String; NoValue: Cardinal): Boolean; external 'SetEnvironmentVariableW@kernel32.dll stdcall';
function ChangeVariable(Name, Value: String): Boolean; external 'SetEnvironmentVariableW@kernel32.dll stdcall';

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
  if IsUninstaller then Result := RunHidden(ExpandConstant('{app}\nssm.exe'), Params)
  else
  begin
    if not FileExists(ExpandConstant('{tmp}\nssm.exe')) then ExtractTemporaryFile('nssm.exe');
    // Never for "install": the service would run the copy in the temporary folder.
    if NssmInstalled then Result := RunHidden(ExpandConstant('{app}\nssm.exe'), Params)
    else Result := RunHidden(ExpandConstant('{tmp}\nssm.exe'), Params);
  end;
end;

// Users can set variables for all their programs, and some make a program load a DLL, such as COR_PROFILER_PATH or COMPLUS_InstallRoot.
// Nothing of that may get into what setup runs as administrator, so only the usual variables of Windows stay, with their usual values.
procedure IgnoreUserVariables;
var
  Lines: TArrayOfString;
  Name, ListFile: String;
  I, Code: Integer;
begin
  ListFile := ExpandConstant('{tmp}\variables.txt');
  if Exec(ExpandConstant('{sys}\cmd.exe'), '/D /C set >"' + ListFile + '"', '', SW_HIDE, ewWaitUntilTerminated, Code) and LoadStringsFromFile(ListFile, Lines) then
    for I := 0 to GetArrayLength(Lines) - 1 do
    begin
      Name := Copy(Lines[I], 1, Pos('=', Lines[I]) - 1);
      if (Name <> '') and (Pos('|' + Uppercase(Name) + '|', '|ALLUSERSPROFILE|APPDATA|COMMONPROGRAMFILES|COMMONPROGRAMFILES(X86)|COMMONPROGRAMW6432|COMPUTERNAME|HOMEDRIVE|HOMEPATH|' +
        'LOCALAPPDATA|LOGONSERVER|NUMBER_OF_PROCESSORS|OS|PROCESSOR_ARCHITECTURE|PROCESSOR_ARCHITEW6432|PROCESSOR_IDENTIFIER|PROCESSOR_LEVEL|PROCESSOR_REVISION|PROGRAMFILES|' +
        'PROGRAMFILES(X86)|PROGRAMW6432|PUBLIC|SESSIONNAME|SYSTEMDRIVE|TEMP|TMP|USERDOMAIN|USERNAME|USERPROFILE|') = 0) then SetVariable(Name, 0);
    end
  else
    RaiseException('The environment variables could not be read.');
  DeleteFile(ListFile);
  ChangeVariable('SystemRoot', ExpandConstant('{win}'));
  ChangeVariable('windir', ExpandConstant('{win}'));
  ChangeVariable('ComSpec', ExpandConstant('{sys}\cmd.exe'));
  ChangeVariable('ProgramData', ExpandConstant('{commonappdata}'));
  ChangeVariable('PATHEXT', '.COM;.EXE;.BAT;.CMD');
  ChangeVariable('Path', ExpandConstant('{sys};{win};{sys}\Wbem;{sys}\WindowsPowerShell\v1.0'));
end;

// Runs a PowerShell command with the modules of Windows only. No double quotes in it.
function PowerShell(const Command: String): Integer;
begin
  Result := RunHidden(ExpandConstant('{sys}\WindowsPowerShell\v1.0\powershell.exe'),
    '-NoProfile -NonInteractive -ExecutionPolicy Bypass -Command "$env:PSModulePath = $PSHOME + ''\Modules''; ' + Command + '"');
end;

// Runs checks and says whether they all passed. Any error counts as "no": without "Stop", PowerShell would go on after it to the end.
function PowerShellCheck(const Command: String): Boolean;
begin
  Result := PowerShell('$ErrorActionPreference = ''Stop''; ' + Command + '; exit 77') = 77;
end;

// A PowerShell string literal. Typographic quotes end one too.
function Quoted(S: String): String;
begin
  StringChangeEx(S, '''', '''''', True);
  StringChangeEx(S, #$2018, #$2018#$2018, True);
  StringChangeEx(S, #$2019, #$2019#$2019, True);
  StringChangeEx(S, #$201A, #$201A#$201A, True);
  StringChangeEx(S, #$201B, #$201B#$201B, True);
  Result := '''' + S + '''';
end;

function Upgrading: Boolean;
begin
  Result := InstalledVersion <> '';
end;

function ServiceExists: Boolean;
begin
  Result := Sc('query ' + SvcName) = 0;
end;

function ServiceStopped: Boolean;
begin
  Result := RunHidden(ExpandConstant('{cmd}'), '/D /C ' + // /D: without the commands that the user can have cmd run first
     ExpandConstant('{sys}\sc.exe') + ' query ' + SvcName +
    ' | ' + ExpandConstant('{sys}\find.exe') + ' "STOPPED" >nul') = 0;
end;

function PawnIOInstalled: Boolean;
begin
  Result := RegKeyExists(HKLM64, 'SYSTEM\CurrentControlSet\Services\PawnIO');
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

// The newest installed release (no preview) of a part of .NET 10, or ''. TestFile tells a real one from an empty folder.
function RuntimeVersion(const Name, TestFile: String): String;
var
  FindRec: TFindRec;
  Dir: String;
begin
  Result := '';
  Dir := ExpandConstant('{commonpf64}\dotnet\shared\' + Name + '\');
  if not FindFirst(Dir + '10.*', FindRec) then exit;
  try
    repeat
      if (Pos('-', FindRec.Name) = 0) and FileExists(Dir + FindRec.Name + '\' + TestFile) then
        if (Result = '') or (CompareVersions(FindRec.Name, Result) > 0) then Result := FindRec.Name;
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

function NeedAspNet: Boolean;
begin
  Result := RuntimeVersion('Microsoft.AspNetCore.App', 'Microsoft.AspNetCore.dll') = '';
end;

// The desktop runtime brings the basic runtime with it, which must be at least as new as the two parts that build on it.
// The ASP.NET Core one doesn't, so a newly downloaded one needs a newly downloaded desktop runtime too.
function NeedDesktop: Boolean;
var
  Basic, Asp, Desktop: String;
begin
  Basic := RuntimeVersion('Microsoft.NETCore.App', 'hostpolicy.dll');
  Asp := RuntimeVersion('Microsoft.AspNetCore.App', 'Microsoft.AspNetCore.dll');
  Desktop := RuntimeVersion('Microsoft.WindowsDesktop.App', 'PresentationFramework.dll');
  Result := (Asp = '') or (Desktop = '') or (Basic = '') or (CompareVersions(Basic, Asp) < 0) or (CompareVersions(Basic, Desktop) < 0);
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
    // The tray runs as the signed-in user, so its program does not need more rights than that either. The uninstaller can't start it
    // that way, and without the .NET runtime it would wait for an answer to an error message: there the tray is ended below.
    if not IsUninstaller then
    begin
      if not ExecAsOriginalUser(App + '\FanPilot.exe', '--exit', '', SW_HIDE, ewWaitUntilTerminated, I) then Log('The tray icon could not be closed')
      else if I = 100 then TrayWasOpen := True;
      Sleep(1500);
    end;
  end;
  if ServiceExists then
  begin
    MustStart := not IsUninstaller and not ServiceStopped;
    Nssm('stop ' + SvcName);
    for I := 1 to 30 do
    begin
      if ServiceStopped then break;
      Sleep(1000);
    end;
  end;
  // Anything still running from this folder (e.g. another user's tray, or the settings window of NSSM).
  PowerShell('Get-Process FanPilot,FanPilot.Service,nssm -ErrorAction SilentlyContinue | ' +
    'Where-Object { $_.Path -and $_.Path.StartsWith(' + Quoted(AddBackslash(App)) + ', 1) } | Stop-Process -Force; exit 0'); // 1: any letter case
  if IsUninstaller and not IsTest then Sleep(1500); // its browser window closes by itself
end;

// ---------------------------------------------------------------- folder permissions

// The service runs with full rights on what is in the program and the data folder, so only administrators may change them, and that
// must have been so from the start: whoever could write to a folder before may have left something in it, and keeps the access of a
// folder or file that is still open. So setup never repairs a folder. It uses the ones it made itself, and otherwise makes a new one.

function IsLink(const Path: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := FindFirst(Path, FindRec);
  if not Result then exit;
  FindClose(FindRec);
  Result := FindRec.Attributes and $400 <> 0;
end;

// Exactly as NewFolder leaves it: from an administrator, and nobody else may change anything.
function IsSecured(const Dir: String): Boolean;
begin
  Result := not IsLink(Dir) and PowerShellCheck('$a = Get-Acl -LiteralPath ' + Quoted(Dir) + '; $sid = [Security.Principal.SecurityIdentifier]; $admins = ''S-1-5-32-544'', ''S-1-5-18''; ' +
    'if ($a.GetOwner($sid).Value -notin $admins -or -not $a.AreAccessRulesProtected) { exit 1 }; ' +
    'foreach ($r in $a.GetAccessRules($true, $true, $sid)) { if ($r.IdentityReference.Value -notin $admins -and ([int]$r.FileSystemRights -band -bnot 0x1200A9) -ne 0) { exit 1 } }') and DirExists(Dir);
end;

// Makes the folder with its permissions in one step. If somebody else is faster, it is theirs, and that shows in the owner.
// Administrators, SYSTEM: everything. Users: read and run. Who made a file (OW) gets no special rights by that.
function NewFolder(const Dir: String): Boolean;
begin
  ForceDirectories(ExtractFileDir(Dir));
  Result := PowerShellCheck('$s = New-Object Security.AccessControl.DirectorySecurity; ' +
    '$s.SetSecurityDescriptorSddlForm(''O:BAG:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)(A;OICI;RC;;;OW)''); ' +
    '[void][IO.Directory]::CreateDirectory(' + Quoted(Dir) + ', $s)') and IsSecured(Dir);
  if not Result then Log('Could not make a protected folder ' + Dir);
end;

// Whoever may rename a folder above the program folder can put another one in its place, with a program that the service then starts
// with full rights. So setup makes the missing ones as protected as the program folder itself, and checks the others.
function MakeParents(const Dir: String): Boolean;
begin
  Result := PowerShellCheck('$s = New-Object Security.AccessControl.DirectorySecurity; ' +
    '$s.SetSecurityDescriptorSddlForm(''O:BAG:BAD:PAI(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)(A;OICI;0x1200a9;;;BU)(A;OICI;RC;;;OW)''); ' +
    '$p = [IO.Path]::GetDirectoryName(' + Quoted(Dir) + '); $todo = @(); ' +
    'while ($p -and -not [IO.Directory]::Exists($p)) { $todo = @($p) + $todo; $p = [IO.Path]::GetDirectoryName($p) }; ' +
    'foreach ($x in $todo) { [void][IO.Directory]::CreateDirectory($x, $s) }');
  if not Result then Log('Could not make the folders above ' + Dir);
end;

// Only administrators (and Windows itself) may rename, delete or change the folders above it. A drive's top folder can't be renamed.
// The same test as ParentsSafe in AppPaths.cs.
function ParentsSafe(const Dir: String): Boolean;
begin
  Result := PowerShellCheck('$sid = [Security.Principal.SecurityIdentifier]; ' +
    '$admins = ''S-1-5-32-544'', ''S-1-5-18'', ''S-1-5-80-956008885-3418522649-1831038044-1853292631-2271478464'', ''S-1-3-4''; ' +
    '$d = [IO.Directory]::GetParent(' + Quoted(Dir) + '); ' +
    'while ($d) { if ($d.Exists) { $root = -not $d.Parent; $a = $d.GetAccessControl(); ' +
      'if ((-not $root -and ([int]$d.Attributes -band 0x400)) -or $a.GetOwner($sid).Value -notin $admins) { exit 1 }; ' +
      '$bad = 0x100C0040; if (-not $root) { $bad = $bad -bor 0x10000 }; ' +
      'foreach ($r in $a.GetAccessRules($true, $true, $sid)) { if ([int]$r.AccessControlType -eq 0 -and -not ([int]$r.PropagationFlags -band 2) -and ' +
        '$r.IdentityReference.Value -notin $admins -and ([int64]$r.FileSystemRights -band $bad) -ne 0) { exit 1 } } }; ' +
    '$d = $d.Parent }');
  if not Result then Log('Users who are not administrators may rename or change a folder above ' + Dir);
end;

function UnsafeParents(const Dir: String): String;
begin
  Result := 'Users without administrator rights can rename or change a folder above ' + Dir + '. FanPilot''s service runs with full rights, so they could replace it and get these rights too.' + #13#10#13#10 +
    'Install FanPilot in Program Files, or in a new folder at the top of a drive, such as D:\FanPilot.';
end;

// Any other folder with this name is moved aside as it is, without looking into it.
function SecureFolder(const Dir: String; var Aside: String): Boolean;
var
  I: Integer;
begin
  Result := False;
  FolderOpen := False;
  Aside := '';
  if DirExists(Dir) or FileExists(Dir) then
  begin
    if IsSecured(Dir) then begin Result := True; exit; end;
    Aside := Dir + '.old-' + GetDateTimeString('yyyymmddhhnnss', #0, #0);
    Log(Format('%s was not made by this setup: moving it to %s', [Dir, Aside]));
    for I := 1 to 10 do
    begin
      if RenameFile(Dir, Aside) then break;
      Sleep(1000);
    end;
    if DirExists(Dir) or FileExists(Dir) then begin FolderOpen := True; exit; end;
  end;
  Result := NewFolder(Dir);
  if not Result and (Aside <> '') and not DirExists(Dir) then RenameFile(Aside, Dir); // as it was
end;

function PortFromSettings: Integer;
var
  Json: AnsiString;
  S: String;
  P, I: Integer;
begin
  Result := 47815;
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

// The service writes down which port it uses: another one than in the settings when that was taken.
function ReadPort: Integer;
var
  S: AnsiString;
begin
  if FixedPort <> 0 then Result := FixedPort
  else if LoadStringFromFile(ExpandConstant('{commonappdata}\{#DataName}\port.txt'), S) then Result := StrToIntDef(Trim(String(S)), PortFromSettings)
  else Result := PortFromSettings;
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
    if Status = 200 then Answered := True;
    Result := (Status = 200) and (Pos('"ready":true', Body) > 0);
  except
    Result := False;
  end;
end;

function TickCount: Cardinal; external 'GetTickCount@kernel32.dll stdcall';

// Longer when the service answers but is still looking for hardware, which it gives up after 3 minutes itself.
function WaitReady(Seconds: Integer): Boolean;
var
  Start: Cardinal;
begin
  Answered := False;
  Start := TickCount;
  repeat
    Result := ServiceReady(ReadPort);
    if Result then exit;
    Sleep(500);
    if Answered then Seconds := 200;
  until TickCount - Start >= Cardinal(Seconds) * 1000; // a request that gets no answer takes seconds itself
end;

procedure SetStatus(const Text: String);
begin
  Log(Text);
  WizardForm.StatusLabel.Caption := Text;
  WizardForm.FilenameLabel.Caption := '';
  WizardForm.Refresh;
end;

// ---------------------------------------------------------------- program files

procedure RememberFile;
begin
  if NewFiles = nil then NewFiles := TStringList.Create;
  NewFiles.Add(Lowercase(ExpandConstant(CurrentFileName)));
end;

// Deletes files of an older version, but only in the folders that hold nothing else.
procedure DeleteOldFiles(const Dir: String; Everything: Boolean);
var
  FindRec: TFindRec;
  Path: String;
begin
  if not FindFirst(Dir + '\*', FindRec) then exit;
  try
    repeat
      Path := Dir + '\' + FindRec.Name;
      if (FindRec.Name = '.') or (FindRec.Name = '..') then
      else if FindRec.Attributes and FILE_ATTRIBUTE_DIRECTORY <> 0 then
      begin
        if Everything or (CompareText(FindRec.Name, 'wwwroot') = 0) or (CompareText(FindRec.Name, 'runtimes') = 0) then
        begin
          DeleteOldFiles(Path, True);
          RemoveDir(Path); // only when it is empty
        end;
      end
      else if Everything and (NewFiles.IndexOf(Lowercase(Path)) < 0) then
      begin
        Log('Deleting the old file ' + Path);
        DeleteFile(Path);
      end;
    until not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

// Not in [Registry]: with another administrator's password at the Windows prompt, that would be the administrator's sign-in.
procedure SetStartWithWindows;
var
  Code: Integer;
begin
  if IsTest or Upgrading then exit; // later it is a setting of the tray icon, which an update must not undo
  if WizardIsTaskSelected('startup') then
  begin
    ExecAsOriginalUser(ExpandConstant('{sys}\reg.exe'), 'delete "HKCU\' + ApprovedKey + '" /v FanPilot /f', '', SW_HIDE, ewWaitUntilTerminated, Code);
    ExecAsOriginalUser(ExpandConstant('{sys}\reg.exe'), 'add "HKCU\' + RunKey + '" /v FanPilot /t REG_SZ /d "\"' + ExpandConstant('{app}\FanPilot.exe') + '\" --background" /f', '', SW_HIDE, ewWaitUntilTerminated, Code);
  end
  else
    ExecAsOriginalUser(ExpandConstant('{sys}\reg.exe'), 'delete "HKCU\' + RunKey + '" /v FanPilot /f', '', SW_HIDE, ewWaitUntilTerminated, Code);
  Log(Format('Start with Windows: %d', [Code]));
end;

// ---------------------------------------------------------------- service

// The program Windows starts for the service: the NSSM of this installation, quoted because of the space in "Program Files".
function SetServiceProgram: Boolean;
var
  Wanted, Path: String;
begin
  Wanted := '"' + ExpandConstant('{app}') + '\nssm.exe"';
  Sc('config ' + SvcName + ' binPath= "\"' + ExpandConstant('{app}') + '\nssm.exe\""');
  Result := RegQueryStringValue(HKLM64, 'SYSTEM\CurrentControlSet\Services\' + SvcName, 'ImagePath', Path) and (CompareText(Path, Wanted) = 0);
  if not Result then Log('The service runs ' + Path + ' instead of ' + Wanted);
end;

procedure ConfigureService;
var
  App, Logs, Exe, Args: String;
begin
  App := ExpandConstant('{app}');
  // Not in the data folder: NSSM doesn't start the service without its log, and the service makes a new data folder when that was deleted.
  Logs := App + '\logs';
  ForceDirectories(Logs);
  Exe := App + '\FanPilot.Service.exe';
  if not ServiceExists then Nssm(Format('install %s "%s"', [SvcName, Exe]));
  if not SetServiceProgram then
    SuppressibleMsgBox('The FanPilot service could not be registered completely. Restart the PC and run setup again.', mbError, MB_OK, IDOK);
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
  DeleteFile(ExpandConstant('{commonappdata}\{#DataName}\port.txt')); // from the run before
  MustStart := False;
  Nssm('start ' + SvcName);
  if WaitReady(60) then exit;
  if not Answered then
  begin
    Log('The service did not answer; retrying without a console window.');
    Nssm('stop ' + SvcName);
    Nssm('set ' + SvcName + ' AppNoConsole 1');
    Nssm('start ' + SvcName);
    if WaitReady(60) then exit;
  end;
  ServiceNotReady := True;
  SuppressibleMsgBox('FanPilot is installed, but its service was not ready in time.' + #13#10#13#10 +
    'The log is in ' + ExpandConstant('{app}\logs\service.log') + '.', mbError, MB_OK, IDOK);
end;

procedure InstallPawnIO;
var
  Code: Integer;
begin
  SetStatus('Installing the PawnIO driver...');
  // Not just "winget": that would run whatever has this name in a folder of the user's PATH, as administrator.
  Code := PowerShell('$p = Get-AppxPackage Microsoft.DesktopAppInstaller | Where-Object PublisherId -eq ''8wekyb3d8bbwe'' | Select-Object -Last 1; if (-not $p) { exit 1 }; ' +
    '& (Join-Path $p.InstallLocation ''winget.exe'') install --id namazso.PawnIO -e --source winget --silent --accept-package-agreements --accept-source-agreements --disable-interactivity; exit $LASTEXITCODE');
  if PawnIOInstalled then
    Log('PawnIO installed.')
  else
    SuppressibleMsgBox('The PawnIO driver could not be installed automatically (winget ' + IntToStr(Code) + ').' + #13#10#13#10 +
      'Graphics card and drive sensors work without it. For the CPU temperature, motherboard sensors and fan headers, install it from https://pawnio.eu and restart the FanPilot service.',
      mbInformation, MB_OK, IDOK);
end;

// ---------------------------------------------------------------- uninstall via setup

function RunUninstaller: Integer;
var
  Cmd, Params: String;
  I: Integer;
begin
  Result := 0;
  if not RegQueryStringValue(HKLM64, UninstKey, 'UninstallString', Cmd) then
  begin
    if ServiceExists then begin Log('This installation has no uninstaller.'); Result := 1; end
    else Log('FanPilot is not installed: nothing to uninstall.');
    exit;
  end;
  Params := '/NORESTART';
  if HasParam('/VERYSILENT') then Params := Params + ' /VERYSILENT'
  else if HasParam('/SILENT') then Params := Params + ' /SILENT';
  if HasParam('/SUPPRESSMSGBOXES') then Params := Params + ' /SUPPRESSMSGBOXES';
  if HasParam('/PURGE') then Params := Params + ' /PURGE';
  if not Exec(RemoveQuotes(Cmd), Params, '', SW_SHOW, ewWaitUntilTerminated, Result) then Result := 1;
  // It goes on in a copy of itself, so it is not done yet. With a wizard the user sees when it is, or may cancel it.
  if (Result = 0) and (HasParam('/VERYSILENT') or HasParam('/SILENT')) then
  begin
    for I := 1 to 240 do
    begin
      if not RegKeyExists(HKLM64, UninstKey) then break;
      Sleep(500);
    end;
    Sleep(1000);
    if RegKeyExists(HKLM64, UninstKey) then Result := 1;
  end;
  Log(Format('Uninstaller exited with %d', [Result]));
end;

// ---------------------------------------------------------------- setup events

// Also a service without an uninstall entry, which install.bat (1.2.0 and earlier) made.
function TooOld: Boolean;
begin
  if InstalledVersion = '' then Result := ServiceExists
  else Result := CompareVersions(InstalledVersion, '{#OldestUpgrade}') < 0;
end;

// Uninstalled, but Windows keeps it until every program that looks at it is closed.
function ServiceIsGoing: Boolean;
var
  Flag: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM64, 'SYSTEM\CurrentControlSet\Services\' + SvcName, 'DeleteFlag', Flag) and (Flag = 1);
end;

function InitializeSetup: Boolean;
var
  Cmp, Choice, Code: Integer;
begin
  Result := True;
  IgnoreUserVariables;
  if not RegQueryStringValue(HKLM64, UninstKey, 'DisplayVersion', InstalledVersion) then InstalledVersion := '';

  if HasParam('/UNINSTALL') then
    ExitProcess(RunUninstaller);

  if (InstalledVersion = '') and ServiceIsGoing then
  begin
    Log('The service of the uninstalled version is still marked for deletion.');
    SuppressibleMsgBox('Windows has not finished removing the previous FanPilot. Restart the PC, then run this setup again.', mbError, MB_OK, IDOK);
    Result := False;
    exit;
  end;

  if TooOld then
  begin
    Log('The installed version is too old to be updated.');
    if SuppressibleMsgBox('An older version of FanPilot is installed, which this setup can''t update.' + #13#10#13#10 + 'Uninstall it under Settings > Apps > Installed apps, then install the new version. ' +
      'A version that was installed with install.bat isn''t listed there: run uninstall.bat in its folder as administrator.' + #13#10#13#10 +
      'If FanPilot downloaded this setup, uninstalling deletes it. You can get it again from' + #13#10 + '{#ReleasesUrl}' + #13#10#13#10 +
      'FanPilot then starts with new settings. Open the download page now?', mbError, MB_YESNO, IDNO) = IDYES then
      ShellExecAsOriginalUser('open', '{#ReleasesUrl}', '', '', SW_SHOWNORMAL, ewNoWait, Code);
    Result := False;
    exit;
  end;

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

function WhatItDoes: String;
begin
  case CompareVersions('{#AppVersion}', InstalledVersion) of
    0: Result := 'This installs the same version again.';
    1: Result := 'This updates it to {#AppVersion}.';
  else
    Result := 'This replaces it with the older version {#AppVersion}.';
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
    WizardForm.WelcomeLabel2.Caption := Format('FanPilot %s is installed. %s', [InstalledVersion, WhatItDoes]) + #13#10#13#10 +
      'Your fan profiles, settings and history are kept. The fans return to BIOS control for a few seconds while the service restarts.';
end;

function NeedRuntimes: Boolean;
begin
  Result := NeedAspNet or NeedDesktop;
end;

function InstallRuntime(const FileName, Title: String): Boolean;
var
  Code: Integer;
begin
  DownloadPage.SetText('Installing ' + Title + '...', '');
  // The link always leads to the newest version, so there is no checksum to compare; Microsoft's signature has to do.
  Result := PowerShellCheck('$s = Get-AuthenticodeSignature -LiteralPath ' + Quoted(ExpandConstant('{tmp}\' + FileName)) +
    '; if ($s.Status -ne ''Valid'' -or $s.SignerCertificate.Subject -notmatch ''(^|, )O=Microsoft Corporation(,|$)'') { exit 1 }');
  if not Result then begin Log(FileName + ' is not signed by Microsoft'); exit; end;
  Result := Exec(ExpandConstant('{tmp}\' + FileName), '/install /quiet /norestart', '', SW_HIDE, ewWaitUntilTerminated, Code)
    and ((Code = 0) or (Code = 3010) or (Code = 1638));
  Log(Format('%s installer exited with %d', [Title, Code]));
end;

// Where FanPilot is installed, or ''.
function InstalledFolder: String;
begin
  if not RegQueryStringValue(HKLM64, UninstKey, 'Inno Setup: App Path', Result) then Result := '';
  Result := RemoveBackslashUnlessRoot(Result);
end;

// Setup updates FanPilot where it is. Somewhere else would leave the old files behind, with nothing to remove them.
function Elsewhere(const Dir: String): Boolean;
begin
  Result := (InstalledVersion <> '') and (InstalledFolder <> '') and (CompareText(InstalledFolder, RemoveBackslashUnlessRoot(Dir)) <> 0);
end;

// A folder with other things in it is not for FanPilot alone: it would be moved aside, and updates delete files in it.
function InUse(const Dir: String): Boolean;
var
  FindRec: TFindRec;
begin
  Result := False;
  if (InstalledVersion <> '') and (CompareText(InstalledFolder, RemoveBackslashUnlessRoot(Dir)) = 0) then exit;
  // Left behind by an installation that is gone.
  if CompareText(ExpandConstant('{commonpf64}\{#AppTitle}'), RemoveBackslashUnlessRoot(Dir)) = 0 then exit;
  if not FindFirst(Dir + '\*', FindRec) then exit;
  try
    repeat
      Result := (FindRec.Name <> '.') and (FindRec.Name <> '..');
    until Result or not FindNext(FindRec);
  finally
    FindClose(FindRec);
  end;
end;

function CheckFolder: Boolean;
var
  Dir: String;
begin
  Result := False;
  Dir := RemoveBackslashUnlessRoot(WizardDirValue);
  if InUse(Dir) then
  begin
    WizardForm.DirEdit.Text := AddBackslash(Dir) + '{#AppTitle}';
    SuppressibleMsgBox('That folder already contains other files. FanPilot needs a folder of its own, so setup suggests ' + WizardForm.DirEdit.Text + '.', mbInformation, MB_OK, IDOK);
    exit;
  end;
  if not ParentsSafe(Dir) then
  begin
    SuppressibleMsgBox(UnsafeParents(Dir), mbError, MB_OK, IDOK);
    exit;
  end;
  Result := (Pos(Lowercase(AddBackslash(ExpandConstant('{commonpf64}'))), Lowercase(AddBackslash(Dir))) = 1) or
    (SuppressibleMsgBox('FanPilot''s service runs with full rights. Outside of Program Files, other programs may be able to replace the folder and get these rights too.' + #13#10#13#10 +
      'Install there anyway?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDYES) = IDYES);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  Asp, Desktop: Boolean;
begin
  Result := True;
  if CurPageID = wpSelectDir then begin Result := WizardSilent or CheckFolder; exit; end;
  if (CurPageID <> wpReady) or not NeedRuntimes then exit;
  Asp := NeedAspNet;
  Desktop := NeedDesktop;
  DownloadPage.Clear;
  if Asp then
    DownloadPage.Add('https://aka.ms/dotnet/10.0/aspnetcore-runtime-win-x64.exe', 'aspnetcore-runtime.exe', '');
  if Desktop then
    DownloadPage.Add('https://aka.ms/dotnet/10.0/windowsdesktop-runtime-win-x64.exe', 'windowsdesktop-runtime.exe', '');
  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
      if Asp then
        Result := InstallRuntime('aspnetcore-runtime.exe', 'ASP.NET Core Runtime 10');
      if Result and Desktop then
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
  if InstalledVersion <> '' then Result := 'FanPilot ' + InstalledVersion + ' is installed. ' + WhatItDoes + NewLine + NewLine;
  if NeedRuntimes then Result := Result + 'Download and install the .NET 10 runtime' + NewLine + NewLine;
  Result := Result + MemoDirInfo + NewLine + NewLine + 'Service:' + NewLine + Space + SvcName + ' (starts automatically, runs as LocalSystem)';
  if MemoTasksInfo <> '' then Result := Result + NewLine + NewLine + MemoTasksInfo;
end;

// Leave an existing installation running: the fans should not stay without it.
procedure StartAgain;
var
  Code: Integer;
begin
  if not MustStart then exit;
  MustStart := False;
  Sc('start ' + SvcName);
  if not IsTest and not HasParam('/NOTRAY') then ExecAsOriginalUser(ExpandConstant('{app}\FanPilot.exe'), '--background', '', SW_SHOWNORMAL, ewNoWait, Code);
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  App, Data, Failed: String;
begin
  Result := '';
  App := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  Data := ExpandConstant('{commonappdata}\{#DataName}');
  if Elsewhere(App) then
  begin
    Result := 'FanPilot is installed in ' + InstalledFolder + ' and is updated there. To move it, uninstall it first; your settings and history are kept.';
    exit;
  end;
  if InUse(App) then
  begin
    Result := App + ' already contains other files. FanPilot needs a folder of its own.';
    exit;
  end;
  if not MakeParents(App) then
  begin
    Result := 'Setup could not make the folders for ' + App + '.';
    exit;
  end;
  if not ParentsSafe(App) then
  begin
    Result := UnsafeParents(App);
    exit;
  end;
  StopFanPilot;
  if not SecureFolder(App, ProgramAside) then Failed := App
  else if not SecureFolder(Data, SetAside) then Failed := Data
  else
  begin
    if SetAside <> '' then
      SuppressibleMsgBox('The settings folder of an earlier FanPilot, or one that another program made, was found. Others could change it, so FanPilot does not use it and starts with new settings.' + #13#10#13#10 +
        'It is now ' + SetAside + '. You can delete it.', mbInformation, MB_OK, IDOK);
    exit;
  end;
  // The program folder was replaced already: put the installed version back.
  if (Failed = Data) and (ProgramAside <> '') and RemoveDir(App) then RenameFile(ProgramAside, App);
  if FolderOpen and (Failed = App) and (Pos(Lowercase(AddBackslash(App)), Lowercase(ExpandConstant('{srcexe}'))) = 1) then
    Result := 'Setup needs to replace the folder ' + App + ' by a protected one, but it was started from there. ' +
      'Download FanPilot-Setup.exe from {#ReleasesUrl} and run that.'
  else if FolderOpen then
    Result := 'Setup needs to replace the folder ' + Failed + ' by a protected one, but a program is using it. ' +
      'Close programs that have a file or a window open there, then run setup again.'
  else
    Result := 'Setup could not make the folder ' + Failed + ' so that other programs can''t change it. FanPilot runs with full rights, so it is not installed there.' + #13#10#13#10 +
      'The folder must be on an NTFS drive, and PowerShell must not be restricted on this PC.';
  StartAgain;
end;

// Setup failed after the service was stopped.
procedure DeinitializeSetup;
var
  App: String;
begin
  // The program folder was replaced, but the new one was not completed: put the installed version back.
  if (ProgramAside <> '') and not NssmInstalled and DirExists(ProgramAside) then
  begin
    App := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
    DelTree(App, True, True, True);
    if DirExists(App) or not RenameFile(ProgramAside, App) then Log('The installed version is still in ' + ProgramAside);
  end;
  StartAgain;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Code: Integer;
begin
  // "Open FanPilot" was left out after an update: the tray icon that was there comes back anyway. A second start does nothing.
  if (CurStep = ssDone) and TrayWasOpen and not WizardSilent and not IsTest and not HasParam('/NOTRAY') then
    ExecAsOriginalUser(ExpandConstant('{app}\FanPilot.exe'), '--background', '', SW_SHOWNORMAL, ewNoWait, Code);
  if CurStep <> ssPostInstall then exit;
  NssmInstalled := True;
  if NewFiles <> nil then DeleteOldFiles(ExpandConstant('{app}'), False);
#if Variant == ""
  SetStartWithWindows;
#endif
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

function InitializeUninstall: Boolean;
begin
  IgnoreUserVariables;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  EventFile: String;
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
    // NSSM notes for Windows' event log where its texts are. Another NSSM on this PC may have done so too.
    if RegQueryStringValue(HKLM64, EventKey, 'EventMessageFile', EventFile) and (CompareText(EventFile, ExpandConstant('{app}\nssm.exe')) = 0) then
      RegDeleteKeyIncludingSubkeys(HKLM64, EventKey);
    if not IsTest then
    begin
      RegDeleteValue(HKCU, RunKey, 'FanPilot');
      RegDeleteValue(HKCU, ApprovedKey, 'FanPilot');
    end;
  end;
  if CurUninstallStep = usPostUninstall then
  begin
    RemoveDir(ExpandConstant('{app}')); // only if empty; made by NewFolder, so the uninstaller doesn't do it
    if Purge then
    begin
      DelTree(ExpandConstant('{commonappdata}\{#DataName}'), True, True, True);
      if not IsTest then DelTree(ExpandConstant('{localappdata}\FanPilot'), True, True, True);
    end;
  end;
end;
