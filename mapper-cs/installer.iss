; Inno Setup script: per-user install, no administrator rights. Built by release.ps1.
#ifndef Version
  #define Version "0.1.0"
#endif
[Setup]
AppId={{6C1D7B0E-3F53-4E0B-9C0D-2B9B4F6C8A11}
AppName=DCS-FM1 Mapper
AppVersion={#Version}
AppPublisher=designloves2
AppPublisherURL=https://github.com/designloves2/DCS-FM1
DefaultDirName={localappdata}\Programs\DCS-FM1 Mapper
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
LicenseFile=..\LICENSE
OutputDir=release
SetupIconFile=src\DcsFm1.App\app.ico
OutputBaseFilename=DCS-FM1-Mapper-{#Version}-setup
Compression=lzma2
SolidCompression=yes
CloseApplications=yes
UninstallDisplayIcon={app}\DcsFm1Mapper.exe

[Languages]
Name: "korean"; MessagesFile: "compiler:Languages\Korean.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "release\app\*"; DestDir: "{app}"; Flags: recursesubdirs ignoreversion

[Icons]
Name: "{autoprograms}\DCS-FM1 Mapper"; Filename: "{app}\DcsFm1Mapper.exe"
Name: "{autodesktop}\DCS-FM1 Mapper"; Filename: "{app}\DcsFm1Mapper.exe"; Tasks: desktopicon

[Registry]
; "Start with Windows" is set from the tray menu; remove it on uninstall
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueName: "DCS-FM1 Mapper"; Flags: dontcreatekey uninsdeletevalue

[Run]
Filename: "{app}\DcsFm1Mapper.exe"; Description: "{cm:LaunchProgram,DCS-FM1 Mapper}"; Flags: nowait postinstall skipifsilent
