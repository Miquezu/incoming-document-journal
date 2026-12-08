#define AppName "Журнал входящих документов"
#ifndef AppVersion
  #error AppVersion must be supplied by scripts/Publish.ps1
#endif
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
OutputBaseFilename=Journal-Desktop-Setup-{#AppVersion}
Compression=lzma2
SolidCompression=yes
UninstallDisplayIcon={app}\Journal.Client.exe
WizardStyle=modern
AppMutex=Local\DocumentJournal.Running
SetupMutex=Local\DocumentJournal.Setup
CloseApplications=no
RestartApplications=no

[Languages]
Name: "russian"; MessagesFile: "compiler:Languages\Russian.isl"

[Tasks]
Name: "desktopicon"; Description: "Создать ярлык на рабочем столе"; Flags: unchecked

[Files]
Source: "{#PublishDir}\*"; DestDir: "{app}"; Flags: ignoreversion recursesubdirs createallsubdirs; Excludes: "client.json"
Source: "{#PublishDir}\client.json"; DestDir: "{app}"; Flags: onlyifdoesntexist uninsneveruninstall

[Registry]
Root: HKCU; Subkey: "Software\DocumentJournal"; ValueType: string; ValueName: "InstallLocation"; ValueData: "{app}"; Flags: uninsdeletevalue uninsdeletekeyifempty

[Icons]
Name: "{group}\{#AppName}"; Filename: "{app}\Journal.Client.exe"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\Journal.Client.exe"; Tasks: desktopicon

[Code]
var
  RepairLock: TFileStream;
  RepairMarker: String;
  RepairFailed: Boolean;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  AppDir, RegisteredDir, Marker: String;
  ExistingVersion, PackageVersion: Int64;
  Repair, Automatic: Boolean;
  Target: TArrayOfString;
begin
  Result := '';
  if CheckForMutexes('Local\DocumentJournal.Running') then begin
    Result := 'Закройте журнал перед установкой.';
    Exit;
  end;
  AppDir := RemoveBackslashUnlessRoot(ExpandConstant('{app}'));
  Marker := AppDir + '\.update-pending';
  Repair := ExpandConstant('{param:JOURNALREPAIR|0}') = '1';
  Automatic := ExpandConstant('{param:JOURNALAUTO|0}') = '1';
  if RegQueryStringValue(HKCU64, 'Software\DocumentJournal', 'InstallLocation', RegisteredDir)
     and (CompareText(RemoveBackslashUnlessRoot(RegisteredDir), AppDir) <> 0) then begin
    Result := 'Обновление должно устанавливаться поверх журнала в его текущий каталог.';
    Exit;
  end;
  if GetPackedVersion(AppDir + '\Journal.Client.exe', ExistingVersion)
     and StrToVersion('{#AppVersion}.0', PackageVersion)
     and (ComparePackedVersion(ExistingVersion, PackageVersion) > 0) then begin
    Result := 'Нельзя установить более раннюю версию поверх журнала.';
    Exit;
  end;
  if Repair or Automatic or FileExists(Marker) then begin
    if Repair = Automatic then begin
      Result := 'Предыдущее обновление не завершено. Запустите доверенный установщик той же версии с /JOURNALREPAIR=1.';
      Exit;
    end;
    if Repair and (RepairLock = nil) then begin
      try
        RepairLock := TFileStream.Create(AppDir + '\.update-lock', fmOpenReadWrite or fmShareExclusive);
      except
        Result := 'Не удалось получить исключительный доступ к установке журнала.';
        Exit;
      end;
    end;
    if not RegQueryStringValue(HKCU64, 'Software\DocumentJournal', 'InstallLocation', RegisteredDir)
       or not LoadStringsFromFile(Marker, Target) or (GetArrayLength(Target) <> 1) then begin
      Result := 'Этот установщик не соответствует незавершённому обновлению.';
      Exit;
    end;
    if Target[0] <> '{#AppVersion}' then begin
      Result := 'Этот установщик не соответствует незавершённому обновлению.';
      Exit;
    end;
    if Repair then RepairMarker := Marker;
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  InstalledVersion, PackageVersion: Int64;
begin
  if (CurStep = ssDone) and (RepairMarker <> '') then begin
    RepairFailed := not GetPackedVersion(ExpandConstant('{app}\Journal.Client.exe'), InstalledVersion)
      or not StrToVersion('{#AppVersion}.0', PackageVersion)
      or (ComparePackedVersion(InstalledVersion, PackageVersion) <> 0)
      or not DeleteFile(RepairMarker);
    if RepairFailed then Log('Repair could not clear the pending update marker.');
  end;
end;

function GetCustomSetupExitCode: Integer;
begin
  if RepairFailed then Result := 20 else Result := 0;
end;

procedure DeinitializeSetup;
begin
  if RepairLock <> nil then RepairLock.Free;
end;
