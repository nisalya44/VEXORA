; Compiled by scripts\build-release.ps1, which passes AppVersion, SourceDir and OutputDir.
; With /DOnline it builds the small online installer instead. That one needs Inno Setup 6.5 or later and
; /DPayloadSha, /DPayloadZipSize, /DPayloadSize and /DPdfSha. /DBaseUrl overrides the download folder for testing.
#define PdfName "VEXORA_User_Guide.pdf"
#ifdef Online
  #if Ver < EncodeVer(6,5,0)
    #error The online installer needs Inno Setup 6.5 or later.
  #endif
  #ifndef BaseUrl
    #define BaseUrl "https://github.com/nisalya44/VEXORA/releases/download/v" + AppVersion
  #endif
  #define PayloadName "VEXORA-" + AppVersion + "-win-x64-portable.zip"
  ; Pinned GPL v3 build, downloaded from the builder's own release. VEXORA does not host or redistribute it.
  #define FfmpegVersion "9.1"
  #define FfmpegDir "ffmpeg-" + FfmpegVersion + "-essentials_build"
  #define FfmpegUrl "https://github.com/GyanD/codexffmpeg/releases/download/" + FfmpegVersion + "/" + FfmpegDir + ".zip"
  #define FfmpegSha "b9bbbb3acece000cbeec994f856649354e52c773807841e78908374b24d658fd"
