; Built by release.ps1, which passes Version, Source and Output.
#define PawnIOVersion "2.2.0"
#define PawnIOUrl "https://github.com/namazso/PawnIO.Setup/releases/download/2.2.0/PawnIO_setup.exe"
#define PawnIOHash "1f519a22e47187f70a1379a48ca604981c4fcf694f4e65b734aaa74a9fba3032"

[Setup]
AppId={{6B0E6B0C-3C5C-4C1B-9C0C-7B1B0F2C8E41}
AppName=Boot Camp Fan
AppVersion={#Version}
AppPublisher=RukiaOnodera
AppPublisherURL=https://github.com/RukiaOnodera/BootCampFan
DefaultDirName={autopf}\Boot Camp Fan
DisableProgramGroupPage=yes
DisableDirPage=auto
PrivilegesRequired=admin
ArchitecturesAllowed=x64compatible
ArchitecturesInstallIn64BitMode=x64compatible
MinVersion=10.0.17763
WizardStyle=modern
SetupIconFile=..\src\app.ico
UninstallDisplayIcon={app}\BootCampFan.exe
Compression=lzma2/max
SolidCompression=yes
CloseApplications=no
OutputDir={#Output}
OutputBaseFilename=BootCampFan-{#Version}-setup

[Languages]
Name: "ja"; MessagesFile: "compiler:Languages\Japanese.isl"

[Tasks]
Name: "desktopicon"; Description: "{cm:CreateDesktopIcon}"; Flags: unchecked

[InstallDelete]
; Files of an older version must not linger. settings.ini is kept.
Type: files; Name: "{app}\*.dll"

[Files]
Source: "{#Source}\*"; DestDir: "{app}"; Excludes: "settings.ini"; Flags: ignoreversion recursesubdirs

[Icons]
Name: "{autoprograms}\Boot Camp Fan"; Filename: "{app}\BootCampFan.exe"
Name: "{autodesktop}\Boot Camp Fan"; Filename: "{app}\BootCampFan.exe"; Tasks: desktopicon

[Run]
Filename: "{app}\BootCampFan.exe"; Description: "{cm:LaunchProgram,Boot Camp Fan}"; Flags: nowait postinstall skipifsilent runascurrentuser

[UninstallRun]
Filename: "{app}\BootCampFan.exe"; Parameters: "--exit"; RunOnceId: "Exit"
Filename: "{sys}\schtasks.exe"; Parameters: "/Delete /F /TN BootCampFan"; Flags: runhidden; RunOnceId: "AutoStart"

[UninstallDelete]
Type: files; Name: "{app}\settings.ini"

[Code]
const
  ErrorRestartRequired = 3010;
  ErrorMarkedForDelete = 1072;

function PawnIONeeded: Boolean;
var
  Installed: String;
  Have, Want: Int64;
begin
  Result := True;
  if RegQueryStringValue(HKLM64, 'SOFTWARE\Microsoft\Windows\CurrentVersion\Uninstall\PawnIO', 'DisplayVersion', Installed) then
    if StrToVersion(Installed, Have) and StrToVersion('{#PawnIOVersion}', Want) then
      Result := ComparePackedVersion(Have, Want) < 0;
end;

function IsT2Mac: Boolean;
var
  Maker, Model: String;
begin
  RegQueryStringValue(HKLM64, 'HARDWARE\DESCRIPTION\System\BIOS', 'SystemManufacturer', Maker);
  RegQueryStringValue(HKLM64, 'HARDWARE\DESCRIPTION\System\BIOS', 'SystemProductName', Model);
  Result := (Maker = 'Apple Inc.') and (
    (Pos('MacBookPro15,', Model) = 1) or (Pos('MacBookPro16,', Model) = 1) or
    (Pos('MacBookAir8,', Model) = 1) or (Pos('MacBookAir9,', Model) = 1) or
    (Pos('Macmini8,', Model) = 1) or (Pos('iMac20,', Model) = 1) or
    (Pos('iMacPro1,', Model) = 1) or (Pos('MacPro7,', Model) = 1));
end;

function InitializeSetup: Boolean;
begin
  Result := IsT2Mac;
  if not Result then
    Result := SuppressibleMsgBox('このアプリはT2チップ搭載のIntel Mac（2018〜2020年頃の機種）専用です。このPCでは動作しない見込みです。続けますか？',
      mbConfirmation, MB_YESNO or MB_DEFBUTTON2, IDNO) = IDYES;
end;

function UpdateReadyMemo(Space, NewLine, MemoUserInfoInfo, MemoDirInfo, MemoTypeInfo, MemoComponentsInfo, MemoGroupInfo, MemoTasksInfo: String): String;
begin
  Result := MemoDirInfo;
  if MemoTasksInfo <> '' then
    Result := Result + NewLine + NewLine + MemoTasksInfo;
  if PawnIONeeded then
    Result := Result + NewLine + NewLine + '追加でインストールするドライバ:' + NewLine + Space +
      'PawnIO {#PawnIOVersion}（ファンの制御に必要。公式サイトからダウンロードします）';
end;

function InstallPawnIO(var NeedsRestart: Boolean): String;
var
  Page: TOutputMarqueeProgressWizardPage;
  Code: Integer;
begin
  Result := '';
  Page := CreateOutputMarqueeProgressPage('ドライバの準備', 'PawnIOをダウンロードしてインストールしています。');
  Page.Show;
  try
    try
      Page.Animate;
      { The hash pins the exact official file, so a tampered download is never run. }
      DownloadTemporaryFile('{#PawnIOUrl}', 'PawnIO_setup.exe', '{#PawnIOHash}', nil);
    except
      Result := 'PawnIOをダウンロードできませんでした。インターネット接続を確認してください。' + #13#10 + GetExceptionMessage;
      Exit;
    end;
    if not Exec(ExpandConstant('{tmp}\PawnIO_setup.exe'), '-install -silent', '', SW_HIDE, ewWaitUntilTerminated, Code) then
      Result := 'PawnIOのインストーラーを起動できませんでした。' + SysErrorMessage(Code)
    else if Code = ErrorRestartRequired then
      NeedsRestart := True
    else if Code = ErrorMarkedForDelete then
    begin
      NeedsRestart := True;
      Result := '以前のPawnIOの削除が終わっていません。Windowsを再起動してから、もう一度実行してください。';
    end
    else if Code <> 0 then
      Result := 'PawnIOのインストールに失敗しました（コード ' + IntToStr(Code) + '）。';
  finally
    Page.Hide;
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
var
  Code: Integer;
  Driver: String;
begin
  Result := '';
  if FileExists(ExpandConstant('{app}\BootCampFan.exe')) then
    Exec(ExpandConstant('{app}\BootCampFan.exe'), '--exit', '', SW_HIDE, ewWaitUntilTerminated, Code);
  if CheckForMutexes('BootCampFan.Instance') then
  begin
    Result := 'Boot Camp Fanが動作中です。通知領域のアイコンを右クリックして終了してから、もう一度実行してください。';
    Exit;
  end;
  if PawnIONeeded then
  begin
    Driver := InstallPawnIO(NeedsRestart);
    Result := Driver;
  end;
end;
