; Compiled by scripts\build-release.ps1, which passes AppVersion, SourceDir and OutputDir.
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
WizardStyle=modern
OutputDir={#OutputDir}
OutputBaseFilename=VEXORA-{#AppVersion}-win-x64-setup

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\VEXORA"; Filename: "{app}\Vexora.exe"
Name: "{autodesktop}\VEXORA"; Filename: "{app}\Vexora.exe"; Tasks: desktopicon

[Registry]
; Only removes the "Start with Windows" entry on uninstall; setup never creates it.
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: none; ValueName: "VEXORA"; Flags: uninsdeletevalue dontcreatekey

[Run]
Filename: "{app}\Vexora.exe"; Description: "{cm:LaunchProgram,VEXORA}"; Flags: nowait postinstall skipifsilent

; No [UninstallDelete]: settings in %LocalAppData%\VEXORA and media files are never removed.
