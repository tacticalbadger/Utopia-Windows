; Utopia for Windows: the installer (Inno Setup 7).
;
; Compiled by "tools\build.ps1 package", never by hand: the build says what
; to pack and what to call it.
;
;   ISCC --define=Version=0.3.1 --define=Build=53 --define=Arch=arm64
;        --define=Stage=<the packaged folder> --define=Icon=<Utopia.ico>
;        --define=OutputDir=<folder>
;        --define=OutputName=Utopia-0.3.1-win-arm64-setup Utopia.iss
;
; What it makes installs for the current user only, with no administrator:
; into %LOCALAPPDATA%\Programs\Utopia unless another folder is chosen. The
; app replaces its own folder when it updates itself, so it has to live
; where its user may write, which is also why this is not a Windows
; Installer package: that would put back, or complain about, every file an
; update changed.
;
; Three things follow from the app replacing its whole folder (two renames:
; see app\Utopia\Updates\UpdateInstaller.cs):
;  - The uninstaller is not kept in the app's folder, where the first update
;    would take it away, but in %LOCALAPPDATA%\Utopia\uninstall.
;  - The folder is the app's alone. The installer refuses one that holds
;    other things, replaces all of one that holds Utopia, and the
;    uninstaller removes the folder whole: after an update it holds files
;    this installer never wrote.
;  - The version under "Installed apps" is kept right by the app at start
;    (app\Utopia\Support\InstalledCopy.cs), which has the AppId below too;
;    a test compares the two. Never change the AppId: it is how Windows, and
;    the next installer, know an installed copy.

#ifndef Version
  #error Compile this through tools\build.ps1 package: it passes Version, Build, Arch, Stage, Icon, OutputDir and OutputName.
#endif

#define AppName "Utopia"
#define AppExe "Utopia.exe"
#define AppId "{BDD946F8-48F7-4ABF-97C1-1FCBF7F728BC}"
#define Repository "https://github.com/tacticalbadger/Utopia-Windows"

#if Arch == "arm64"
  #define Processors "arm64"
#elif Arch == "x64"
  #define Processors "x64compatible"
#else
  #error Arch must be arm64 or x64.
#endif

[Setup]
AppId={{#AppId}
AppName={#AppName}
AppVersion={#Version}
AppVerName={#AppName} {#Version}
AppPublisher=tacticalbadger
AppPublisherURL={#Repository}
AppSupportURL={#Repository}
AppUpdatesURL={#Repository}/releases
VersionInfoVersion={#Version}.{#Build}
VersionInfoProductName={#AppName}
VersionInfoDescription={#AppName} {#Version} Setup ({#Arch})
UninstallDisplayName={#AppName}
UninstallDisplayIcon={app}\{#AppExe}
SetupIconFile={#Icon}

; For this user, without an administrator, somewhere the app can update itself.
PrivilegesRequired=lowest
DefaultDirName={autopf}\{#AppName}
DisableProgramGroupPage=yes
; PrepareToInstall below says more than "the folder exists".
DirExistsWarning=no
; Not in the app's folder: the app replaces that folder when it updates.
UninstallFilesDir={localappdata}\{#AppName}\uninstall

ArchitecturesAllowed={#Processors}
ArchitecturesInstallIn64BitMode={#Processors}
MinVersion=10.0.19041

; The app is asked to be closed, in words, rather than closed by Windows.
CloseApplications=no

SourceDir={#Stage}
OutputDir={#OutputDir}
OutputBaseFilename={#OutputName}
Compression=lzma2/max
SolidCompression=yes
; Setup's own tables are left readable, so that the build can look through
; what it hands out for paths of the machine it was built on.
InternalCompressLevel=none
WizardStyle=modern dynamic

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[InstallDelete]
; Over a copy that is already there: all of it goes first, as it does when
; the app updates itself. PrepareToInstall has made sure the folder is the
; app's.
Type: filesandordirs; Name: "{app}\*"

[Files]
Source: "*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\{#AppExe}"; WorkingDir: "{app}"; Tasks: desktopicon

[Run]
Filename: "{app}\{#AppExe}"; Description: "{cm:LaunchProgram,{#AppName}}"; Flags: nowait postinstall skipifsilent

[UninstallDelete]
; The app's folder, whole (see the top of this file), and an update that was
; fetched and never installed. What is the user's stays: the settings and
; the list of workspaces (%APPDATA%\Utopia), and beside the log what they
; chose about updates (updates\preferences.json), which a copy of the app
; elsewhere on this PC goes by as well.
Type: filesandordirs; Name: "{app}"
Type: filesandordirs; Name: "{localappdata}\{#AppName}\updates\staged"
; What the web view kept for the pages extensions draw. It is a cache, and large.
Type: filesandordirs; Name: "{localappdata}\{#AppName}\webview"
Type: files; Name: "{localappdata}\{#AppName}\updates\download.part"
Type: dirifempty; Name: "{localappdata}\{#AppName}\uninstall"

[Code]
const
  { The file that says a folder beside the app's is the updater's own. }
  UpdateMarker = '.utopia-update';

{ Whether a program is running from this file: Windows lets nobody open a
  running program for writing. }
function InUse(const FileName: String): Boolean;
var
  Stream: TFileStream;
begin
  Result := False;
  if not FileExists(FileName) then Exit;
  try
    Stream := TFileStream.Create(FileName, fmOpenReadWrite or fmShareExclusive);
    Stream.Free;
  except
    Result := True;
  end;
end;

function HasEntries(const Folder: String): Boolean;
var
  Found: TFindRec;
begin
  Result := False;
  if FindFirst(Folder + '\*', Found) then begin
    try
      repeat
        if (Found.Name <> '.') and (Found.Name <> '..') then Result := True;
      until Result or not FindNext(Found);
    finally
      FindClose(Found);
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  App: String;
begin
  Result := '';
  App := ExpandConstant('{app}');
  if DirExists(App) and HasEntries(App) and not FileExists(App + '\{#AppExe}') then
    Result := 'The folder ' + App + ' holds other things. {#AppName} needs a folder of its own: choose an empty one, or a new one.'
  else if InUse(App + '\{#AppExe}') then
    Result := '{#AppName} is running from ' + App + '. Close it, then run this installer again.';
end;

function InitializeUninstall: Boolean;
begin
  Result := True;
  if InUse(ExpandConstant('{app}\{#AppExe}')) then begin
    SuppressibleMsgBox('{#AppName} is running. Close it, then uninstall again.', mbError, MB_OK, IDOK);
    Result := False;
  end;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  App, Beside: String;
begin
  if CurUninstallStep = usUninstall then begin
    App := ExpandConstant('{app}');
    { What an update left beside the app's folder, if the app never started
      again to clear it away. Only the updater's own: it marks them. }
    Beside := App + '.update-old';
    if FileExists(Beside + '\' + UpdateMarker) then DelTree(Beside, True, True, True);
    Beside := App + '.update-new';
    if FileExists(Beside + '\' + UpdateMarker) then DelTree(Beside, True, True, True);
  end;
end;
