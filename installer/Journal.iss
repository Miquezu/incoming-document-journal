#define AppName "Журнал входящих документов"
#define AppVersion "1.2.0"
#ifndef PublishDir
  #define PublishDir "..\artifacts\sqlite-desktop\client"
#endif
#ifndef PackageDir
  #define PackageDir "..\artifacts\sqlite-desktop"
#endif

[Setup]
AppId={{54D3E1E9-E423-40BB-9B31-1B2E6F673C53}
AppName={#AppName}
AppVersion={#AppVersion}
DefaultDirName={localappdata}\Programs\DocumentJournal
DefaultGroupName={#AppName}
PrivilegesRequired=lowest
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
OutputDir={#PackageDir}
OutputBaseFilename=Journal-Desktop-Setup-1.2.0
Compression=lzma2
SolidCompression=yes
UninstallDisplayIcon={app}\Journal.Client.exe
WizardStyle=modern

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "client.json"
Source: "{#PublishDir}\client.json"; DestDir: "{app}"; Flags: onlyifdoesntexist uninsneveruninstall

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\Journal.Client.exe"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\Journal.Client.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\Journal.Client.exe"; Description: "Открыть журнал"; Flags: nowait postinstall skipifsilent
