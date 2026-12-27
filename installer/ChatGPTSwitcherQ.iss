; Inno Setup script for ChatGPT Switcher Q
; Per-user installer targeting %LOCALAPPDATA%\Programs\ChatGPT Switcher Q
; User profile data in %LOCALAPPDATA%\ChatGPTSwitcherQ is NEVER removed on upgrade or uninstall.

#define MyAppName "ChatGPT Switcher Q"
#define MyAppVersion "1.6.0"
#define MyAppPublisher "ChatGPT Switcher Q Contributors"
#define MyAppExeName "ChatGPTSwitcherQ.exe"

[Setup]
AppId={{8C7C4E91-9A2B-4F37-A114-5B21F7B9E102}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppVerName={#MyAppName} {#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={localappdata}\Programs\ChatGPT Switcher Q
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
PrivilegesRequiredOverridesAllowed=dialog
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
OutputDir=..\builds
OutputBaseFilename=ChatGPTSwitcherQ-Setup
SetupIconFile=..\assets\ChatGPTSwitcherQ.ico
UninstallDisplayIcon={app}\{#MyAppExeName}
UninstallDisplayName={#MyAppName}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern dark
AppMutex=Local\ChatGPTSwitcherQ.SingleInstance.v1
CloseApplications=yes
RestartApplications=no
VersionInfoVersion=1.6.0.0
VersionInfoProductName={#MyAppName}

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"

[Files]
Source: "..\builds\publish\*"; DestDir: "{app}"; Excludes: "*.pdb"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{autoprograms}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; AppUserModelID: "ChatGPTSwitcherQ.Launcher"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; WorkingDir: "{app}"; IconFilename: "{app}\{#MyAppExeName}"; AppUserModelID: "ChatGPTSwitcherQ.Launcher"; Tasks: desktopicon

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent

[UninstallRun]
Filename: "{app}\{#MyAppExeName}"; Parameters: "--uninstall-cleanup"; Flags: runhidden; RunOnceId: "UninstallCleanup"
