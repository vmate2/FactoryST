#define MyAppName "FactoryST Studio"
#define MyAppVersion "0.1.1"
#define MyAppPublisher "FactoryST"
#define MyAppExeName "FactoryST.exe"

#ifndef AppIconPath
  #define AppIconPath "app.ico"
#endif

[Setup]
AppId={{8F4E2D91-6B3A-4C9E-A1D2-7E5F09B43C18}
AppName={#MyAppName}
AppVersion={#MyAppVersion}
AppPublisher={#MyAppPublisher}
DefaultDirName={autopf}\{#MyAppName}
DefaultGroupName={#MyAppName}
DisableProgramGroupPage=yes
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
ChangesAssociations=yes
SetupIconFile={#AppIconPath}
UninstallDisplayIcon={app}\{#MyAppExeName}
OutputDir=dist
OutputBaseFilename=FactoryST-Setup-{#MyAppVersion}
Compression=lzma2/ultra64
SolidCompression=yes
WizardStyle=modern

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"
Name: "assocfiles"; Description: "Associate .fstproj and .st files with {#MyAppName}"; GroupDescription: "File Associations:"

[Files]
Source: "publish\win-x64\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs

[Icons]
Name: "{group}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"
Name: "{group}\Uninstall {#MyAppName}"; Filename: "{uninstallexe}"
Name: "{autodesktop}\{#MyAppName}"; Filename: "{app}\{#MyAppExeName}"; Tasks: desktopicon

[Registry]
; Associate .fstproj project files
Root: HKA; Subkey: "Software\Classes\.fstproj"; ValueType: string; ValueName: ""; ValueData: "FactoryST.Project"; Flags: uninsdeletevalue; Tasks: assocfiles
Root: HKA; Subkey: "Software\Classes\FactoryST.Project"; ValueType: string; ValueName: ""; ValueData: "FactoryST Studio Project"; Flags: uninsdeletekey; Tasks: assocfiles
Root: HKA; Subkey: "Software\Classes\FactoryST.Project\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#MyAppExeName},0"; Tasks: assocfiles
Root: HKA; Subkey: "Software\Classes\FactoryST.Project\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: assocfiles

; Associate .st Structured Text files
Root: HKA; Subkey: "Software\Classes\.st"; ValueType: string; ValueName: ""; ValueData: "FactoryST.Source"; Flags: uninsdeletevalue; Tasks: assocfiles
Root: HKA; Subkey: "Software\Classes\FactoryST.Source"; ValueType: string; ValueName: ""; ValueData: "IEC 61131-3 Structured Text File"; Flags: uninsdeletekey; Tasks: assocfiles
Root: HKA; Subkey: "Software\Classes\FactoryST.Source\DefaultIcon"; ValueType: string; ValueName: ""; ValueData: "{app}\{#MyAppExeName},0"; Tasks: assocfiles
Root: HKA; Subkey: "Software\Classes\FactoryST.Source\shell\open\command"; ValueType: string; ValueName: ""; ValueData: """{app}\{#MyAppExeName}"" ""%1"""; Tasks: assocfiles

[Run]
Filename: "{app}\{#MyAppExeName}"; Description: "{cm:LaunchProgram,{#StringChange(MyAppName, '&', '&&')}}"; Flags: nowait postinstall skipifsilent