; 由 build.ps1 调用，传入 Version、Arch、Publish
[Setup]
; 升级和卸载靠它识别，不能改
AppId={{6E0B7C1D-5B0A-4B53-9C6E-2F7D3A9E41B8}
AppName=RemoteOne
AppVersion={#Version}
AppVerName=RemoteOne {#Version}
AppPublisher=RemoteOne
AppPublisherURL=https://github.com/Linlccc/RemoteOne
VersionInfoVersion={#Version}
; 只装给当前用户，不需要管理员权限
PrivilegesRequired=lowest
DefaultDirName={autopf}\RemoteOne
DisableProgramGroupPage=yes
DisableDirPage=auto
#if Arch == "arm64"
ArchitecturesAllowed=arm64
ArchitecturesInstallIn64BitMode=arm64
#else
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
#endif
MinVersion=10.0.17763
WizardStyle=modern
SetupIconFile=icon.ico
UninstallDisplayIcon={app}\RemoteOne.exe
LicenseFile=..\..\LICENSE
OutputDir=..\..\artifacts
OutputBaseFilename=RemoteOne-{#Version}-windows-{#Arch}
SolidCompression=yes
CloseApplications=yes

[Languages]
Name: "zh"; MessagesFile: "ChineseSimplified.isl"
Name: "en"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[Files]
Source: "{#Publish}\RemoteOne.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#Publish}\*.dll"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\RemoteOne"; Filename: "{app}\RemoteOne.exe"
Name: "{autodesktop}\RemoteOne"; Filename: "{app}\RemoteOne.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\RemoteOne.exe"; Description: "{cm:LaunchProgram,RemoteOne}"; Flags: nowait postinstall skipifsilent
