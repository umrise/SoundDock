; Инсталлятор SoundDock (Inno Setup 6).
; Ручная сборка: ISCC SoundDock.iss
; Сборка из release.ps1: передаются /DMyAppVersion, /DSourceDir, /DOutputDir.
#define MyAppName "SoundDock"
#ifndef MyAppVersion
  #define MyAppVersion "1.2.9.1"
#endif
#ifndef SourceDir
  #define SourceDir "..\obj\release\publish"
#endif
#ifndef OutputDir
  #define OutputDir "..\obj\release"
#endif

[Setup]
AppId={{A513C277-AEC4-4042-AE2A-5E5B9A7134DB}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
DefaultDirName={localappdata}\Programs\SoundDock
DisableProgramGroupPage=yes
DisableWelcomePage=no
OutputDir={#OutputDir}
OutputBaseFilename=SoundDock-{#MyAppVersion}-Setup
Compression=lzma2/max
SolidCompression=yes
ArchitecturesInstallIn64BitMode=x64compatible
ArchitecturesAllowed=x64compatible
WizardStyle=modern
PrivilegesRequired=lowest
CloseApplications=yes
RestartApplications=no
UninstallDisplayIcon={app}\SoundDock.exe
SetupIconFile=..\SoundDock.ico
UninstallDisplayName={#MyAppName} {#MyAppVersion}

[Languages]
Name: "ru"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "{#SourceDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\SoundDock.exe"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\SoundDock.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\SoundDock.exe"; Description: "{cm:LaunchProgram,{#MyAppName}}"; Flags: nowait postinstall skipifsilent