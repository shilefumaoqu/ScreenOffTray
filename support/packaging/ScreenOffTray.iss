; Compile only with pinned Inno Setup 7.1.0. Main build supplies /DSourceRoot=<allowlisted payload>.
#ifndef SourceRoot
  #define SourceRoot AddBackslash(SourcePath) + "暂存\payload"
#endif

#ifndef ReleaseVersion
#define ReleaseVersion "0.3.5"
#endif
#ifndef RollbackOnly
#define RollbackOnly "0"
#endif
#ifndef ExpectedMediaHash
#error Missing verified media DLL hash
#endif
#ifndef VerifierFile
#define VerifierFile AddBackslash(SourceRoot) + "ScreenOffTray.DriverSetup.exe"
#endif
#ifndef PackageSuffix
#define PackageSuffix "Setup-x64"
#endif

#if FileExists(AddBackslash(SourceRoot) + "ScreenOffTray.Settings.exe")
#define HasSettingsUi "1"
#else
#define HasSettingsUi "0"
#endif
#if (HasSettingsUi == "0") && (RollbackOnly == "0")
#error Normal installer requires the settings UI payload.
#endif
#if (RollbackOnly == "0")
#if !FileExists(AddBackslash(SourceRoot) + "WebView2Loader.dll")
#error Normal installer requires the WebView2 SDK payload.
#endif
#endif