#endif
[Setup]
AppId={{7E6B4C2A-3D91-4F5B-9A0E-5C8F1B2D6A47}
AppName=VEXORA
AppVersion={#AppVersion}
AppPublisher=VEXORA
AppPublisherURL=https://github.com/nisalya44/VEXORA
DefaultDirName={autopf}\VEXORA
DefaultGroupName=VEXORA
DisableDirPage=no
DisableProgramGroupPage=yes
; Per-user by default (no admin prompt); the person can choose "all users".
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0
SetupIconFile=..\Vexora.App\Assets\vexora.ico
UninstallDisplayIcon={app}\Vexora.exe
CloseApplications=yes
Compression=lzma2/max
SolidCompression=yes
; VEXORA look: dark wizard with our own artwork. Needs Inno Setup 6.6 or later.
WizardStyle=modern dark
WizardImageFile=wizard-large.png
WizardImageBackColor=#0b0c10
WizardSmallImageFile=wizard-small.png
DisableWelcomePage=no
OutputDir={#OutputDir}
#ifdef Online
OutputBaseFilename=VEXORA-{#AppVersion}-win-x64-online-setup
; "full" is needed to extract .zip archives.
ArchiveExtraction=full
ExtraDiskSpaceRequired={#PayloadSize}
#else
OutputBaseFilename=VEXORA-{#AppVersion}-win-x64-setup
#endif

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked
Name: "userguide"; Description: "Install the User Guide (PDF)"; GroupDescription: "Help:"
#ifdef Online
Name: "ffmpeg"; Description: "Install FFmpeg - Recommended (114 MB download, GPL v3, from gyan.dev)"; GroupDescription: "Media tools (convert, trim, edit):"; Check: NeedsFfmpeg
#endif

[Files]
#ifdef Online
; Everything here was downloaded, hash-checked and unpacked into {tmp} before installation starts.
Source: "{tmp}\stage\app\*"; DestDir: "{app}"; Flags: external ignoreversion recursesubdirs createallsubdirs
Source: "{tmp}\{#PdfName}"; DestDir: "{app}\Documentation"; Flags: external ignoreversion; Tasks: userguide
Source: "{tmp}\stage\ff\{#FfmpegDir}\bin\ffmpeg.exe"; DestDir: "{app}\ffmpeg"; Flags: external ignoreversion; Tasks: ffmpeg
Source: "{tmp}\stage\ff\{#FfmpegDir}\bin\ffprobe.exe"; DestDir: "{app}\ffmpeg"; Flags: external ignoreversion; Tasks: ffmpeg
Source: "{tmp}\stage\ff\{#FfmpegDir}\LICENSE"; DestDir: "{app}\ffmpeg"; Flags: external ignoreversion; Tasks: ffmpeg
Source: "{tmp}\stage\ff\{#FfmpegDir}\README.txt"; DestDir: "{app}\ffmpeg"; Flags: external ignoreversion; Tasks: ffmpeg
#else
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs
Source: "..\docs\{#PdfName}"; DestDir: "{app}\Documentation"; Flags: ignoreversion; Tasks: userguide
#endif

[Icons]
Name: "{group}\VEXORA"; Filename: "{app}\Vexora.exe"; AppUserModelID: "Nisalya.VEXORA"
Name: "{group}\VEXORA User Guide"; Filename: "{app}\Documentation\{#PdfName}"; IconFilename: "{app}\Vexora.exe"; Tasks: userguide
Name: "{autodesktop}\VEXORA"; Filename: "{app}\Vexora.exe"; Tasks: desktopicon; AppUserModelID: "Nisalya.VEXORA"
; "Send to > VEXORA" opens every selected file at once.
Name: "{usersendto}\VEXORA"; Filename: "{app}\Vexora.exe"

[Registry]
; Only removes the "Start with Windows" entry on uninstall; setup never creates it.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "VEXORA"; Flags: uninsdeletevalue dontcreatekey

[Run]
Filename: "{app}\Vexora.exe"; Description: "{cm:LaunchProgram,VEXORA}"; Flags: nowait postinstall skipifsilent
Filename: "{app}\Documentation\{#PdfName}"; Description: "Open the User Guide"; Flags: shellexec nowait postinstall skipifsilent unchecked; Tasks: userguide

; No [UninstallDelete]: settings in %LocalAppData%\VEXORA and media files are never removed.

#ifdef Online
[Code]
var
  DownloadPage: TDownloadWizardPage;
  ExtractPage: TExtractionWizardPage;
  PathChecked, PathOk: Boolean;

// True when this FFmpeg has what VEXORA's media tools use. Runs hidden and never elevated.
function Has(const Exe, List, Name: String): Boolean;
var
  Code: Integer;
begin
  Result := ExecAsOriginalUser(ExpandConstant('{cmd}'),
    '/S /C ""' + Exe + '" -hide_banner ' + List + ' 2>nul | findstr /c:"' + Name + '" >nul"',
    '', SW_HIDE, ewWaitUntilTerminated, Code) and (Code = 0);
end;

function Compatible(const Folder: String): Boolean;
var
  Exe: String;
begin
  Exe := AddBackslash(Folder) + 'ffmpeg.exe';
  Result := FileExists(Exe) and FileExists(AddBackslash(Folder) + 'ffprobe.exe')
    and Has(Exe, '-encoders', 'libx264') and Has(Exe, '-encoders', 'libx265')
    and Has(Exe, '-encoders', 'libmp3lame') and Has(Exe, '-filters', ' subtitles ');
end;

// Same rule as VEXORA: the first fully qualified PATH folder holding both programs.
function FfmpegOnPath: Boolean;
var
  Rest, Dir: String;
  P: Integer;
begin
  Result := False;
  Rest := GetEnv('PATH') + ';';
  while Rest <> '' do
  begin
    P := Pos(';', Rest);
    Dir := RemoveQuotes(Trim(Copy(Rest, 1, P - 1)));
    Delete(Rest, 1, P);
    if ((Copy(Dir, 2, 2) = ':\') or (Copy(Dir, 1, 2) = '\\'))
      and FileExists(AddBackslash(Dir) + 'ffmpeg.exe') and FileExists(AddBackslash(Dir) + 'ffprobe.exe') then
    begin
      Result := Compatible(Dir);
      exit;
    end;
  end;
end;

function NeedsFfmpeg: Boolean;
begin
  if not PathChecked then
  begin
    PathOk := FfmpegOnPath;
    PathChecked := True;
  end;
  Result := not PathOk and not Compatible(ExpandConstant('{app}\ffmpeg'));
end;

procedure InitializeWizard;
begin
  DownloadPage := CreateDownloadPage('Downloading VEXORA', 'Each file is checked before anything is installed.', nil);
  DownloadPage.ShowBaseNameInsteadOfUrl := True;
  ExtractPage := CreateExtractionPage('Unpacking', 'Preparing the downloaded files.', nil);
end;

function EnoughSpace(const Path: String; const Needed: Int64): Boolean;
var
  Free, Total: Int64;
begin
  // If Windows cannot report the space (for example a network share), let the copy step report errors.
  Result := not GetSpaceOnDisk64(AddBackslash(ExtractFileDrive(Path)), Free, Total) or (Free >= Needed);
  if not Result then
    SuppressibleMsgBox('Not enough free space on drive ' + ExtractFileDrive(Path) + '. About ' +
      IntToStr(Needed div 1048576) + ' MB is needed. Free some space, then click Install again.',
      mbCriticalError, MB_OK, IDOK);
end;

function FetchAndStage: Boolean;
var
  Stage: String;
  Ffmpeg: Boolean;
  TempNeeded, AppNeeded: Int64;
begin
  Result := False;
  Stage := ExpandConstant('{tmp}\stage');
  DelTree(Stage, True, True, True);
  Ffmpeg := WizardIsTaskSelected('ffmpeg');

  TempNeeded := {#PayloadZipSize};
  TempNeeded := TempNeeded + {#PayloadSize};
  AppNeeded := {#PayloadSize};
  if Ffmpeg then
  begin
    TempNeeded := TempNeeded + 480000000;
    AppNeeded := AppNeeded + 230000000;
  end;
  if not EnoughSpace(ExpandConstant('{tmp}'), TempNeeded) then exit;
  if not EnoughSpace(ExpandConstant('{app}'), AppNeeded) then exit;

  DownloadPage.Clear;
  DownloadPage.Add('{#BaseUrl}/{#PayloadName}', '{#PayloadName}', '{#PayloadSha}');
  if WizardIsTaskSelected('userguide') then
    DownloadPage.Add('{#BaseUrl}/{#PdfName}', '{#PdfName}', '{#PdfSha}');
  if Ffmpeg then
    DownloadPage.Add('{#FfmpegUrl}', '{#FfmpegDir}.zip', '{#FfmpegSha}');

  DownloadPage.Show;
  try
    try
      DownloadPage.Download;
    except
      if not DownloadPage.AbortedByUser then
        SuppressibleMsgBox('Download failed: ' + DownloadPage.LastBaseNameOrUrl + #13#10 + GetExceptionMessage + #13#10#13#10 +
          'Nothing was installed. Check your connection and click Install to try again, or use the full offline installer.' + #13#10 +
          'If only FFmpeg fails, click Back and untick it.', mbCriticalError, MB_OK, IDOK);
      exit;
    end;
  finally
    DownloadPage.Hide;
  end;

  ExtractPage.Clear;
  ExtractPage.Add(ExpandConstant('{tmp}\{#PayloadName}'), Stage + '\app', True);
  if Ffmpeg then
    ExtractPage.Add(ExpandConstant('{tmp}\{#FfmpegDir}.zip'), Stage + '\ff', True);
  ExtractPage.Show;
  try
    try
      ExtractPage.Extract;
    except
      if not ExtractPage.AbortedByUser then
        SuppressibleMsgBox('Unpacking failed: ' + GetExceptionMessage + #13#10 + 'Nothing was installed.', mbCriticalError, MB_OK, IDOK);
      exit;
    end;
  finally
    ExtractPage.Hide;
  end;

  Result := FileExists(Stage + '\app\Vexora.exe') and FileExists(Stage + '\app\libvlc\win-x64\libvlc.dll')
    and (not Ffmpeg or (FileExists(Stage + '\ff\{#FfmpegDir}\bin\ffmpeg.exe') and FileExists(Stage + '\ff\{#FfmpegDir}\bin\ffprobe.exe')));
  if not Result then
    SuppressibleMsgBox('The downloaded package is incomplete. Nothing was installed.', mbCriticalError, MB_OK, IDOK);
end;

function NextButtonClick(CurPageID: Integer): Boolean;
begin
  Result := True;
  if CurPageID = wpReady then
    Result := FetchAndStage;
end;
#endif
