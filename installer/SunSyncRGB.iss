#ifndef AppVersion
  #define AppVersion "1.0.0"
#endif

#define AppName "SunSyncRGB"
#define AppPublisher "SunSyncRGB Contributors"
#define AppExeTray "SunSyncRGB.Tray.exe"
#define AppExeService "SunSyncRGB.Service.exe"
#define ServiceName "SunSyncRGBService"

[Setup]
AppId={{7E8A5C2D-4B19-4F03-9E6A-2D1C8B3A5F10}
AppName={#AppName}
AppVersion={#AppVersion}
AppVerName={#AppName} {#AppVersion}
AppPublisher={#AppPublisher}
DefaultDirName={autopf}\{#AppName}
DefaultGroupName={#AppName}
DisableProgramGroupPage=yes
LicenseFile=..\LICENSE
SetupIconFile=..\assets\icon.ico
UninstallDisplayIcon={app}\Tray\{#AppExeTray}
OutputDir=Output
OutputBaseFilename=SunSyncRGB-Setup-{#AppVersion}
Compression=lzma2/max
SolidCompression=yes
WizardStyle=modern
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
CloseApplications=no
RestartApplications=no

[Languages]
Name: "english"; MessagesFile: "compiler:Default.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; GroupDescription: "{cm:AdditionalIcons}"; Flags: unchecked

[Files]
Source: "..\publish\Service\{#AppExeService}"; DestDir: "{app}\Service"; Flags: ignoreversion
Source: "..\publish\Tray\{#AppExeTray}"; DestDir: "{app}\Tray"; Flags: ignoreversion
Source: "..\scripts\service-setup.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\Tray\{#AppExeTray}"; WorkingDir: "{app}\Tray"; Comment: "Launch {#AppName} system tray icon"
Name: "{autodesktop}\{#AppName}"; Filename: "{app}\Tray\{#AppExeTray}"; WorkingDir: "{app}\Tray"; Comment: "Launch {#AppName} system tray icon"; Tasks: desktopicon

[InstallDelete]
; Clean out any leftover DLLs from older non-single-file versions during upgrade
Type: filesandordirs; Name: "{app}\Service\*"
Type: filesandordirs; Name: "{app}\Tray\*"

[Registry]
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\Tray\{#AppExeTray}"""; Flags: uninsdeletevalue

[Run]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\scripts\service-setup.ps1"" -Action Install -InstallDir ""{app}"" -DataDir ""{commonappdata}\{#AppName}"" -ProfilesDir ""{code:GetProfilesDir}"""; \
  StatusMsg: "Configuring {#AppName} Windows Service and permissions..."; \
  Flags: runhidden waituntilterminated

Filename: "{app}\Tray\{#AppExeTray}"; \
  Description: "Launch {#AppName} tray icon"; \
  Flags: nowait postinstall runasoriginaluser skipifsilent

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\scripts\service-setup.ps1"" -Action Uninstall -InstallDir ""{app}"" -DataDir ""{commonappdata}\{#AppName}"""; \
  RunOnceId: "UninstallSunSyncRGBService"; \
  Flags: runhidden waituntilterminated

[Code]
var
  ProfilesDirPage: TInputDirWizardPage;
  ExistingConfigDetected: Boolean;

function DetectDefaultProfilesDir(): string;
var
  ServiceProfilesDir: string;
  UserProfilesDir: string;
begin
  ServiceProfilesDir := ExpandConstant('{commonpf}\OpenRGB\service_config\profiles');
  if DirExists(ServiceProfilesDir) then
  begin
    Result := ServiceProfilesDir;
    Exit;
  end;

  UserProfilesDir := ExpandConstant('{userappdata}\OpenRGB');
  if DirExists(UserProfilesDir) then
  begin
    Result := UserProfilesDir;
    Exit;
  end;

  Result := ServiceProfilesDir;
end;

procedure InitializeWizard();
begin
  ExistingConfigDetected := FileExists(ExpandConstant('{commonappdata}\{#AppName}\config.json'));

  ProfilesDirPage := CreateInputDirPage(
    wpSelectDir,
    'Select OpenRGB Profiles Folder',
    'Where does OpenRGB store your saved profiles (.orp / .json)?',
    'SunSyncRGB will be granted Read-only access to this folder. You can change this later in C:\ProgramData\SunSyncRGB\config.json.',
    False,
    '');
  ProfilesDirPage.Add('OpenRGB profiles folder:');
  ProfilesDirPage.Values[0] := DetectDefaultProfilesDir();
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if (PageID = ProfilesDirPage.ID) and ExistingConfigDetected then
    Result := True;
end;

function GetProfilesDir(Param: string): string;
begin
  if ExistingConfigDetected then
    Result := ''
  else
    Result := ProfilesDirPage.Values[0];
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  DirPath: string;
begin
  Result := True;
  if CurPageID = ProfilesDirPage.ID then
  begin
    DirPath := Trim(ProfilesDirPage.Values[0]);
    if (Length(DirPath) < 3) or (Copy(DirPath, 1, 2) = '\\') or (Copy(DirPath, 2, 1) <> ':') then
    begin
      MsgBox('Please enter a local absolute directory path (for example: C:\Program Files\OpenRGB\service_config\profiles). UNC/network paths are not allowed.', mbError, MB_OK);
      Result := False;
    end;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  ResultCode: Integer;
begin
  Result := '';
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExeTray}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop {#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(500);
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  DataDir: string;
begin
  if (CurUninstallStep = usPostUninstall) and (not UninstallSilent) then
  begin
    DataDir := ExpandConstant('{commonappdata}\{#AppName}');
    if DirExists(DataDir) then
    begin
      if MsgBox('Do you also want to remove SunSyncRGB configuration, state, and logs in ' + DataDir + '?', mbConfirmation, MB_YESNO or MB_DEFBUTTON2) = IDYES then
      begin
        DelTree(DataDir, True, True, True);
      end;
    end;
  end;
end;