[Setup]
AppId={{F8732557-3873-4D44-ABF7-D267AF16E126}
AppName=ScreenOffTray
AppVersion={#ReleaseVersion}
AppVerName=ScreenOffTray {#ReleaseVersion}
VersionInfoVersion={#ReleaseVersion}
DefaultDirName={autopf64}\ScreenOffTray
DisableDirPage=no
DefaultGroupName=ScreenOffTray
DisableProgramGroupPage=yes
PrivilegesRequired=admin
SetupArchitecture=x64
ArchitecturesAllowed=x64os
ArchitecturesInstallIn64BitMode=x64os
MinVersion=10.0.19045
AppMutex=Local\ScreenOffTray
CloseApplications=no
RestartApplications=no
RestartIfNeededByRun=no
AlwaysRestart=no
AllowCancelDuringInstall=no
OutputDir=产物
OutputBaseFilename=ScreenOffTray-{#ReleaseVersion}-{#PackageSuffix}
Compression=lzma2
SolidCompression=yes
WizardStyle=modern dynamic polar hidebevels
WizardImageFile=Assets\wizard-side-light.png
WizardImageFileDynamicDark=Assets\wizard-side-dark.png
WizardSmallImageFile=Assets\wizard-small.png
WizardSmallImageFileDynamicDark=Assets\wizard-small.png
WizardBackImageFile=Assets\wizard-back-light.png
WizardBackImageFileDynamicDark=Assets\wizard-back-dark.png
WizardBackImageOpacity=210
WizardImageOpacity=235
SetupIconFile=..\resources\图标\ScreenOffTray.ico
UninstallDisplayIcon={app}\ScreenOffTray.exe
UninstallFilesDir={app}\卸载
SetupLogging=yes
; Publisher is intentionally omitted until the owner supplies actual publisher/signing identity.
; Setup only moves an existing matching HKCU startup command during relocation.

[Languages]
Name: "chinesesimp"; MessagesFile: "compiler:Languages\ChineseSimplified.isl"

[Files]
; Exact package allowlist. No recursive file collection or system/runtime/tool payloads.
Source: "{#SourceRoot}\ScreenOffTray.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\ScreenOffTray.exe.config"; DestDir: "{app}"; Flags: ignoreversion
#if HasSettingsUi == "1"
Source: "{#SourceRoot}\ScreenOffTray.Settings.exe"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\ScreenOffTray.Settings.exe.config"; DestDir: "{app}"; Flags: ignoreversion
#endif
Source: "{#SourceRoot}\ScreenOffTray.DriverSetup.exe"; DestDir: "{app}"; Flags: ignoreversion
#if RollbackOnly == "0"
Source: "{#SourceRoot}\Microsoft.Web.WebView2.Core.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\Microsoft.Web.WebView2.Wpf.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\WebView2Loader.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\Licenses\WebView2-SDK-License.txt"; DestDir: "{app}\Licenses"; Flags: ignoreversion
Source: "{#SourceRoot}\screenoff_media.dll"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\Licenses\Rust-ThirdParty.txt"; DestDir: "{app}\Licenses"; Flags: ignoreversion
Source: "{#SourceRoot}\Driver\MttVDD.inf"; DestDir: "{app}\Driver"; Flags: ignoreversion; Check: NeedDriverFiles
Source: "{#SourceRoot}\Driver\MttVDD.dll"; DestDir: "{app}\Driver"; Flags: ignoreversion; Check: NeedDriverFiles
Source: "{#SourceRoot}\Driver\mttvdd.cat"; DestDir: "{app}\Driver"; Flags: ignoreversion; Check: NeedDriverFiles
#endif
Source: "{#SourceRoot}\帮助.html"; DestDir: "{app}"; Flags: ignoreversion
Source: "{#SourceRoot}\配置模板\默认设置说明.json"; DestDir: "{app}\配置模板"; Flags: ignoreversion
Source: "{#SourceRoot}\Licenses\Virtual-Display-Driver-MIT.txt"; DestDir: "{app}\Licenses"; Flags: ignoreversion
Source: "{#SourceRoot}\Licenses\第三方材料说明.md"; DestDir: "{app}\Licenses"; Flags: ignoreversion
Source: "{#SourceRoot}\Licenses\Inno-Setup-License.txt"; DestDir: "{app}\Licenses"; Flags: ignoreversion
#if FileExists(AddBackslash(SourceRoot) + "Licenses\DisplayConfig-MIT.txt")
Source: "{#SourceRoot}\Licenses\DisplayConfig-MIT.txt"; DestDir: "{app}\Licenses"; Flags: ignoreversion
#endif

Source: "{#VerifierFile}"; DestName: "ScreenOffTray.UpgradeCheck.exe"; Flags: dontcopy

[Icons]
Name: "{group}\ScreenOffTray"; Filename: "{app}\ScreenOffTray.exe"
Name: "{group}\使用帮助"; Filename: "{app}\帮助.html"

[Code]
var
  HelperCode: Integer;
  LastLoggedProgress: Integer;
  DriverReady: Boolean;
  PostInstallFailed: Boolean;
  IsUpgrade: Boolean;
  ResumeFirstInstall: Boolean;
  PreviousDirectory: String;
#if RollbackOnly == "0"
  PreviousUninstallBase: String;
#endif
const
  ProductUninstallKey = 'Software\Microsoft\Windows\CurrentVersion\Uninstall\{F8732557-3873-4D44-ABF7-D267AF16E126}_is1';
  StartupRunKey = 'Software\Microsoft\Windows\CurrentVersion\Run';
function IsFreshInstall: Boolean;
begin
  Result := not IsUpgrade;
end;

function IsRelocatingUpgrade: Boolean;
begin
  Result := IsUpgrade and
    (CompareText(RemoveBackslashUnlessRoot(WizardDirValue), RemoveBackslashUnlessRoot(PreviousDirectory)) <> 0);
end;

function RequiresRegisteredDirectory: Boolean;
begin
  Result := IsUpgrade and (('{#RollbackOnly}' = '1') or
    (ExpandConstant('{param:UPDATEONLY|0}') = '1') or ResumeFirstInstall);
end;

#if RollbackOnly == "0"
function NeedDriverFiles: Boolean;
begin
  Result := IsFreshInstall or IsRelocatingUpgrade;
end;

const
  ProductFiles = 'ScreenOffTray.exe|ScreenOffTray.exe.config|ScreenOffTray.Settings.exe|ScreenOffTray.Settings.exe.config|' +
    'ScreenOffTray.DriverSetup.exe|Microsoft.Web.WebView2.Core.dll|Microsoft.Web.WebView2.Wpf.dll|WebView2Loader.dll|' +
    'screenoff_media.dll|帮助.html|配置模板\默认设置说明.json|Licenses\WebView2-SDK-License.txt|' +
    'Licenses\Rust-ThirdParty.txt|Licenses\Virtual-Display-Driver-MIT.txt|Licenses\第三方材料说明.md|' +
    'Licenses\Inno-Setup-License.txt|Licenses\DisplayConfig-MIT.txt|Driver\MttVDD.inf|Driver\MttVDD.dll|Driver\mttvdd.cat';
  ProductSubdirectories = '配置模板|Licenses|Driver|卸载';
  FileAttributeDirectory = $10;
  FileAttributeReparsePoint = $400;
  InvalidFileAttributes = $FFFFFFFF;

function GetPathAttributes(Path: String): Cardinal;
  external 'GetFileAttributesW@kernel32.dll stdcall setuponly';

function PlainDirectoryPath(const Path: String; AllowMissing: Boolean): Boolean;
var Directory, Parent: String;
    Attributes: Cardinal;
    ErrorCode: Integer;
begin
  Result := False;
  Directory := RemoveBackslashUnlessRoot(ExpandFileName(Path));
  repeat
    Attributes := GetPathAttributes(Directory);
    if Attributes = InvalidFileAttributes then begin
      ErrorCode := DLLGetLastError;
      if not AllowMissing or ((ErrorCode <> 2) and (ErrorCode <> 3)) then Exit;
    end else if ((Attributes and FileAttributeDirectory) = 0) or
      ((Attributes and FileAttributeReparsePoint) <> 0) then Exit;
    if CompareText(Directory, AddBackslash(ExtractFileDrive(Directory))) = 0 then Break;
    Parent := ExtractFileDir(Directory);
    if (Parent = '') or (Parent = Directory) then Break;
    Directory := Parent;
  until False;
  Result := True;
end;

function CheckDestination(const Directory: String): String;
var Files, Subdirectories: TArrayOfString;
    I: Integer;
    Path: String;
    Attributes: Cardinal;
    ErrorCode: Integer;
    Entry: TFindRec;
begin
  Result := '';
  if IsRelocatingUpgrade then begin
    Result := '所选目录或子目录不可访问，或包含重解析点。请选择 ScreenOffTray 的专用安装目录。';
    if not PlainDirectoryPath(Directory, True) then Exit;
    Subdirectories := StringSplit(ProductSubdirectories, ['|'], stAll);
    for I := 0 to GetArrayLength(Subdirectories) - 1 do
      if not PlainDirectoryPath(AddBackslash(Directory) + Subdirectories[I], True) then Exit;
  end;
  if FileExists(AddBackslash(Directory) + 'ScreenOffTray.exe') or
    FileExists(AddBackslash(Directory) + 'ScreenOffTray.DriverSetup.exe') then begin
    Result := '所选目录已有未登记的 ScreenOffTray 程序。请选择其他安装目录。'; Exit;
  end;
  if FileExists(AddBackslash(Directory) + 'Microsoft.Web.WebView2.Core.dll') or
    FileExists(AddBackslash(Directory) + 'Microsoft.Web.WebView2.Wpf.dll') or
    FileExists(AddBackslash(Directory) + 'WebView2Loader.dll') then begin
    Result := '所选目录已有 WebView2 程序组件。请选择 ScreenOffTray 的专用安装目录。'; Exit;
  end;
  Result := '';
  if not IsRelocatingUpgrade then Exit;
  Files := StringSplit(ProductFiles, ['|'], stAll);
  for I := 0 to GetArrayLength(Files) - 1 do begin
    Path := AddBackslash(Directory) + Files[I];
    Attributes := GetPathAttributes(Path);
    ErrorCode := DLLGetLastError;
    if (Attributes <> InvalidFileAttributes) or ((ErrorCode <> 2) and (ErrorCode <> 3)) then begin
      Result := '所选目录已有同名文件或无法核实目标文件。请选择其他安装目录。'; Exit;
    end;
  end;
  { An existing uninstall log must never be adopted from the destination. }
  if FindFirst(AddBackslash(Directory) + '卸载\*', Entry) then begin
    try
      repeat
        if (Entry.Name <> '.') and (Entry.Name <> '..') then begin
          Result := '所选目录的卸载子目录已有文件。请选择其他安装目录。'; Exit;
        end;
      until not FindNext(Entry);
    finally
      FindClose(Entry);
    end;
  end;
end;

function RegisteredUninstallBase(const Directory: String): String;
var Command, ExePath, Name: String;
    I: Integer;
begin
  Result := '';
  if not RegQueryStringValue(HKLM64, ProductUninstallKey, 'UninstallString', Command) then Exit;
  ExePath := RemoveQuotes(Command);
  Name := ExtractFileName(ExePath);
  if (Length(Name) <> 12) or (CompareText(Copy(Name, 1, 5), 'unins') <> 0) or
    (CompareText(ExtractFileExt(Name), '.exe') <> 0) then Exit;
  for I := 6 to 8 do
    if (Name[I] < '0') or (Name[I] > '9') then Exit;
  if CompareText(ExePath, AddBackslash(Directory) + '卸载\' + Name) = 0 then
    Result := ChangeFileExt(ExePath, '');
end;

procedure RemoveOldPackageFile(const Path: String);
var Attributes: Cardinal;
begin
  if not PlainDirectoryPath(ExtractFileDir(Path), False) then Exit;
  Attributes := GetPathAttributes(Path);
  if (Attributes = InvalidFileAttributes) or
    ((Attributes and (FileAttributeDirectory or FileAttributeReparsePoint)) <> 0) then Exit;
  if not DeleteFile(Path) then Log('Relocation left an old package file: ' + Path);
end;

procedure CompleteRelocation;
var StartupValue, OldExe, NewExe, NewDirectory, RegisteredDirectory, Path: String;
    Files, Subdirectories: TArrayOfString;
    I: Integer;
begin
  NewDirectory := ExpandConstant('{app}');
  if not RegQueryStringValue(HKLM64, ProductUninstallKey, 'Inno Setup: App Path', RegisteredDirectory) or
    (CompareText(RemoveBackslashUnlessRoot(RegisteredDirectory), RemoveBackslashUnlessRoot(NewDirectory)) <> 0) or
    (RegisteredUninstallBase(NewDirectory) = '') then
    RaiseException('无法核实新安装目录的登记信息，已保留旧目录。请查看安装日志。');
  OldExe := AddBackslash(PreviousDirectory) + 'ScreenOffTray.exe';
  NewExe := ExpandConstant('{app}\ScreenOffTray.exe');
  if RegQueryStringValue(HKCU, StartupRunKey, 'ScreenOffTray', StartupValue) then begin
    if CompareText(StartupValue, '"' + OldExe + '"') = 0 then
      NewExe := '"' + NewExe + '"'
    else if CompareText(StartupValue, OldExe) <> 0 then
      NewExe := '';
    if (NewExe <> '') and (not RegWriteStringValue(HKCU, StartupRunKey, 'ScreenOffTray', NewExe)) then begin
      Log('Relocation could not update the startup command; the old installation files were kept.');
      Exit;
    end;
  end;
  Files := StringSplit(ProductFiles, ['|'], stAll);
  for I := 0 to GetArrayLength(Files) - 1 do
    RemoveOldPackageFile(AddBackslash(PreviousDirectory) + Files[I]);
  if PreviousUninstallBase <> '' then begin
    RemoveOldPackageFile(PreviousUninstallBase + '.exe');
    RemoveOldPackageFile(PreviousUninstallBase + '.dat');
    RemoveOldPackageFile(PreviousUninstallBase + '.msg');
  end;
  Subdirectories := StringSplit(ProductSubdirectories, ['|'], stAll);
  for I := 0 to GetArrayLength(Subdirectories) - 1 do begin
    Path := AddBackslash(PreviousDirectory) + Subdirectories[I];
    if PlainDirectoryPath(Path, False) then RemoveDir(Path);
  end;
  if PlainDirectoryPath(PreviousDirectory, False) then RemoveDir(PreviousDirectory);
end;
#endif
#if RollbackOnly == "1"
function ReadRollbackVersion(const Name: String; var LowVersion: Cardinal): Boolean;
var HighVersion: Cardinal;
begin
  Result := False;
  if not GetVersionNumbers(AddBackslash(WizardDirValue) + Name, HighVersion, LowVersion) then Exit;
  Result := (HighVersion = 2) and ((LowVersion = 393216) or (LowVersion = 458752));
end;

function CanRollbackCandidate: Boolean;
var MainVersion, SettingsVersion, HelperVersion: Cardinal;
    MediaFile: String;
begin
  Result := False;
  if not ReadRollbackVersion('ScreenOffTray.exe', MainVersion) or
    not ReadRollbackVersion('ScreenOffTray.Settings.exe', SettingsVersion) or
    not ReadRollbackVersion('ScreenOffTray.DriverSetup.exe', HelperVersion) then Exit;
  Result := (MainVersion = 458752) or (SettingsVersion = 458752) or (HelperVersion = 458752);
  if Result then Exit;
  MediaFile := AddBackslash(WizardDirValue) + 'screenoff_media.dll';
  try
    if FileExists(MediaFile) then
      Result := CompareText(GetSHA256OfFile(MediaFile), '{#ExpectedMediaHash}') = 0;
  except
    Log('Cannot verify media DLL from partially rolled-back candidate: ' + GetExceptionMessage);
  end;
end;
#endif
function VerifyUpgradeDirectory(const Directory, VerifyMode: String; AfterCopy: Boolean): String;
var Code: Integer;
    ArgumentDirectory: String;
begin
  Result := '';
  ArgumentDirectory := RemoveBackslashUnlessRoot(Directory);
  if PathEndsWith(ArgumentDirectory, '\', False) then
    ArgumentDirectory := ArgumentDirectory + '\';
  Log('Upgrade verifier mode: ' + VerifyMode + '; directory=' + Directory);
  if not Exec(ExpandConstant('{tmp}\ScreenOffTray.UpgradeCheck.exe'),
    VerifyMode + ' --app-dir "' + ArgumentDirectory + '"', ExpandConstant('{tmp}'), SW_HIDE, ewWaitUntilTerminated, Code) then begin
    if AfterCopy then
      Result := '无法启动安装核验助手，未启动新版程序。请查看安装日志。'
    else
      Result := '无法启动安装核验助手，程序文件尚未覆盖。请查看安装日志。';
  end
  else if Code <> 0 then begin
    Log('Upgrade verifier was rejected: mode=' + VerifyMode + '; exit=' + IntToStr(Code));
    if (VerifyMode = '--verify-processes') and AfterCopy then
      Result := '复制后无法确认程序、设置窗口与恢复守护均已退出，未启动新版程序。请从托盘正常退出，等显示恢复结束后查看安装状态。'
    else if VerifyMode = '--verify-processes' then
      Result := '文件尚未替换。旧程序、设置窗口或恢复守护仍在运行，或无法核实其退出。请从托盘正常退出，等显示恢复结束后重试。'
    else if ResumeFirstInstall then
      Result := '首次安装续跑的驱动核验未通过（' + IntToStr(Code) + '）。请确认已按首次安装提示重启，并查看安装日志。'
    else
      Result := '回退所需的驱动或进程核验未通过（' + IntToStr(Code) + '）。请查看安装日志。';
  end;
end;

function VerifyUpgrade(AfterCopy: Boolean): String;
var VerifyMode: String;
#if RollbackOnly == "0"
    OldExe: String;
    VersionMS, VersionLS: Cardinal;
#endif
begin
  Result := '';
#if RollbackOnly == "1"
  if (not AfterCopy) and (not CanRollbackCandidate) then begin
    Result := '此回退包仅适用于 0.2.7 候选版。'; Exit;
  end;
  VerifyMode := '--verify-existing';
#else
  OldExe := AddBackslash(PreviousDirectory) + 'ScreenOffTray.exe';
  if (not AfterCopy) and FileExists(OldExe) then begin
    if not GetVersionNumbers(OldExe, VersionMS, VersionLS) then begin
      Result := '无法核实旧程序版本，已停止升级。'; Exit;
    end;
    { Numeric file version 0.3.5.0. }
    if (VersionMS > 3) or ((VersionMS = 3) and (VersionLS > 327680)) then begin
      Result := '已安装版本更高，请使用对应版本安装包。'; Exit;
    end;
  end;
  if ResumeFirstInstall then VerifyMode := '--verify-first-install-pending'
  else VerifyMode := '--verify-processes';
#endif
  if CheckForMutexes('Local\ScreenOffTray') then begin
    Result := 'ScreenOffTray 仍在运行，请从托盘正常退出，等显示恢复结束后重试。'; Exit;
  end;
  Result := VerifyUpgradeDirectory(PreviousDirectory, VerifyMode, AfterCopy);
  if (Result = '') and IsRelocatingUpgrade then begin
    if AfterCopy then Result := VerifyUpgradeDirectory(ExpandConstant('{app}'), VerifyMode, True)
    else Result := VerifyUpgradeDirectory(WizardDirValue, VerifyMode, False);
  end;
end;

function PrepareToInstall(var NeedsRestart: Boolean): String;
begin
  Result := '';
  if IsUpgrade then begin
    if RequiresRegisteredDirectory and IsRelocatingUpgrade then begin
      Result := '应用内更新、回退和首次安装续跑必须沿用已登记的安装目录。'; Exit;
    end;
    ExtractTemporaryFile('ScreenOffTray.UpgradeCheck.exe');
    Result := VerifyUpgrade(False);
  end;
#if RollbackOnly == "0"
  if (Result = '') and ((not IsUpgrade) or IsRelocatingUpgrade) then
    Result := CheckDestination(WizardDirValue);
  if (Result = '') and IsRelocatingUpgrade then
    PreviousUninstallBase := RegisteredUninstallBase(PreviousDirectory);
  if Result = '' then begin
    try
      ExtractTemporaryFile('screenoff_media.dll');
      if CompareText(GetSHA256OfFile(ExpandConstant('{tmp}\screenoff_media.dll')), '{#ExpectedMediaHash}') <> 0 then
        Result := '安装包内的播放器读取组件校验失败，程序尚未覆盖。';
    except
      Result := '无法核验安装包内的播放器读取组件，程序尚未覆盖。';
    end;
  end;
#endif
end;

procedure FinishLaunch; forward;

function InstalledVersionMatches(const Name: String): Boolean;
var HighVersion, LowVersion: Cardinal;
begin
  Result := False;
  if not GetVersionNumbers(ExpandConstant('{app}\') + Name, HighVersion, LowVersion) then Exit;
#if RollbackOnly == "1"
  Result := (HighVersion = 2) and (LowVersion = 393216);
#else
  Result := (HighVersion = 3) and (LowVersion = 327680);
#endif
end;

#if RollbackOnly == "0"
procedure FailMediaCopy;
begin
  if IsUpgrade then
    RaiseException('播放器读取组件校验失败。请用对应的程序回退包恢复。')
  else
    RaiseException('播放器读取组件校验失败，尚未启动驱动安装。请查看安装日志，卸载本次未完成的安装后重试。');
end;
#endif

function HasNet48: Boolean;
var
  Release: Cardinal;
begin
  Result := RegQueryDWordValue(HKLM64,
    'SOFTWARE\Microsoft\NET Framework Setup\NDP\v4\Full', 'Release', Release) and
    (Release >= 528040);
end;

function InitializeSetup: Boolean;
begin
  IsUpgrade := RegKeyExists(HKLM64, ProductUninstallKey);
  ResumeFirstInstall := ExpandConstant('{param:RESUMEFIRSTINSTALL|0}') = '1';
  if (ExpandConstant('{param:UPDATEONLY|0}') = '1') and ((not IsUpgrade) or ResumeFirstInstall or ('{#RollbackOnly}' = '1')) then begin
    Result := False; MsgBox('应用内更新仅用于已有安装，不能首次安装、续跑驱动安装或执行回退。', mbError, MB_OK); Exit;
  end;
  if ResumeFirstInstall and ((not IsUpgrade) or ('{#RollbackOnly}' = '1') or WizardSilent) then begin
    Result := False; MsgBox('首次安装续跑仅适用于已有待重启安装，且不能静默或通过回退包执行。', mbError, MB_OK); Exit;
  end;
  if ResumeFirstInstall and (MsgBox('将继续重启前未完成的首次驱动安装，仅核实为本产品创建的待完成设备时才继续。这不是普通程序升级。是否继续？', mbConfirmation, MB_YESNO) <> IDYES) then begin
    Result := False; Exit;
  end;
  if IsUpgrade then begin
    if not RegQueryStringValue(HKLM64, ProductUninstallKey, 'Inno Setup: App Path', PreviousDirectory) or (PreviousDirectory = '') then begin
      Result := False; MsgBox('安装记录不完整。已停止升级，未修改文件或驱动。', mbError, MB_OK); Exit;
    end;
  end;
  if ('{#RollbackOnly}' = '1') and (not IsUpgrade) then begin
    Result := False; MsgBox('此回退包仅用于已有安装，不能首次安装。', mbError, MB_OK); Exit;
  end;
  Result := HasNet48;
  if not Result then
    MsgBox('需要预先离线安装 .NET Framework 4.8。安装程序不会联网下载依赖，请安装完成后重试。', mbError, MB_OK);
end;

procedure CurInstallProgressChanged(CurProgress, MaxProgress: Integer);
var Percent: Integer;
begin
  if MaxProgress <= 0 then Exit;
  Percent := 1 + Round(89 * (CurProgress / MaxProgress));
  if Percent > LastLoggedProgress then begin
    LastLoggedProgress := Percent;
    Log('SCREENOFFTRAY_PROGRESS=' + IntToStr(Percent));
  end;
end;

procedure CurStepChanged(CurStep: TSetupStep);
var
  Started: Boolean;
  MediaFile, VerificationError: String;
#if RollbackOnly == "0"
  MediaMatches: Boolean;
#endif
begin
  if CurStep = ssPostInstall then begin
    Log('SCREENOFFTRAY_PROGRESS=95');
    DriverReady := False;
    PostInstallFailed := True;
    MediaFile := ExpandConstant('{app}\screenoff_media.dll');
#if RollbackOnly == "0"
    MediaMatches := False;
    try
      if FileExists(MediaFile) then
        MediaMatches := CompareText(GetSHA256OfFile(MediaFile), '{#ExpectedMediaHash}') = 0;
    except
      Log('Cannot read installed media DLL: ' + GetExceptionMessage);
    end;
    if not MediaMatches then FailMediaCopy;
#endif
    if IsUpgrade and (not ResumeFirstInstall) then begin
      VerificationError := VerifyUpgrade(True);
      if VerificationError <> '' then RaiseException(VerificationError);
      if not InstalledVersionMatches('ScreenOffTray.exe') or
        not InstalledVersionMatches('ScreenOffTray.Settings.exe') or
        not InstalledVersionMatches('ScreenOffTray.DriverSetup.exe') then
        RaiseException('复制后的程序版本不一致；未确认完成。请查看安装日志。');
#if RollbackOnly == "1"
      try
        if FileExists(MediaFile) then
          if CompareText(GetSHA256OfFile(MediaFile), '{#ExpectedMediaHash}') = 0 then
            if not DeleteFile(MediaFile) then Log('Rollback left the unused media DLL in place.');
      except
        Log('Rollback kept the media DLL because ownership could not be verified.');
      end;
#else
      if IsRelocatingUpgrade then CompleteRelocation;
#endif
      DriverReady := True; PostInstallFailed := False; Exit;
    end;
    Started := Exec(ExpandConstant('{app}\ScreenOffTray.DriverSetup.exe'),
      'install --bundle-dir "' + ExpandConstant('{app}\Driver') + '"',
      ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, HelperCode);
    if not Started then
      RaiseException('无法启动驱动安装助手。请保留安装日志和 ProgramData\ScreenOffTray\DriverSetup 中的恢复材料。');
    if (HelperCode <> 0) and (HelperCode <> 3010) then
      RaiseException('驱动安装失败（退出码 ' + IntToStr(HelperCode) + '）。未启动关屏功能。请保留 ProgramData\ScreenOffTray\DriverSetup 中的收据、配置和恢复材料。');
    DriverReady := HelperCode = 0;
    PostInstallFailed := False;
  end;
  if CurStep = ssDone then FinishLaunch;
end;

procedure CurPageChanged(CurPageID: Integer);
begin
  if (CurPageID = wpSelectDir) and RequiresRegisteredDirectory then begin
    WizardForm.DirEdit.ReadOnly := True;
    WizardForm.DirBrowseButton.Enabled := False;
    WizardForm.SelectDirBrowseLabel.Caption := '本次操作会沿用已登记的安装目录。';
  end;
  if (CurPageID = wpFinished) and (HelperCode = 3010) then
    WizardForm.FinishedLabel.Caption := '安装已完成。请手动重启电脑，然后重新运行安装程序完成检查。';
  if (CurPageID = wpFinished) and DriverReady and IsUpgrade and (not ResumeFirstInstall) then begin
    WizardForm.FinishedLabel.Caption := '程序已更新，现有驱动和设置已保留。点击完成启动程序。';
  end;
  if (CurPageID = wpFinished) and DriverReady and ((not IsUpgrade) or ResumeFirstInstall) then begin
    WizardForm.FinishedLabel.Caption := '程序文件已安装。点击“完成并配置”后会先检查显示条件；符合条件的单屏会自动准备，期间可能短暂闪屏；独立扩展屏进行只读预检。需要确认时，将在设置窗口中提示。';
    WizardForm.NextButton.Caption := '完成并配置';
  end;
  if (CurPageID = wpFinished) and DriverReady and (ExpandConstant('{param:SOTNONATIVELAUNCH|0}') = '1') then begin
    WizardForm.FinishedLabel.Caption := '程序文件已安装。点击完成退出此向导。';
    WizardForm.NextButton.Caption := '完成';
  end;
end;

procedure FinishLaunch;
var
  Code: Integer;
  Arguments: String;
begin
  if ExpandConstant('{param:SOTNONATIVELAUNCH|0}') = '1' then Exit;
  if DriverReady and (not WizardSilent) then begin
    if IsUpgrade and (not ResumeFirstInstall) then Arguments := '' else Arguments := '--setup';
#if HasSettingsUi == "1"
    Arguments := '--launch-verified ' + Arguments;
#endif
    if not ExecAsOriginalUser(ExpandConstant('{app}\ScreenOffTray.exe'), Arguments,
      ExpandConstant('{app}'), SW_SHOWNORMAL,
#if HasSettingsUi == "1"
      ewWaitUntilTerminated,
#else
      ewNoWait,
#endif
      Code) then
      MsgBox('文件已安装，但无法启动 ScreenOffTray。请从开始菜单打开程序，不要重复安装显示驱动。', mbError, MB_OK)
#if HasSettingsUi == "1"
    else if Code = 10 then begin
      if IsUpgrade and (not ResumeFirstInstall) then
        MsgBox('程序已启动，关屏暂不可用。请在已打开的设置窗口中查看原因。', mbInformation, MB_OK)
    end
    else if Code <> 0 then
      MsgBox('文件已安装，但15秒内未收到完整启动确认。程序可能仍在初始化，请先核对托盘；若未启动，可从开始菜单重试。请保留安装日志，不要重复安装显示驱动。', mbError, MB_OK)
#endif
    ;
  end;
end;

function GetCustomSetupExitCode: Integer;
begin
  if PostInstallFailed then Result := 5
  else if HelperCode = 3010 then Result := 3010 else Result := 0;
end;

function InitializeUninstall: Boolean;
begin
  Result := False;
  if CheckForMutexes('Local\ScreenOffTray') then begin
    MsgBox('请先从托盘菜单退出 ScreenOffTray，再卸载。卸载程序不会强制结束进程。', mbError, MB_OK);
    Exit;
  end;
  if not HasNet48 then begin
    MsgBox('驱动卸载助手需要 .NET Framework 4.8。已停止卸载并保留文件。', mbError, MB_OK);
    Exit;
  end;
  Result := True;
end;

procedure CurUninstallStepChanged(CurUninstallStep: TUninstallStep);
var
  Started: Boolean;
  Code: Integer;
  StartupValue: String;
  InstalledExe: String;
begin
  if CurUninstallStep <> usUninstall then Exit;
  if CheckForMutexes('Local\ScreenOffTray') then
    RaiseException('ScreenOffTray 仍在运行。已停止卸载；请从托盘退出后重试。');
#if HasSettingsUi == "1"
  if not Exec(ExpandConstant('{app}\ScreenOffTray.DriverSetup.exe'),
    '--verify-processes --app-dir "' + ExpandConstant('{app}') + '"', ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Code) or (Code <> 0) then
    RaiseException('程序或设置窗口仍在运行，或无法核实进程。已停止卸载，不会强制结束程序。');
#endif
  Started := Exec(ExpandConstant('{app}\ScreenOffTray.DriverSetup.exe'),
    'uninstall --bundle-dir "' + ExpandConstant('{app}\Driver') + '"',
    ExpandConstant('{app}'), SW_HIDE, ewWaitUntilTerminated, Code);
  if not Started then begin
    RaiseException('无法启动驱动卸载助手。已停止卸载并保留程序、驱动和恢复材料。');
  end;
  if Code = 3010 then begin
    RaiseException('驱动移除报告需要重启。请手动重启后再次卸载；本次已停止删除文件并保留恢复材料。');
  end;
  if Code <> 0 then begin
    RaiseException('驱动卸载检查失败（退出码 ' + IntToStr(Code) + '）。可能存在所有权冲突或移除失败。已停止卸载并保留恢复材料。');
  end;
  { Only remove the calling account's exact command for this installation.
    Never enumerate or edit another user's hive, nor delete a changed command. }
  InstalledExe := ExpandConstant('{app}\ScreenOffTray.exe');
  if RegQueryStringValue(HKCU, StartupRunKey,
    'ScreenOffTray', StartupValue) then begin
    if (CompareText(StartupValue, '"' + InstalledExe + '"') = 0) or
      (CompareText(StartupValue, InstalledExe) = 0) then
      RegDeleteValue(HKCU, StartupRunKey, 'ScreenOffTray');
  end;
end;
