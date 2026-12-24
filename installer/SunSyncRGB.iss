#ifndef AppVersion
  #define AppVersion "1.2.0"
#endif

#define AppName "SunSyncRGB"
#define AppPublisher "SunSyncRGB"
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

[Files]
Source: "..\publish\Service\{#AppExeService}"; DestDir: "{app}\Service"; Flags: ignoreversion
Source: "..\publish\Tray\{#AppExeTray}"; DestDir: "{app}\Tray"; Flags: ignoreversion
Source: "..\scripts\service-setup.ps1"; DestDir: "{app}\scripts"; Flags: ignoreversion
Source: "..\LICENSE"; DestDir: "{app}"; Flags: ignoreversion

[Icons]
Name: "{autoprograms}\{#AppName}"; Filename: "{app}\Tray\{#AppExeTray}"; WorkingDir: "{app}\Tray"; Comment: "Launch {#AppName} system tray icon"

[InstallDelete]
; Clean out any leftover DLLs from older non-single-file versions during upgrade
Type: filesandordirs; Name: "{app}\Service\*"
Type: filesandordirs; Name: "{app}\Tray\*"

[Registry]
Root: HKLM; Subkey: "SOFTWARE\Microsoft\Windows\CurrentVersion\Run"; ValueType: string; ValueName: "{#AppName}"; ValueData: """{app}\Tray\{#AppExeTray}"" --autostart"; Flags: uninsdeletevalue; Check: ShouldInstallAutoStart

[Run]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\scripts\service-setup.ps1"" -Action Install -InstallDir ""{app}"" -DataDir ""{commonappdata}\{#AppName}"" {code:GetInstallExtraArgs}"; \
  StatusMsg: "Configuring {#AppName} Windows Service and permissions..."; \
  Flags: runhidden waituntilterminated

Filename: "{app}\Tray\{#AppExeTray}"; \
  Description: "Start {#AppName}"; \
  BeforeInstall: StartSunSyncServiceForFinish; \
  Flags: nowait postinstall runasoriginaluser skipifsilent

[UninstallRun]
Filename: "{sys}\WindowsPowerShell\v1.0\powershell.exe"; \
  Parameters: "-NoProfile -ExecutionPolicy Bypass -File ""{app}\scripts\service-setup.ps1"" -Action Uninstall -InstallDir ""{app}"" -DataDir ""{commonappdata}\{#AppName}"""; \
  RunOnceId: "UninstallSunSyncRGBService"; \
  Flags: runhidden waituntilterminated

[Code]
var
  ProfilesDirPage: TInputDirWizardPage;
  LocationPage: TInputQueryWizardPage;
  SchedulePage: TInputQueryWizardPage;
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

function FormatInvariantTwoDecimals(Value: Extended): string;
var
  Scaled: Integer;
  WholePart: Integer;
  FracPart: Integer;
  SignStr: string;
  FracStr: string;
begin
  Scaled := Round(Value * 100.0);
  if Scaled < 0 then
  begin
    SignStr := '-';
    Scaled := -Scaled;
  end
  else
    SignStr := '';

  WholePart := Scaled div 100;
  FracPart := Scaled mod 100;
  FracStr := IntToStr(FracPart);
  if Length(FracStr) = 1 then
    FracStr := '0' + FracStr;

  Result := SignStr + IntToStr(WholePart) + '.' + FracStr;
end;

procedure DetectDefaultCoordinates(var LatStr: string; var LonStr: string);
var
  TzKey: string;
  BiasDWord: Cardinal;
  SignedBias: Integer;
  ApproxLat: Extended;
  ApproxLon: Extended;
