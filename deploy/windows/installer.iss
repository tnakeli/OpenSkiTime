#ifndef AppVersion
  #error AppVersion must be supplied by Package-Windows.ps1
#endif
#ifndef SourceDir
  #error SourceDir must be supplied by Package-Windows.ps1
#endif

[Setup]
AppId={{BB6E9B20-468B-42C2-B7B4-3CA02CDD9A6E}
AppName=OpenSkiTime
AppVersion={#AppVersion}
AppVerName=OpenSkiTime {#AppVersion}
AppPublisher=OpenSkiTime contributors
AppPublisherURL=https://openskiti.me
AppSupportURL=https://github.com/tnakeli/OpenSkiTime/issues
AppUpdatesURL=https://openskiti.me/download/
VersionInfoVersion={#AppNumericVersion}
; The desktop updater checks the full release version (including any pre-release label) here.
VersionInfoProductTextVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\OpenSkiTime
DefaultGroupName=OpenSkiTime
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir={#OutputDir}
OutputBaseFilename=OpenSkiTime-{#AppVersion}-win-x64-setup
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
SetupIconFile=../../assets/icons/openskitime.ico
UninstallDisplayIcon={app}\OpenSkiTime.Desktop.exe
LicenseFile={#SourceDir}\LICENSE.txt
InfoBeforeFile={#SourceDir}\NOTICE.txt
CloseApplications=yes
; The MCP process may stay open in the client. Move its single file before replacing it.
CloseApplicationsFilterExcludes=openskitime.exe
RestartApplications=no
SetupLogging=no
MinVersion=10.0.22000
#ifdef SignInstaller
; Package-Windows.ps1 -SignTool defines the "ssign" command. Inno Setup signs the uninstaller while
; compiling (it cannot be signed afterwards inside setup.exe) and then the finished installer.
SignTool=ssign
SignedUninstaller=yes
#endif

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a desktop shortcut"; GroupDescription: "Shortcuts:"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; Excludes: "\Cli\openskitime.exe"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "{#SourceDir}\Cli\openskitime.exe"; DestDir: "{app}\Cli"; Flags: ignoreversion; BeforeInstall: PrepareCli

[Icons]
Name: "{group}\OpenSkiTime"; Filename: "{app}\OpenSkiTime.Desktop.exe"
Name: "{autodesktop}\OpenSkiTime"; Filename: "{app}\OpenSkiTime.Desktop.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\OpenSkiTime.Desktop.exe"; Description: "Launch OpenSkiTime"; Flags: nowait postinstall skipifsilent
; An update started from the desktop (/UPDATE=1) restarts it after a successful installation only.
Filename: "{app}\OpenSkiTime.Desktop.exe"; Parameters: "--after-update"; Flags: nowait; Check: IsUpdate

; No uninstall deletion rules: event files and user preferences are never removed.

[Code]
const
  SYNCHRONIZE = $00100000;
  WAIT_OBJECT_0 = 0;
  UpdateWaitMilliseconds = 60000;

var
  PreviousCli: String;
  CliPath: String;

// Remove only our own renamed executables. A client may still hold one from an earlier update.
procedure CleanOldCli;
var
  Found: TFindRec;
  Path: String;
begin
  if FindFirst(CliPath + '.previous-*', Found) then
  try
    repeat
      Path := ExtractFilePath(CliPath) + Found.Name;
      if FileExists(Path) and (Length(Path) = Length(CliPath + '.previous-') + 64 + 4) then
      try
        if Copy(Path, Length(CliPath + '.previous-') + 1, 64) = GetSHA256OfFile(Path) then
          DeleteFile(Path);
      except
        Log('An earlier CLI is still in use.');
      end;
    until not FindNext(Found);
  finally
    FindClose(Found);
  end;
end;

procedure PrepareCli;
var
  Prefix: String;
  Candidate: String;
  Index: Integer;
begin
  CliPath := ExpandConstant('{app}\Cli\openskitime.exe');
  CleanOldCli;
  if not FileExists(CliPath) then
    Exit;
  Prefix := CliPath + '.previous-' + GetSHA256OfFile(CliPath);
  for Index := 1000 to 9999 do
  begin
    Candidate := Prefix + IntToStr(Index);
    if not FileExists(Candidate) then
    begin
      if not RenameFile(CliPath, Candidate) then
        RaiseException('Cannot replace the OpenSkiTime CLI. Close the MCP client and try again.');
      PreviousCli := Candidate;
      Exit;
    end;
  end;
  RaiseException('Cannot reserve a file name for the previous OpenSkiTime CLI.');
end;

procedure DeinitializeSetup;
begin
  if PreviousCli <> '' then
  begin
    if FileExists(CliPath) then
      DeleteFile(PreviousCli)
    else
      RenameFile(PreviousCli, CliPath); // Setup rolled back.
  end;
end;

function OpenProcess(DesiredAccess: Cardinal; InheritHandle: Boolean; ProcessId: Cardinal): THandle;
  external 'OpenProcess@kernel32.dll stdcall';
function WaitForSingleObject(Handle: THandle; Milliseconds: Cardinal): Cardinal;
  external 'WaitForSingleObject@kernel32.dll stdcall';
function CloseHandle(Handle: THandle): Boolean;
  external 'CloseHandle@kernel32.dll stdcall';

function IsUpdate: Boolean;
begin
  Result := ExpandConstant('{param:UPDATE|0}') = '1';
end;

// /WAITPID=<process id>: the desktop that started this update. Setup waits up to 60 s for it to
// exit, so it never replaces files the running application still uses; CloseApplications stays the
// backstop for any other OpenSkiTime window.
function InitializeSetup: Boolean;
var
  ProcessId: Integer;
  Process: THandle;
  Waited: Cardinal;
begin
  Result := True;
  ProcessId := StrToIntDef(ExpandConstant('{param:WAITPID|0}'), 0);
  if ProcessId <= 0 then
    Exit;
  Process := OpenProcess(SYNCHRONIZE, False, ProcessId);
  if Process = 0 then
    Exit; // already exited
  try
    Waited := WaitForSingleObject(Process, UpdateWaitMilliseconds);
  finally
    CloseHandle(Process);
  end;
  if Waited <> WAIT_OBJECT_0 then
  begin
    Log('The process ' + IntToStr(ProcessId) + ' did not exit in time.');
    SuppressibleMsgBox('OpenSkiTime is still running. The update was not installed.', mbError, MB_OK, IDOK);
    Result := False;
  end;
end;
