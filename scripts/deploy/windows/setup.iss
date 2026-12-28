[Setup]
AppId=org.awaconnect.desktop
AppName=AwaConnect
AppVersion={#AppVersion}
AppVerName=AwaConnect {#AppVersion} ({#AppArch})
AppPublisher=AwaConnect contributors
AppPublisherURL=https://github.com/mysteriousmy/AwaConnect
AppSupportURL=https://github.com/mysteriousmy/AwaConnect/issues
AppUpdatesURL=https://github.com/mysteriousmy/AwaConnect/releases
DefaultDirName={localappdata}\Programs\AwaConnect
DefaultGroupName=AwaConnect
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
#if AppArch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
MinVersion=10.0
#else
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=6.1sp1
#endif
WizardStyle=modern
Compression=lzma2
SolidCompression=yes
SetupIconFile=..\..\..\assets\awaconnect.ico
UninstallDisplayIcon={app}\AwaConnect.exe
VersionInfoVersion={#AppVersion}.0
CloseApplications=yes
RestartApplications=no
LicenseFile={#AppSource}\help\LICENSE

[Tasks]
Name: "desktop"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#AppSource}\*"; DestDir: "{app}"; Flags: recursesubdirs createallsubdirs ignoreversion

[Icons]
Name: "{group}\AwaConnect"; Filename: "{app}\AwaConnect.exe"; WorkingDir: "{app}"
Name: "{group}\AwaConnect CLI"; Filename: "{cmd}"; Parameters: "/d /k awaconnect.exe -h"; WorkingDir: "{app}\agent"; IconFilename: "{app}\AwaConnect.exe"
Name: "{userdesktop}\AwaConnect"; Filename: "{app}\AwaConnect.exe"; WorkingDir: "{app}"; Tasks: desktop

[Run]
Filename: "{app}\AwaConnect.exe"; Description: "AwaConnect"; Flags: nowait postinstall skipifsilent