begin
  LatStr := '52.23';
  LonStr := '21.01';

  if RegQueryStringValue(HKEY_LOCAL_MACHINE, 'SYSTEM\CurrentControlSet\Control\TimeZoneInformation', 'TimeZoneKeyName', TzKey) then
  begin
    if TzKey = 'Central European Standard Time' then begin LatStr := '52.23'; LonStr := '21.01'; Exit; end;
    if TzKey = 'W. Europe Standard Time' then begin LatStr := '52.52'; LonStr := '13.40'; Exit; end;
    if TzKey = 'Romance Standard Time' then begin LatStr := '48.86'; LonStr := '2.35'; Exit; end;
    if TzKey = 'Central Europe Standard Time' then begin LatStr := '50.08'; LonStr := '14.44'; Exit; end;
    if TzKey = 'GMT Standard Time' then begin LatStr := '51.51'; LonStr := '-0.13'; Exit; end;
    if TzKey = 'FLE Standard Time' then begin LatStr := '50.45'; LonStr := '30.52'; Exit; end;
    if TzKey = 'E. Europe Standard Time' then begin LatStr := '44.43'; LonStr := '26.10'; Exit; end;
    if TzKey = 'GTB Standard Time' then begin LatStr := '37.98'; LonStr := '23.73'; Exit; end;
    if TzKey = 'Turkey Standard Time' then begin LatStr := '41.01'; LonStr := '28.98'; Exit; end;
    if TzKey = 'Russian Standard Time' then begin LatStr := '55.76'; LonStr := '37.62'; Exit; end;
    if TzKey = 'Eastern Standard Time' then begin LatStr := '40.71'; LonStr := '-74.01'; Exit; end;
    if TzKey = 'Central Standard Time' then begin LatStr := '41.88'; LonStr := '-87.63'; Exit; end;
    if TzKey = 'Mountain Standard Time' then begin LatStr := '39.74'; LonStr := '-104.99'; Exit; end;
    if TzKey = 'Pacific Standard Time' then begin LatStr := '34.05'; LonStr := '-118.24'; Exit; end;
    if TzKey = 'Atlantic Standard Time' then begin LatStr := '44.65'; LonStr := '-63.57'; Exit; end;
    if TzKey = 'E. South America Standard Time' then begin LatStr := '-23.55'; LonStr := '-46.63'; Exit; end;
    if TzKey = 'Argentina Standard Time' then begin LatStr := '-34.60'; LonStr := '-58.38'; Exit; end;
    if TzKey = 'India Standard Time' then begin LatStr := '28.61'; LonStr := '77.21'; Exit; end;
    if TzKey = 'China Standard Time' then begin LatStr := '39.90'; LonStr := '116.40'; Exit; end;
    if TzKey = 'Singapore Standard Time' then begin LatStr := '1.35'; LonStr := '103.82'; Exit; end;
    if TzKey = 'Tokyo Standard Time' then begin LatStr := '35.68'; LonStr := '139.69'; Exit; end;
    if TzKey = 'Korea Standard Time' then begin LatStr := '37.57'; LonStr := '126.98'; Exit; end;
    if TzKey = 'AUS Eastern Standard Time' then begin LatStr := '-33.87'; LonStr := '151.21'; Exit; end;
    if TzKey = 'W. Australia Standard Time' then begin LatStr := '-31.95'; LonStr := '115.86'; Exit; end;
    if TzKey = 'New Zealand Standard Time' then begin LatStr := '-36.85'; LonStr := '174.76'; Exit; end;
    if TzKey = 'South Africa Standard Time' then begin LatStr := '-26.20'; LonStr := '28.05'; Exit; end;
  end;

  if RegQueryDWordValue(HKEY_LOCAL_MACHINE, 'SYSTEM\CurrentControlSet\Control\TimeZoneInformation', 'Bias', BiasDWord) then
  begin
    SignedBias := Integer(BiasDWord);
    ApproxLon := (-SignedBias / 60.0) * 15.0;
    if ApproxLon < -180.0 then ApproxLon := -180.0;
    if ApproxLon > 180.0 then ApproxLon := 180.0;

    ApproxLat := 40.0;
    if (Pos('AUS', TzKey) > 0) or (Pos('South', TzKey) > 0) or (Pos('New Zealand', TzKey) > 0) or (Pos('Tasmania', TzKey) > 0) then
      ApproxLat := -34.0;

    LatStr := FormatInvariantTwoDecimals(ApproxLat);
    LonStr := FormatInvariantTwoDecimals(ApproxLon);
  end;
end;

function TryParseInvariantDouble(S: string; var Value: Extended): Boolean;
var
  I: Integer;
  IsNeg: Boolean;
  SeenDot: Boolean;
  SeenDigit: Boolean;
  IntPart: Extended;
  FracPart: Extended;
  FracScale: Extended;
  Ch: Char;
