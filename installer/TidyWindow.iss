; Inno Setup script for TidyWindow. Built by installer/build.ps1 from a self-contained publish folder.
; Written for Inno Setup 7 (it uses 7-only script functions and directives). CI installs 7.1.1 straight from the official GitHub release, with its SHA-256 checked; keep that pin (in .github/workflows) in step with this script.

#define MyAppName "TidyWindow"
#ifndef MyAppVersion
  #define MyAppVersion "0.0.0"
#endif
#define MyAppPublisher "Cosmos-0118"
#define MyAppExeName "TidyWindow.Next.exe"
#define MyAppDataDir "TidyWindow.Next"
#ifndef BuildOutput
  #define BuildOutput "..\artifacts\publish"
#endif

[Setup]
; A different id from the v4.x installer, so the two never treat each other as an upgrade.
AppId={{B7C1D5E2-3F4A-4B6D-9E8C-2A1F0D7B5C93}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
AppPublisherURL=https://github.com/Cosmos-0118/TidyWindow
AppSupportURL=https://github.com/Cosmos-0118/TidyWindow/issues
AppUpdatesURL=https://github.com/Cosmos-0118/TidyWindow/releases
; The version resource of Setup itself, so a downloaded file says what it is under Properties > Details. build.ps1 makes sure the
; version has three parts; the fourth is always 0.
VersionInfoVersion={#MyAppVersion}.0
VersionInfoProductVersion={#MyAppVersion}.0
VersionInfoTextVersion={#MyAppVersion}
VersionInfoProductTextVersion={#MyAppVersion}
VersionInfoCompany={#MyAppPublisher}
VersionInfoProductName={#MyAppName}
VersionInfoDescription={#MyAppName} Setup
VersionInfoCopyright=MIT License
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
OutputBaseFilename=TidyWindow-Setup-{#MyAppVersion}
SetupIconFile=..\src\TidyWindow.Desktop\Assets\Brand\tidywindow.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
LicenseFile=..\LICENSE
Compression=lzma2
SolidCompression=yes
; Setup and its uninstaller are native 64-bit programs, as the two Architectures lines below already say the app is, so there is no WOW64 file system redirection to think about and they get high-entropy ASLR.
SetupArchitecture=x64
; Follows the Windows light or dark setting.
WizardStyle=modern dynamic
; The app itself runs without administrator rights, but its administrator helper (CleanHost\TidyWindow.CleanHost.exe) starts from the
; install folder every time the person approves a Windows prompt. Under Program Files only administrators can change that folder. A
; per-user install puts it under the profile, where any program running as that account could replace the helper before the next
; approved prompt. So the default is an all-users install. The dialog at the start still offers the per-user choice (as does
; /CURRENTUSER on the command line), and the README explains the trade-off.
PrivilegesRequired=admin
PrivilegesRequiredOverridesAllowed=commandline dialog
; x64 Windows, plus Arm64 Windows 11, where x64 programs run through emulation. Arm64 Windows 10 has no x64 emulation, so the app would
; not start there; x64os would turn those PCs away at setup time, but every Arm64 Windows 11 PC with them.
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.19041
; Closes a running TidyWindow (and its helpers) so its files can be replaced during an upgrade. Restart Manager asks each program to close
; with WM_QUERYENDSESSION and WM_ENDSESSION; the app and the Startup guard answer those (the guard leaves its Keep off sweep to the next
; sign-in), so a clean close does not need them killed. RegisterExtraCloseApplicationsResources below names the four programs by path, as
; Restart Manager only finds a program that has one of the files being replaced loaded, and PrepareToInstall ends the guard's tasks and any
; helper still running from the install folder. The app refuses to close while a package operation is running, so Restart Manager may
; report it as still in use; Setup then lets the person retry or go on once the app has been closed by hand. AppMutex is not used: it
; conflicts with CloseApplications, and the app announces its instance through the Windows App SDK (AppInstance), not a named mutex.
CloseApplications=yes
CloseApplicationsFilter=*.exe,*.dll
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "Create a &desktop shortcut"; GroupDescription: "Additional shortcuts:"; Flags: unchecked

[Files]
Source: "{#BuildOutput}\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon; WorkingDir: "{app}"

[Run]
; An upgrade closes the Startup guard so its file can be replaced, and nothing restarts it until the next sign-in. If the person uses Keep off, its task is started again
; here. Nothing happens (and nothing is shown) when there is no such task.
Filename: "{sys}\schtasks.exe"; Parameters: "/Run /TN ""\TidyWindow\Startup Guard"""; Flags: runhidden nowait runasoriginaluser
Filename: "{app}\{#MyAppExeName}"; Description: "Launch {#MyAppName}"; Flags: postinstall skipifsilent nowait runasoriginaluser

[InstallDelete]
; Remove the files of an earlier build so files dropped in a newer version do not linger, but only when the chosen folder is one a
; previous TidyWindow Setup registered. Without the check, a folder picked by mistake (a shared tools folder, say) would be emptied.
Type: filesandordirs; Name: "{app}\*"; Check: AppFolderIsOurs

[Code]
// Looking at and ending programs by the folder they run from. Only plain Windows calls with no structures are used, so nothing here
// depends on how a structure is laid out in a 32-bit or 64-bit program. A program with the right name that runs from somewhere else (a
// development build, say) is never touched.
const
  PROCESS_TERMINATE = $0001;
  PROCESS_QUERY_LIMITED_INFORMATION = $1000;
  MaxProcessIds = 8192;

function K32EnumProcesses(var ProcessIds: DWORD; Size: DWORD; var BytesReturned: DWORD): BOOL; external 'K32EnumProcesses@kernel32.dll stdcall';
function OpenProcess(DesiredAccess: DWORD; InheritHandle: BOOL; ProcessId: DWORD): HANDLE; external 'OpenProcess@kernel32.dll stdcall';
function QueryFullProcessImageNameW(Process: HANDLE; Flags: DWORD; ExeName: String; var Size: DWORD): BOOL; external 'QueryFullProcessImageNameW@kernel32.dll stdcall';
function TerminateProcess(Process: HANDLE; ExitCode: UINT): BOOL; external 'TerminateProcess@kernel32.dll stdcall';
function CloseHandle(Handle: HANDLE): BOOL; external 'CloseHandle@kernel32.dll stdcall';

// The install folder with a trailing backslash, so 'C:\Program Files\TidyWindow' does not match 'C:\Program Files\TidyWindow2'.
function AppFolderPrefix: string;
begin
  Result := AddBackslash(ExpandConstant('{app}'));
end;

// True when the file starts with the prefix, ignoring case.
function StartsWithFolder(const FileName, Prefix: string): Boolean;
begin
  Result := CompareText(Copy(FileName, 1, Length(Prefix)), Prefix) = 0;
end;

// True when the name is one of those listed, ignoring case.
function IsOneOf(const Name: string; const Names: array of String): Boolean;
var
  I: Integer;
begin
  Result := False;
  for I := 0 to GetArrayLength(Names) - 1 do
    if CompareText(Name, Names[I]) = 0 then
    begin
      Result := True;
      Exit;
    end;
end;

// Counts the running programs with one of these file names that run from the install folder, and ends them as well when Terminate is true.
function ProcessesInAppFolder(const Names: array of String; const Terminate: Boolean): Integer;
var
  Ids: array of DWORD;
  Bytes, Count, I, Flags: DWORD;
  Handle: HANDLE;
  Path: String;
  PathLength: DWORD;
  Prefix: String;
begin
  Result := 0;
  Prefix := AppFolderPrefix;
  SetArrayLength(Ids, MaxProcessIds);
  Bytes := 0;
  if not K32EnumProcesses(Ids[0], MaxProcessIds * 4, Bytes) then
    Exit;
  Count := Bytes div 4;
  if Count > MaxProcessIds then
    Count := MaxProcessIds;
  Flags := PROCESS_QUERY_LIMITED_INFORMATION;
  if Terminate then
    Flags := Flags or PROCESS_TERMINATE;
  for I := 0 to Count - 1 do
  begin
    if Ids[I] = 0 then
      Continue;
    Handle := OpenProcess(Flags, False, Ids[I]);
    if Handle = 0 then
      Continue;
    try
      SetLength(Path, 32768);
      PathLength := 32768;
      if QueryFullProcessImageNameW(Handle, 0, Path, PathLength) then
      begin
        SetLength(Path, PathLength);
        if StartsWithFolder(Path, Prefix) and IsOneOf(ExtractFileName(Path), Names) then
        begin
          Inc(Result);
          if Terminate then
            TerminateProcess(Handle, 1);
        end;
      end;
    finally
      CloseHandle(Handle);
    end;
  end;
end;

// Restart Manager finds a program to close by the files it has loaded; these are the four programs the install folder holds, named so
// they are asked to close whatever they have loaded. Only programs that are there are named.
procedure RegisterExtraCloseApplicationsResources;
var
  Files: array of String;
  I: Integer;
begin
  Files := [
    ExpandConstant('{app}\{#MyAppExeName}'),
    ExpandConstant('{app}\CleanHost\TidyWindow.CleanHost.exe'),
    ExpandConstant('{app}\CleanHost\TidyWindow.Guard.exe'),
    ExpandConstant('{app}\ScoutHost\TidyWindow.SearchHost.exe')];
  for I := 0 to GetArrayLength(Files) - 1 do
    if FileExists(Files[I]) then
      RegisterExtraCloseApplicationsResource(Files[I]);
end;

// Ends the Startup guard's two scheduled tasks. A task that does not exist, or is not running, is not an error here.
procedure EndGuardTasks;
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\schtasks.exe'), '/End /TN "\TidyWindow\Startup Guard"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\schtasks.exe'), '/End /TN "\TidyWindow\Startup Guard (Machine)"', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
end;

// Before files are replaced: the guard's tasks are ended, the guard and the helpers get up to five seconds to leave on their own (the
// administrator helper leaves when the app that started it has), and then the guard and the search helper still running from the
// install folder are ended. The administrator helper is left alone: it may be in the middle of a change to Windows.
function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  I: Integer;
begin
  Result := '';
  EndGuardTasks;
  for I := 1 to 25 do
  begin
    if ProcessesInAppFolder(['TidyWindow.Guard.exe', 'TidyWindow.SearchHost.exe', 'TidyWindow.CleanHost.exe'], False) = 0 then
      Break;
    Sleep(200);
  end;
  ProcessesInAppFolder(['TidyWindow.Guard.exe', 'TidyWindow.SearchHost.exe'], True);
end;
// The folder a previous Setup of this app registered in the given hive, without a trailing backslash, or '' when there is none.
function RegisteredInstallFolder(const Root: Integer): string;
var
  Value: string;
begin
  Result := '';
  if RegQueryStringValue(Root, ExpandConstant('Software\Microsoft\Windows\CurrentVersion\Uninstall\{#emit SetupSetting("AppId")}_is1'), 'InstallLocation', Value) then
    Result := RemoveBackslashUnlessRoot(Value);
end;

// True when the chosen folder holds this app and is the folder a previous Setup registered, for all users or for this account.
function AppFolderIsOurs: Boolean;
var
  Folder: string;
begin
  Folder := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  Result := FileExists(AddBackslash(Folder) + '{#MyAppExeName}') and
    ((CompareText(RegisteredInstallFolder(HKLM), Folder) = 0) or (CompareText(RegisteredInstallFolder(HKCU), Folder) = 0));
end;

// Keep off makes two scheduled tasks that start the Startup guard (CleanHost\TidyWindow.Guard.exe): one for the person and, for an all-users install, one that runs as SYSTEM.
// Setup did not make them, so it removes them itself, on every uninstall and whether or not the person keeps their settings and undo data: a task that points at a
// program that is gone only fails at every sign-in, and a SYSTEM task must never outlive the protected folder its program was run from. The guard is also ended first, so its file can be deleted.
procedure RemoveGuardTasks;
var
  ResultCode: Integer;
begin
  EndGuardTasks;
  Exec(ExpandConstant('{sys}\schtasks.exe'), '/Delete /TN "\TidyWindow\Startup Guard" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\schtasks.exe'), '/Delete /TN "\TidyWindow\Startup Guard (Machine)" /F', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  ProcessesInAppFolder(['TidyWindow.Guard.exe', 'TidyWindow.SearchHost.exe', 'TidyWindow.CleanHost.exe'], True);
end;

// The app keeps its settings, logs and the copies it needs to undo changes in one folder per account, and the administrator helper
// keeps the copies it trusts when it puts something back under ProgramData. Uninstalling keeps both unless the person says otherwise,
// because deleting them also deletes the way back from cleanups, repairs and tweaks.
procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  UserData, SharedData, Folders, Note: string;
begin
  if CurUninstallStep = usUninstall then
    RemoveGuardTasks;
  if (CurUninstallStep <> usPostUninstall) or UninstallSilent then
    Exit;
  // An all-users uninstall runs with administrator rights, so the local application data folder is then the one of the account that
  // approved the prompt, which need not be the account that used the app. The full path is shown so the person can see whose it is.
  UserData := ExpandConstant('{localappdata}\{#MyAppDataDir}');
  SharedData := ExpandConstant('{commonappdata}\{#MyAppDataDir}');
  Folders := '';
  Note := '';
  if DirExists(UserData) then
    Folders := Folders + UserData + #13#10;
  if IsAdminInstallMode then
  begin
    if DirExists(SharedData) then
      Folders := Folders + SharedData + #13#10;
    Note := 'Only these folders are deleted; other accounts on this PC keep their own TidyWindow folders. ';
  end;
  if Folders = '' then
    Exit;
  if MsgBox('Also delete TidyWindow''s settings, logs and saved undo data?' + #13#10 + #13#10 +
      'This includes the files Cleanup is holding for you (old installers and unfinished downloads, kept for 14 days), ' +
      'the backups Repair made, and the saved originals that let Startup, Quiet, Tune and Debloat put things back. ' +
      'Without them, changes TidyWindow made can no longer be undone.' + #13#10 + #13#10 +
      Folders + #13#10 +
      Note + 'Choose No to keep everything.',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2) <> IDYES then
    Exit;
  if DirExists(UserData) then
    DelTree(UserData, True, True, True);
  if IsAdminInstallMode and DirExists(SharedData) then
    DelTree(SharedData, True, True, True);
end;
