; Inno Setup 6 installer script for WSR — Windows Sound Recorder
; Build via: ISCC.exe /DAppVersion=5.3.0 /DPublishDir=..\artifacts\publish\win-x64 /DOutputDir=..\artifacts\release installer\wsr-setup.iss

#ifndef AppVersion
  #define AppVersion "5.3.0"
#endif
#ifndef PublishDir
  #define PublishDir "..\artifacts\publish\win-x64"
#endif
#ifndef OutputDir
  #define OutputDir "..\artifacts\release"
#endif

[Setup]
AppId={{8D6B5F2E-5C3C-4F55-9D5A-9C35F62E1842}
AppName=WSR Windows Sound Recorder
AppVersion={#AppVersion}
AppPublisher=WSR
AppPublisherURL=https://github.com/mnuradli1/wsr-windows-sound-recorder
AppSupportURL=https://github.com/mnuradli1/wsr-windows-sound-recorder/issues
DefaultDirName={localappdata}\Programs\WSR Windows Sound Recorder
DefaultGroupName=WSR Windows Sound Recorder
DisableProgramGroupPage=yes
PrivilegesRequired=lowest
OutputDir={#OutputDir}
OutputBaseFilename=wsr-windows-sound-recorder-setup-{#AppVersion}-win-x64
SetupIconFile=..\src\WSR.Windows\Assets\wsr.ico
UninstallDisplayIcon={app}\WSR.Windows.exe
Compression=lzma2
SolidCompression=yes
WizardStyle=modern
CloseApplications=yes
RestartApplications=no
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "autostart"; Description: "Start WSR automatically with Windows (minimized to system tray)"; GroupDescription: "Startup:"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Excludes: ".wsr-portable"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\WSR Windows Sound Recorder"; Filename: "{app}\WSR.Windows.exe"; IconFilename: "{app}\Assets\wsr.ico"
Name: "{group}\Uninstall WSR Windows Sound Recorder"; Filename: "{uninstallexe}"
Name: "{autodesktop}\WSR Windows Sound Recorder"; Filename: "{app}\WSR.Windows.exe"; IconFilename: "{app}\Assets\wsr.ico"; Tasks: desktopicon

[Registry]
Root: HKCU; Subkey: "Software\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "WSR Windows Sound Recorder"; ValueData: """{app}\WSR.Windows.exe"" --minimized"; Flags: uninsdeletevalue; Tasks: autostart

[Run]
Filename: "{app}\WSR.Windows.exe"; Description: "{cm:LaunchProgram,WSR Windows Sound Recorder}"; Flags: nowait postinstall skipifsilent