begin
  Result := False;
  S := Trim(S);
  if Length(S) = 0 then
    Exit;

  I := 1;
  IsNeg := False;
  if S[I] = '-' then
  begin
    IsNeg := True;
    I := I + 1;
  end
  else if S[I] = '+' then
  begin
    I := I + 1;
  end;

  SeenDot := False;
  SeenDigit := False;
  IntPart := 0.0;
  FracPart := 0.0;
  FracScale := 0.1;

  while I <= Length(S) do
  begin
    Ch := S[I];
    if (Ch >= '0') and (Ch <= '9') then
    begin
      SeenDigit := True;
      if not SeenDot then
        IntPart := (IntPart * 10.0) + (Ord(Ch) - Ord('0'))
      else
      begin
        FracPart := FracPart + ((Ord(Ch) - Ord('0')) * FracScale);
        FracScale := FracScale * 0.1;
      end;
    end
    else if (Ch = '.') and (not SeenDot) then
    begin
      SeenDot := True;
    end
    else
      Exit;

    I := I + 1;
  end;

  if not SeenDigit then
    Exit;

  Value := IntPart + FracPart;
  if IsNeg then
    Value := -Value;
  Result := True;
end;

function TryParseHhMm(S: string; var Hour: Integer; var Minute: Integer; var Normalized: string): Boolean;
var
  ColonPos: Integer;
  HStr: string;
  MStr: string;
begin
  Result := False;
  S := Trim(S);
  ColonPos := Pos(':', S);
  if (ColonPos < 2) or (ColonPos >= Length(S)) then
    Exit;

  HStr := Copy(S, 1, ColonPos - 1);
  MStr := Copy(S, ColonPos + 1, Length(S) - ColonPos);
  if (Length(HStr) > 2) or (Length(MStr) <> 2) then
    Exit;

  Hour := StrToIntDef(HStr, -1);
  Minute := StrToIntDef(MStr, -1);
  if (Hour < 0) or (Hour > 23) or (Minute < 0) or (Minute > 59) then
    Exit;

  if Hour < 10 then
    HStr := '0' + IntToStr(Hour)
  else
    HStr := IntToStr(Hour);

  Normalized := HStr + ':' + MStr;
  Result := True;
end;

function TryParseIntStrict(S: string; var Value: Integer): Boolean;
var
  I: Integer;
  Ch: Char;
begin
  Result := False;
  S := Trim(S);
  if Length(S) = 0 then
    Exit;

  I := 1;
  if (S[I] = '-') or (S[I] = '+') then
  begin
    if Length(S) = 1 then
      Exit;
    I := I + 1;
  end;

  while I <= Length(S) do
  begin
    Ch := S[I];
    if (Ch < '0') or (Ch > '9') then
      Exit;
    I := I + 1;
  end;

  Value := StrToIntDef(S, -999999);
  Result := Value <> -999999;
end;

procedure InitializeWizard();
var
  DefaultLat: string;
  DefaultLon: string;
begin
  ExistingConfigDetected := FileExists(ExpandConstant('{commonappdata}\{#AppName}\config.json'));

  ProfilesDirPage := CreateInputDirPage(
    wpSelectDir,
    'OpenRGB Profiles Folder',
    'Where does OpenRGB store your saved profiles?',
    'Select the folder containing your OpenRGB profile files (.orp or .json). You can change this anytime via "Open config" in the tray menu.',
    False,
    '');
  ProfilesDirPage.Add('Profiles folder:');
  ProfilesDirPage.Values[0] := DetectDefaultProfilesDir();

  DetectDefaultCoordinates(DefaultLat, DefaultLon);

  LocationPage := CreateInputQueryPage(
    ProfilesDirPage.ID,
    'Solar Location',
    'Used to calculate local sunrise and sunset times.',
    'SunSyncRGB calculates sun position completely offline on your PC. Approximate coordinates were pre-filled from your Windows time zone — adjust them for exact local sunset times.');
  LocationPage.Add('Latitude (-90 to 90, e.g. 52.23):', False);
  LocationPage.Add('Longitude (-180 to 180, e.g. 21.01):', False);
  LocationPage.Values[0] := DefaultLat;
  LocationPage.Values[1] := DefaultLon;

  SchedulePage := CreateInputQueryPage(
    LocationPage.ID,
    'Daily Schedule',
    'Configure auto-revert and optional 3-stage night timing.',
    'Auto-revert returns manual profile selections and Force night back to Auto at the chosen time (day and night transitions themselves follow sunrise and sunset). The two night settings below apply only if you add an optional _mid profile.');
  SchedulePage.Add('Auto-revert time (HH:mm, 24h):', False);
  SchedulePage.Add('Earliest night start for 3-profile themes (HH:mm):', False);
  SchedulePage.Add('Minutes after sunset for 3-profile themes:', False);
  SchedulePage.Values[0] := '05:00';
  SchedulePage.Values[1] := '22:00';
  SchedulePage.Values[2] := '120';
end;

function ShouldSkipPage(PageID: Integer): Boolean;
begin
  Result := False;
  if ExistingConfigDetected and
     ((PageID = ProfilesDirPage.ID) or (PageID = LocationPage.ID) or (PageID = SchedulePage.ID)) then
    Result := True;
end;

function GetInstallExtraArgs(Param: string): string;
var
  Args: string;
begin
  Args := '';
  if not ExistingConfigDetected then
  begin
    Args :=
      '-ProfilesDir "' + Trim(ProfilesDirPage.Values[0]) + '" ' +
      '-Latitude "' + Trim(LocationPage.Values[0]) + '" ' +
      '-Longitude "' + Trim(LocationPage.Values[1]) + '" ' +
      '-AutoRevertTime "' + Trim(SchedulePage.Values[0]) + '" ' +
      '-NightEarliestStartTime "' + Trim(SchedulePage.Values[1]) + '" ' +
      '-SunsetOffsetMinutes "' + Trim(SchedulePage.Values[2]) + '"';
  end;

  if not WizardSilent then
  begin
    if Length(Args) > 0 then
      Args := Args + ' ';
    Args := Args + '-NoStart';
  end;

  Result := Args;
end;

function ShouldInstallAutoStart(): Boolean;
begin
  Result := not ExistingConfigDetected;
end;

function NextButtonClick(CurPageID: Integer): Boolean;
var
  DirPath: string;
  LatVal: Extended;
  LonVal: Extended;
  RevHour: Integer;
  RevMin: Integer;
  RevNorm: string;
  NightHour: Integer;
  NightMin: Integer;
  NightNorm: string;
  OffsetVal: Integer;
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
  end
  else if CurPageID = LocationPage.ID then
  begin
    if (not TryParseInvariantDouble(LocationPage.Values[0], LatVal)) or
       (not TryParseInvariantDouble(LocationPage.Values[1], LonVal)) or
       (LatVal < -90.0) or (LatVal > 90.0) or (LonVal < -180.0) or (LonVal > 180.0) then
    begin
      MsgBox('Please enter valid coordinates: Latitude between -90 and 90, and Longitude between -180 and 180 (use a dot for decimals, e.g. 52.23).', mbError, MB_OK);
      Result := False;
    end;
  end
  else if CurPageID = SchedulePage.ID then
  begin
    if not TryParseHhMm(SchedulePage.Values[0], RevHour, RevMin, RevNorm) then
    begin
      MsgBox('Please enter Auto-revert time in 24-hour HH:mm format (for example 05:00).', mbError, MB_OK);
      Result := False;
      Exit;
    end;

    if (not TryParseHhMm(SchedulePage.Values[1], NightHour, NightMin, NightNorm)) or
       ((NightHour < 16) and ((NightHour > 2) or ((NightHour = 2) and (NightMin > 0)))) then
    begin
      MsgBox('Please enter Earliest night start in 24-hour HH:mm format between 16:00 and 02:00 (for example 22:00).', mbError, MB_OK);
      Result := False;
      Exit;
    end;

    if (not TryParseIntStrict(SchedulePage.Values[2], OffsetVal)) or (OffsetVal < -120) or (OffsetVal > 360) then
    begin
      MsgBox('Please enter Minutes after sunset as a whole number between -120 and 360 (for example 120).', mbError, MB_OK);
      Result := False;
      Exit;
    end;

    SchedulePage.Values[0] := RevNorm;
    SchedulePage.Values[1] := NightNorm;
    SchedulePage.Values[2] := IntToStr(OffsetVal);
  end;
end;

procedure StartSunSyncServiceForFinish();
var
  ResultCode: Integer;
begin
  Exec(ExpandConstant('{sys}\sc.exe'), 'start {#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(600);
end;

function PrepareToInstall(var NeedsRestart: Boolean): string;
var
  ResultCode: Integer;
begin
  Result := '';
  Exec(ExpandConstant('{sys}\taskkill.exe'), '/F /IM {#AppExeTray}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Exec(ExpandConstant('{sys}\sc.exe'), 'stop {#ServiceName}', '', SW_HIDE, ewWaitUntilTerminated, ResultCode);
  Sleep(1000);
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
