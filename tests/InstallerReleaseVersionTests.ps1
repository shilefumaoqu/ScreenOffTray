$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$text=Get-Content -LiteralPath (Join-Path $root 'support/packaging/ScreenOffTray.iss') -Raw -Encoding UTF8
$version=[version]([regex]::Match($text,'#define ReleaseVersion "([\d.]+)"').Groups[1].Value)
$gate=[regex]::Match($text,'VersionMS > (\d+)\) or \(\(VersionMS = (\d+)\) and \(VersionLS > (\d+)\)\)')
if(!$gate.Success){throw 'Installer comparison not found'}
$high=[uint32]$gate.Groups[1].Value;$equalHigh=[uint32]$gate.Groups[2].Value;$upper=[uint32]$gate.Groups[3].Value
$expectedHigh=($version.Major -shl 16) -bor $version.Minor
$build=[Math]::Max(0,$version.Build);$revision=[Math]::Max(0,$version.Revision)
$expected=($build -shl 16) -bor $revision
if($high -ne $expectedHigh -or $equalHigh -ne $expectedHigh -or $upper -ne $expected){throw 'Installer comparison threshold differs from release version'}
foreach($sample in @(@('0.1.65535.65535',$true),@('0.2.0.0',$true),@('0.2.12.0',$true),@('0.2.65535.65535',$true),@('0.3.0.0',$true),@('0.3.0.1',$true),@('0.3.1.0',$true),@('0.3.1.1',$true),@('0.3.2.0',$true),@('0.3.2.1',$true),@('0.3.3.0',$true),@('0.3.3.1',$true),@('0.3.4.0',$true),@('0.3.4.1',$true),@('0.3.5.0',$true),@('0.3.5.1',$true),@('0.3.6.0',$true),@('0.3.6.1',$false),@('0.4.0.0',$false),@('1.0.0.0',$false))){
 $v=[version]$sample[0];$ms=($v.Major -shl 16) -bor $v.Minor;$ls=($v.Build -shl 16) -bor $v.Revision
 $accepted=!($ms -gt $high -or ($ms -eq $equalHigh -and $ls -gt $upper))
 if($accepted -ne $sample[1]){throw ('Installer comparison mismatch '+$v)}
 'PASS numeric upgrade comparison: '+$v+' accepted='+$accepted
}
$finishedPage=[regex]::Match($text,'(?s)if \(CurPageID = wpFinished\) and DriverReady and \(\(not IsUpgrade\) or ResumeFirstInstall\) then begin.*?end;').Value
if(-not $finishedPage.Contains('WizardForm.FinishedLabel.Caption :=') -or
  -not $finishedPage.Contains('WizardForm.NextButton.Caption :=')){
  throw 'First-install/resume finish page does not describe automatic preparation'
}
$launchStart=$text.LastIndexOf('procedure FinishLaunch;')
$launchEnd=$text.IndexOf('function GetCustomSetupExitCode',$launchStart)
if($launchStart -lt 0 -or $launchEnd -lt 0){throw 'FinishLaunch procedure not found'}
$code10Branch=[regex]::Match($text.Substring($launchStart,$launchEnd-$launchStart),'(?s)else if Code = 10 then begin.*?end\s*else if Code <> 0 then').Value
if($code10Branch -notmatch '(?s)if IsUpgrade and \(not ResumeFirstInstall\) then\s+MsgBox\('){throw 'Code 10 modal is not limited to normal upgrades'}
'PASS first-install/resume finish copy and Code 10 handoff'

$launcher=Get-Content -LiteralPath (Join-Path $root 'support/packaging/Installer/InstallerProgram.cs') -Raw -Encoding UTF8
$manifest=Get-Content -LiteralPath (Join-Path $root 'support/packaging/Installer/app.manifest') -Raw -Encoding UTF8
$innoRunner=[regex]::Match($launcher,'(?s)private static SetupResult RunInnoSetup\(.*?(?=internal sealed class SetupResult)').Value
if($manifest -notmatch 'requestedExecutionLevel level="requireAdministrator" uiAccess="false"' -or
   $launcher -match '"runas"' -or $innoRunner -notmatch 'UseShellExecute = false' -or
   $launcher -notmatch '(?s)GetInstallerWorkRoot\(string name\).*?SpecialFolder.ProgramFiles.*?"ScreenOffTray.Installer"' -or
   $launcher -notmatch '(?s)GetInstallerWorkRoot\("Staging"\).*?CreateStagingDirectory\(root\).*?FileAccess.Read, FileShare.Read\);.*?AssertFileHash\(heldOpen, bytes\);' -or
   $launcher -notmatch '(?s)BuildDirectorySecurity\(bool allowRead\).*?SetAccessRuleProtection\(true, false\).*?SetOwner\(administrators\).*?system, FileSystemRights.FullControl.*?administrators, FileSystemRights.FullControl.*?if \(allowRead\).*?FileSystemRights.ReadAndExecute'){
  throw 'One launcher UAC, protected staging and held payload verification are required'
}
'PASS administrator manifest, direct Inno launch and protected payload staging'
if(!$launcher.Contains('PayloadFailureMessage = "安装包组件校验未通过，文件可能下载不完整，请重新下载后再试。";') -or
   !$launcher.Contains('EngineFailureMessage = "未能启动内置安装引擎，可能被安全软件拦截，请重试。";') -or
   !$innoRunner.Contains('new SetupResult(PayloadPreparationFailure, logPath, PayloadFailureMessage)') -or
   ([regex]::Matches($innoRunner,'new SetupResult\(NativeProcessFailure, logPath, EngineFailureMessage\)')).Count -ne 2){
  throw 'Payload and engine failures must use their specific prompts'
}
'PASS payload and engine failure prompts'
$fallback=[regex]::Match($launcher,'(?s)private static int RunNativeFallback\(.*?(?=private static string BuildNativeArguments)').Value
if($launcher -notmatch 'NativeLaunchSuppressionArgument = "/SOTNONATIVELAUNCH=1";' -or
   $fallback -notmatch '(?s)AddInnoLaunchSuppression\(BuildNativeArguments\(resumeFirstInstall\)\);\s*SetupResult result = RunInnoSetup\(arguments\);.*?if \(result.ExitCode != 0\)\s*return result.ExitCode;.*?FinishInstall\(registeredDirectory, true, !isUpgrade \|\| resumeFirstInstall\)'){
  throw 'Native fallback must suppress Inno launch and verify startup after a successful install'
}
$explicit=[regex]::Match($launcher,'(?s)private static int RunExplicitCommandLine\(.*?(?=private static int RunInteractiveInstaller)').Value
if($explicit -notmatch 'return RunInnoSetup\(AddInnoLaunchSuppression\(commandLine\)\).ExitCode;' -or
   $explicit -match 'FinishInstall\('){
  throw 'The explicit update command must forward Inno arguments, suppress launch and return its exit code'
}
$nativeLaunch=$text.Substring($launchStart,$launchEnd-$launchStart)
if($nativeLaunch -notmatch '(?s)SOTNONATIVELAUNCH\|0\}.*?then Exit;.*?if DriverReady and \(not WizardSilent\) then begin.*?ExecAsOriginalUser\(' -or
   $text -notmatch 'else if HelperCode = 3010 then Result := 3010'){
  throw 'Native finish must honor launch suppression and skip launching while a driver restart is pending'
}
$window=Get-Content -LiteralPath (Join-Path $root 'support/packaging/Installer/InstallerWindow.cs') -Raw -Encoding UTF8
$bridge=Get-Content -LiteralPath (Join-Path $root 'support/packaging/Installer/InstallerBridge.js') -Raw -Encoding UTF8
$template=Get-Content -LiteralPath (Join-Path $root 'support/packaging/Template/Installer.html') -Raw -Encoding UTF8
$rebootCopy=[regex]::Match($launcher,'RebootMessage = "([^"]+)"').Groups[1].Value
if($rebootCopy -cne '不会自动重启电脑。请手动重启后再次运行安装包完成检查。' -or
   !$bridge.Contains($rebootCopy) -or
   !$text.Contains('安装已完成。请手动重启电脑，然后重新运行安装程序完成检查。')){
  throw 'Both installer interfaces must tell the user to restart manually and rerun setup'
}
'PASS native launch ownership, restart exit code and reboot prompts'
foreach($id in 'pane-0','pane-1','pane-2','progPhase','progPct','progBar','progNote','t2','s2','noticeBox','noticeText','btnFinish','btnLog'){
  if(!$template.Contains(('id="{0}"' -f $id))){throw "Installer UI element missing: $id"}
}
if($template -notmatch '<button[^>]+id="btnLog"[^>]+hidden>查看日志</button>' -or
   !$bridge.Contains('btnLog.hidden = !state.hasLog;')){
  throw 'The result page must show the 查看日志 button only when the host supplies a log'
}
'PASS three-step UI progress and result elements'
$upgradeSubtitle='保留虚拟显示驱动与个人设置，也可更改安装目录'
if(!$bridge.Contains($upgradeSubtitle) -or !$template.Contains($upgradeSubtitle) -or
   $bridge -notmatch '(?s)dirInput\.readOnly = false;\s*btnBrowse\.disabled = false;\s*btnBrowse\.textContent = "更改";' -or
   $template -notmatch '(?s)\$\("dirInput"\)\.readOnly = false;\s*\$\("btnBrowse"\)\.disabled = false;\s*\$\("btnBrowse"\)\.textContent = "更改";' -or
   $bridge -notmatch '(?s)kind === "finishError".*?resultSubtitle\.textContent = state\.upgrade\s*\? "程序已完成更新，无需重复安装驱动"\s*: "程序已完成安装，无需重复安装驱动";'){
  throw 'Editable upgrade directory and first-install/upgrade launch failure copy must match their states'
}
'PASS editable upgrade directory and first-install/upgrade launch failure copy'
if($window -notmatch '(?s)WindowStartupLocation = WindowStartupLocation.Manual;\s*Left = -32000;\s*Top = -32000;\s*ShowInTaskbar = false;.*?Opacity = 0;' -or
   $window -match 'SourceInitialized\s*\+=' -or
   $window -notmatch '(?s)kind = "init".*?await Task.WhenAny\(firstPaint.Task, Task.Delay\(1500\)\);\s*if \(!closed && !browserFailed\) Reveal\(\);' -or
   $window -notmatch 'case "painted":\s*if \(initialized\) firstPaint.TrySetResult\(true\);' -or
   $window -notmatch '(?s)private void Reveal\(\).*?NativeBackdrop.Apply\(.*?CompositionTarget.BackgroundColor =.*?NativeBackdrop.Clip\(handle, 22\);\s*Rect workArea = SystemParameters.WorkArea;\s*Left = workArea.Left \+ \(workArea.Width - Width\) / 2;\s*Top = workArea.Top \+ \(workArea.Height - Height\) / 2;\s*ShowInTaskbar = true;\s*Opacity = 1;.*?Activate\(\);\s*web.Focus\(\);' -or
   $bridge -notmatch '(?s)case "init":.*?requestAnimationFrame\(function \(\) \{\s*window.requestAnimationFrame\(function \(\) \{\s*post\("painted"\);' -or
   $launcher -notmatch '(?s)GetInstallerWorkRoot\("Native"\).*?string staging = CreateStagingDirectory\(root\);.*?TryDeleteOwnedDirectory\(staging, GetInstallerWorkRoot\("Native"\)\);' -or
   !$launcher.Contains('new InstallerWindow(resources.ProfileDirectory,') -or
   $launcher -match 'Path\.Combine\(staging, "Profile"\)' -or
   $launcher -notmatch '(?s)string profileRoot = Path\.GetTempPath\(\);.*?profileDirectory = Path\.Combine\(profileRoot, Guid\.NewGuid\(\)\.ToString\("N"\)\);\s*DirectoryInfo profile = Directory\.CreateDirectory\(profileDirectory\);.*?profileSecurity = profile\.GetAccessControl\(\);\s*profileSecurity\.AddAccessRule\(new FileSystemAccessRule\(\s*new SecurityIdentifier\("S-1-15-2-1"\), FileSystemRights\.Modify,\s*InheritanceFlags\.ContainerInherit \| InheritanceFlags\.ObjectInherit,\s*PropagationFlags\.None, AccessControlType\.Allow\)\);\s*profile\.SetAccessControl\(profileSecurity\);' -or
   !$launcher.Contains('TryDeleteOwnedDirectory(profileDirectory, profileRoot);') -or
   $launcher -notmatch '(?s)ShutdownWebViewResources\(staging, loader, cookie, loaderLock\);\s*TryDeleteOwnedDirectory\(ProfileDirectory, profileRoot\);' -or
   !$window.Contains('Closed += FinishWindow;') -or
   $window -notmatch '(?s)void FinishWindow\(.*?web.Dispose\(\);' -or
   !$window.Contains('CreateAsync(runtime, profileDirectory, options)')){
  throw 'Show native glass and the centered window together after the paint signal or timeout, and use a separate sandbox-writable temporary profile'
}
'PASS WebView2 hidden startup, two-frame paint handshake, timeout and profile cleanup'
$desktopStart=[regex]::Match($launcher,'(?s)internal static int StartProcessAsDesktopUser\(.*?(?=private static bool SameVersion)').Value
if($desktopStart -notmatch '(?s)GetShellWindow\(\).*?GetWindowThreadProcessId\(.*?OpenProcess\(ProcessQueryLimitedInformation, false, shellPid\).*?"explorer.exe".*?OpenProcessToken\(process, TokenQuery \| TokenDuplicate, out token\).*?EnsureDesktopTokenIsUnelevated\(token\);\s*try\s*\{\s*info = CreateProcessWithDesktopToken\(token,.*?catch \(Win32Exception ex\).*?if \(waitMilliseconds != 0 && !verifiedTray\)\s*throw;.*?StartThroughDesktopExplorer\(shellPid,.*?CloseHandle\(token\);.*?CloseHandle\(process\);.*?CloseHandle\(info.Thread\);.*?WaitForSingleObject\(info.Process, waitMilliseconds\).*?GetExitCodeProcess\(info.Process, out exitCode\).*?CloseHandle\(info.Process\);' -or
   $desktopStart -notmatch '(?s)EnsureDesktopTokenIsUnelevated\(IntPtr token\).*?if \(!GetTokenInformation\(token, TokenElevationClass,.*?throw new Win32Exception.*?if \(elevation.TokenIsElevated != 0\)\s*throw new Win32Exception\(5,' -or
   $desktopStart -notmatch '(?s)DuplicateTokenEx\(token, TokenAssignPrimary \| TokenDuplicate \| TokenQuery \|\s*TokenAdjustDefault \| TokenAdjustSessionId,.*?TokenPrimary, out primary\).*?OpenProcessToken\(GetCurrentProcess\(\), TokenAdjustPrivileges \| TokenQuery, out current\).*?LookupPrivilegeValue\(null, "SeImpersonatePrivilege",.*?QuoteArgument\(executable\).*?AdjustTokenPrivileges\(current, false, ref enabled,.*?if \(!adjusted \|\| error != 0\).*?CreateProcessWithTokenW\(primary, 0, executable, commandLine,.*?RestoreTokenPrivileges\(current, false, ref previous,.*?CloseHandle\(primary\);.*?CloseHandle\(current\);' -or
   $desktopStart -notmatch '(?s)"Shell.Application".*?"Windows".*?\{ 0, null, SwcDesktop, 0, SwfoNeedDispatch \}.*?"FindWindowSW".*?desktopPid != shellPid.*?"Document".*?"Application".*?"ShellExecute".*?\{ executable, arguments, directory, "open", SwShowNormal \}.*?if \(!verifiedTray\)\s*return 0;.*?10000 - \(int\)timer.ElapsedMilliseconds.*?if \(DesktopTrayMutexExists\(\)\)\s*return 0;.*?TryOpenExisting\(@"Local\\ScreenOffTray", MutexRights.Synchronize,' -or
   $launcher -notmatch '(?s)"--launch-verified".*?StartProcessAsDesktopUser\(\s*Path.Combine\(directory, "ScreenOffTray.exe"\), arguments, directory, 20000\);\s*if \(result == 0 \|\| result == 10\)\s*return null;\s*\}\s*catch \(Win32Exception ex\)\s*\{\s*result = ex.NativeErrorCode;\s*\}\s*return FinishLaunchFailureMessage \+ "（错误码 " \+ result \+ "）";' -or
   !$launcher.Contains('FinishLaunchFailureMessage = "文件已安装完成，但暂时无法自动打开程序。可点击重试，或从开始菜单手动启动。";') -or
   $desktopStart -match '\bProcess\.Start\(' -or $launcher -match 'StartVerifiedDirect'){
  throw 'Launch must validate the desktop Explorer token, enable impersonation, and only retry through the validated desktop Explorer'
}
'PASS Explorer token and impersonation checks, COM fallback and startup confirmation'
$updater=Get-Content -LiteralPath (Join-Path $root 'app_main/ScreenOffTray/UpdateInstall.cs') -Raw -Encoding UTF8
if(!$updater.Contains('<configuration><startup><supportedRuntime version=\"v4.0\" sku=\".NETFramework,Version=v4.8\"/></startup></configuration>') -or
   $updater -notmatch '(?s)Path.Combine\(directory,"installer.exe.config"\);\s*File.Delete\(configPath\);.*?FileMode.CreateNew,FileAccess.Write,FileShare.None\).*?using\(var lockedInstallerConfig=new FileStream\(configPath,FileMode.Open,FileAccess.Read,FileShare.Read\)\) \{.*?lockedInstallerConfig.ReadByte\(\)!=expected.*?using\(var setup=Process.Start\(.*?\{UseShellExecute=true,WorkingDirectory=directory\}.*?setup.WaitForExit\(\);.*?\r?\n\s*\}\s*\}\s*\}\s*if\(!CompleteFiles.*?StartVerified\(ticket.Directory\);' -or
   $updater -notmatch '/SILENT .*?/UPDATEONLY=1 /DIR='){
  throw 'The ordinary update worker must verify and hold a trusted installer config across UAC and installation, then restart the tray'
}
'PASS update-only arguments, installer config verification and exit-scoped lock'
$recovery=[regex]::Match($window,'(?s)private void RecoverUnavailableBrowser\(\).*?(?=private void TriggerFallback)').Value
$finish=[regex]::Match($window,'(?s)private async void FinishInstall\(.*?(?=private void RequestUserClose)').Value
if($recovery -notmatch '(?s)if \(InstallResult.ExitCode == 0\) \{\s*FinishInstall\(recovering: true\);\s*return;\s*\}' -or
   $finish -notmatch '(?s)if \(!recovering \|\| finishError == null\).*?await Task.Run\(\(\) => finish\(selected\)\);.*?if \(finishError != null\).*?MessageBox.Show\(this, finishError.*?开始菜单打开 ScreenOffTray.*?Close\(\);' -or
   $launcher -notmatch 'directory => FinishInstall\(directory, isUpgrade, !isUpgrade\)' -or
   !$launcher.Contains('(launchSetup ? " --setup" : "")')){
  throw 'WebView2 loss must finish a successful install through the existing launch delegate, with a manual launch prompt on error'
}
'PASS WebView2 recovery launch, first-install setup handoff and error prompt'

$preflight=[regex]::Match($launcher,'(?s)private static SetupResult InstallFromShell\(.*?(?=private static bool IsInstalledAppRunning)').Value
$runningCheck=[regex]::Match($launcher,'(?s)private static bool IsInstalledAppRunning\(.*?(?=private static List<string> BuildSilentArguments)').Value
if($preflight -notmatch '(?s)report\(-1, "正在检查运行环境…"\);.*?TryReadRegisteredDirectory\(out registered\).*?if \(IsInstalledAppRunning\(normalized, registered\)\)\s*return new SetupResult\(7, error: RunningAppRetry, title: RunningAppTitle\);.*?TryCreateProgressLog\(\).*?report\(-1, "正在校验安装包完整性…"\);\s*result = RunInnoSetup\(arguments, logPath\)' -or
   !$runningCheck.Contains('Mutex.TryOpenExisting(@"Local\ScreenOffTray", MutexRights.Synchronize, out mutex)') -or
   !$runningCheck.Contains('mutex.Dispose();') -or !$runningCheck.Contains('Process.GetCurrentProcess()') -or
   !$runningCheck.Contains('currentSessionId = installer.SessionId;') -or
   !$runningCheck.Contains('new[] { AppName, AppName + ".Settings" }') -or
   !$runningCheck.Contains('Process.GetProcessesByName(processName)') -or
   !$runningCheck.Contains('using (process)') -or !$runningCheck.Contains('process.Id == installerId') -or
   $runningCheck -notmatch '(?s)imagePath = TryGetProcessImagePath\(process, currentSessionId\);\s*running = imagePath != null &&\s*\(String.Equals\(imagePath, targetPath, StringComparison.OrdinalIgnoreCase\) \|\|\s*String.Equals\(imagePath, registeredPath, StringComparison.OrdinalIgnoreCase\)\);' -or
   $runningCheck -notmatch '(?s)if \(process.SessionId != currentSessionId\)\s*return null;.*?OpenProcess\(ProcessQueryLimitedInformation, false, \(uint\)process.Id\);\s*if \(handle == IntPtr.Zero\)\s*return null;.*?QueryFullProcessImageName\(handle, 0, imagePath, ref length\) \? imagePath.ToString\(\) : null;.*?finally\s*\{\s*CloseHandle\(handle\);'){
  throw 'The pre-install gate must use the local mutex or a same-session process matching the target or registered path, and skip unreadable process paths'
}
if(!$updater.Contains('denied.NativeErrorCode==1223')){
  throw 'The ordinary update worker must recognize cancelled launcher elevation'
}
'PASS pre-install process gates and update worker UAC cancellation handling'

$post=[regex]::Match($window,'(?s)private bool Post\(object message\).*?(?=private void BrowserUnavailable)').Value
if($post -notmatch '(?s)if \(browserReady\) \{\s*try \{\s*string payload = json.Serialize\(message\);.*?browser.PostWebMessageAsJson\(payload\);.*?catch \(InvalidOperationException\).*?BrowserUnavailable\(\);'){
  throw 'WebView2 serialization must be covered by the existing browser recovery path'
}
'PASS WebView2 serialization uses the browser recovery path'

$logHandler=[regex]::Match($window,'(?s)private void OpenInstallLog\(\).*?(?=private void ReportProgress)').Value
if($window -notmatch 'case "openLog":\s*OpenInstallLog\(\);' -or
   $logHandler -notmatch 'TryGetInstallLogPath\(\s*InstallResult.LogPath, InstallerProgram.GetInstallerLogRoot\(\)\)' -or
   $logHandler -notmatch 'if \(path == null\) return;' -or
   $logHandler -notmatch 'InstallerProgram.StartProcessAsDesktopUser\(Path.Combine\(Environment.SystemDirectory, "notepad.exe"\),\s*InstallerProgram.QuoteArgument\(path\), Environment.SystemDirectory\);' -or
   !$window.Contains('title = InstallResult.Title, hasLog = InstallResult.HasLog') -or
   !$window.Contains('kind = "finishError", value = finishError, hasLog = InstallResult.HasLog')){
  throw 'The page must only be able to open the validated host log for its current install attempt'
}

# Compile the actual helpers and result mapping without starting the installer or loading WebView2.
$failureLogConstants=[regex]::Matches($launcher,'(?m)^        (?:private|internal) const (?:int (?:MaximumFailureLogBytes|ElevationCancelled|RebootRequired|NativeProcessFailure)|string (?:RunningAppLogText|RunningAppRetry|RunningAppTitle|EngineFailureMessage|EngineFailureWithLogMessage)) = [^\r\n]+;') |
  ForEach-Object Value
$logHelpers=foreach($name in 'TryExtractInnoFailureReason','TryGetInstallLogPath','RejectReparsePoints','ProgressPhase'){
  $helper=[regex]::Match($launcher,"(?ms)^        (?:internal|private) static \w+ $name\([^\r\n]+\).*?^        \}")
  if(!$helper.Success){throw "Actual installer helper not found: $name"}
  $helper.Value -replace '^        (?:internal|private) static', '        public static'
}
$resultClass=[regex]::Match($launcher,'(?ms)^        internal sealed class SetupResult\b.*?^        \}').Value
Add-Type -TypeDefinition @"
using System;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
public static class InstallerLogTests {
$($failureLogConstants -join [Environment]::NewLine)
$($logHelpers -join [Environment]::NewLine)
$resultClass
public static string LogRoot;
private static string GetInstallerLogRoot() { return LogRoot; }
public static (string, string, bool) Result(int code, string path, string error) {
    var result = new SetupResult(code, path, error);
    return (result.Title, result.Message, result.HasLog);
}
}
"@
$fixtureRoot=Join-Path ([IO.Path]::GetTempPath()) ('ScreenOffTray-installer-tests-' + [guid]::NewGuid().ToString('N'))
$logRoot=Join-Path $fixtureRoot 'Logs'
$session=Join-Path $logRoot '本次 安装'
$null=[IO.Directory]::CreateDirectory($session)
try {
  $log=Join-Path $session 'install.log'
  $running=@'
2026-12-08 19:41:26.693   Defaulting to Cancel for suppressed message box (OK/Cancel):
                          安装程序检测到 ScreenOffTray 当前正在运行。

                          请先关闭正在运行的程序，然后点击“确定”继续，或点击“取消”退出。
'@
  $runningReason='请先右键任务栏托盘图标退出，待图标消失后再点重试。'
  $oldFiles='文件尚未替换。旧程序、设置窗口或恢复守护仍在运行，或无法核实其退出。请从托盘正常退出，等显示恢复结束后重试。'
  $collision='所选目录已有 WebView2 程序组件。请选择 ScreenOffTray 的专用安装目录。'
  $newer='已安装版本更高，请使用更新的安装包。'
  $net='需要预先离线安装 .NET Framework 4.8。安装程序不会联网下载依赖，请安装完成后重试。'
  $exactLimit='错' * 240
  $longReason='原因：' + ('详' * 20000)
  $surrogatePrefix='详' * 238
  $nl=[Environment]::NewLine
  $cases=@(
    @{Name='captured suppressed cancel'; Log=$running; Expected=$runningReason}
    @{Name='exception body'; Log="2026-12-08 19:41:26.693   Exception message:$nl                          $oldFiles"; Expected=$oldFiles}
    @{Name='prepare returned'; Log="2026-12-08 19:41:26.693   PrepareToInstall returned an error: $collision"; Expected=$collision}
    @{Name='raise exception'; Log="2026-12-08 19:41:26.693   RaiseException: $newer"; Expected=$newer}
    @{Name='abort message'; Log="Defaulting to Abort:$nl                          $net"; Expected=$net}
    @{Name='message box after exception header'; Log="Exception message:$($nl)Message box (OK):$nl                          $collision"; Expected=$collision}
    @{Name='last 256 KiB of large log'; Log=(('Unrelated data.' * 20000) + $nl + $running); Expected=$runningReason}
    @{Name='compact Chinese prompt'; Log="Exception message:   安装失败。`t  请重试。  "; Expected='安装失败。 请重试。'}
    @{Name='240 characters are kept'; Log="Exception message: $exactLimit"; Expected=$exactLimit}
    @{Name='long prompt truncates to 240 characters with ellipsis'; Log="Exception message: $longReason"; Expected=($longReason.Substring(0,239) + '…')}
    @{Name='truncation preserves surrogate pairs'; Log="Exception message: ${surrogatePrefix}😀原因"; Expected=($surrogatePrefix + '…')}
    @{Name='unrelated Chinese trace'; Log="0$nl                          $newer$($nl)Exception message:$($nl)Log closed."; Expected=$null}
  )
  foreach($case in $cases) {
    [IO.File]::WriteAllText($log,$case.Log,[Text.UTF8Encoding]::new($true))
    $writer=[IO.File]::Open($log,[IO.FileMode]::Open,[IO.FileAccess]::Write,[IO.FileShare]::ReadWrite)
    try {
      $actual=[InstallerLogTests]::TryExtractInnoFailureReason($log)
      if($actual -cne $case.Expected){throw "Incorrect Inno reason for $($case.Name): $actual"}
    } finally {
      $writer.Dispose()
    }
    "PASS Inno failure reason: $($case.Name)"
  }

  [InstallerLogTests]::LogRoot=$logRoot
  [IO.File]::WriteAllText($log,$running,[Text.UTF8Encoding]::new($true))
  $nullString=[NullString]::Value
  $loggedRunning=[InstallerLogTests]::Result(2,$log,$nullString)
  $preflightRunning=[InstallerLogTests]::Result(7,$nullString,$runningReason)
  if($loggedRunning.Item1 -cne '请先退出 ScreenOffTray' -or $loggedRunning.Item2 -cne $runningReason -or !$loggedRunning.Item3 -or
     $preflightRunning.Item1 -cne $loggedRunning.Item1 -or $preflightRunning.Item2 -cne $loggedRunning.Item2 -or $preflightRunning.Item3){
    throw 'The running-app prompt must match in both paths and only expose a real log'
  }
  [IO.File]::WriteAllText($log,"Exception message: $collision",[Text.UTF8Encoding]::new($true))
  foreach($code in 5,7,42){
    if(([InstallerLogTests]::Result($code,$log,$nullString)).Item2 -cne $collision){throw "Log reason lost for exit code $code"}
  }
  [IO.File]::WriteAllText($log,'Log closed.')
  $exitPrompts=@(
    @{Code=5; Expected='虚拟显示驱动或收尾核验未通过，请点击“查看日志”排查原因。'; HasLog=$true}
    @{Code=7; Expected='旧程序、设置窗口或恢复守护仍在运行，文件尚未替换。请从托盘退出后重试。'; HasLog=$true}
    @{Code=42; Expected='安装未能完成（错误码 42），请点击“查看日志”排查或重试。'; HasLog=$true}
    @{Code=1223; Expected='你取消了管理员权限确认，系统文件未被修改。'; HasLog=$false}
    @{Code=3010; Expected=$rebootCopy; HasLog=$true}
  )
  foreach($case in $exitPrompts){
    $actual=[InstallerLogTests]::Result($case.Code,$log,$nullString)
    if($actual.Item2 -cne $case.Expected -or $actual.Item3 -ne $case.HasLog){throw "Incorrect prompt for exit code $($case.Code)"}
  }
  foreach($code in 5,42){
    $actual=[InstallerLogTests]::Result($code,$nullString,$nullString)
    if($actual.Item3 -or $actual.Item2 -notmatch '请重试。$' -or $actual.Item2.Contains('查看日志')){
      throw "Exit code $code offers an unavailable log action"
    }
  }
  $engineError='未能启动内置安装引擎，可能被安全软件拦截，请重试。'
  foreach($errorText in $nullString,$engineError){
    $actual=[InstallerLogTests]::Result(31,$nullString,$errorText)
    if($actual.Item2 -cne $engineError -or $actual.Item3){
      throw 'Engine failure without a log must ask the user to retry'
    }
  }
  $actual=[InstallerLogTests]::Result(31,$log,$engineError)
  if($actual.Item2 -cne '未能启动内置安装引擎，可能被安全软件拦截，请重试或查看日志。' -or !$actual.Item3){
    throw 'Engine failure with a log must offer the log action'
  }
  'PASS exit prompts, log precedence and unavailable log actions'

  $outside=Join-Path $fixtureRoot 'Logs-other'
  $null=[IO.Directory]::CreateDirectory($outside)
  $otherLog=Join-Path $outside 'install.log'
  $wrongExtension=Join-Path $session 'install.exe'
  [IO.File]::WriteAllText($otherLog,'outside')
  [IO.File]::WriteAllText($wrongExtension,'wrong extension')
  if([InstallerLogTests]::TryGetInstallLogPath($log,$logRoot) -cne $log){
    throw 'The existing session log should be accepted'
  }
  foreach($path in $null,$otherLog,(Join-Path $logRoot '../Logs-other/install.log'),$wrongExtension,(Join-Path $session 'missing.log')){
    if($null -ne [InstallerLogTests]::TryGetInstallLogPath($path,$logRoot)){
      throw "Unsafe or missing log path accepted: $path"
    }
  }
  $junction=Join-Path $logRoot 'redirected'
  $null=New-Item -ItemType Junction -Path $junction -Target $outside
  try {
    if($null -ne [InstallerLogTests]::TryGetInstallLogPath((Join-Path $junction 'install.log'),$logRoot)){
      throw 'A log reached through a redirected directory should be rejected'
    }
  } finally {
    [IO.Directory]::Delete($junction)
  }
  'PASS host-only openLog: existing log accepted, outside paths, traversal, wrong extension, missing file and junction rejected'
} finally {
  [IO.Directory]::Delete($fixtureRoot,$true)
}

if([InstallerLogTests]::ProgressPhase(1,$true) -cne '正在更新主程序与设置界面…' -or
   [InstallerLogTests]::ProgressPhase(95,$true) -cne '正在核验新版程序文件…' -or
   [InstallerLogTests]::ProgressPhase(90,$false) -cne '正在写入主程序与设置界面…' -or
   [InstallerLogTests]::ProgressPhase(95,$false) -cne '正在配置虚拟显示驱动（可能需要数秒）…'){
  throw 'First-install and upgrade progress must reflect their respective copy and post-install work'
}
'PASS first-install and upgrade progress prompts'

if($text -notmatch '(?m)^DisableDirPage=no\s*$'){throw 'Installer must always show the destination directory page'}
$directoryPolicy=[regex]::Match($text,'(?ms)^function RequiresRegisteredDirectory: Boolean;.*?^end;').Value
$prepare=[regex]::Match($text,'(?ms)^function PrepareToInstall\(.*?^end;').Value
if($directoryPolicy -notmatch "Result := IsUpgrade and \(\('\{#RollbackOnly\}' = '1'\) or\s*\(ExpandConstant\('\{param:UPDATEONLY\|0\}'\) = '1'\) or ResumeFirstInstall\);" -or
   $prepare -notmatch '(?s)if RequiresRegisteredDirectory and IsRelocatingUpgrade then begin\s*Result := .*?Exit;' -or
   $text -notmatch '(?s)if \(CurPageID = wpSelectDir\) and RequiresRegisteredDirectory then begin\s*WizardForm.DirEdit.ReadOnly := True;\s*WizardForm.DirBrowseButton.Enabled := False;'){
  throw 'Only update-only, rollback and first-install resume may lock the registered directory'
}
if($text -notmatch 'Result := IsUpgrade and\s*\(CompareText\(RemoveBackslashUnlessRoot\(WizardDirValue\), RemoveBackslashUnlessRoot\(PreviousDirectory\)\) <> 0\);' -or
   $window -notmatch '(?s)private void BrowseDirectory\(\)\s*\{\s*if \(!CanChooseDirectory\(\)\) return;.*?dialog.ShowDialog\(' -or
   $window -notmatch '(?s)private async void StartInstall\(string requestedDirectory\)\s*\{\s*if \(!CanChooseDirectory\(\)\) return;\s*string selected = NormalizeDirectory\(requestedDirectory\);' -or
   $preflight -notmatch '!SamePath\(previousDirectory, registered\)' -or
   $preflight -match 'SamePath\(normalized, registered\)'){
  throw 'Interactive upgrade must allow browsing and submitting a new destination'
}
'PASS editable upgrade destination and protected update-only, rollback and first-install resume'

$collisionGate=[regex]::Match($text,'(?ms)^function CheckDestination\(.*?^end;').Value
if($prepare -notmatch "if \(Result = ''\) and \(\(not IsUpgrade\) or IsRelocatingUpgrade\) then\s*Result := CheckDestination\(WizardDirValue\);" -or
   !$collisionGate.Contains('PlainDirectoryPath(Directory, True)')){
  throw 'Fresh and relocating installs must check the target directory before copying files'
}
foreach($file in 'Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.Wpf.dll','WebView2Loader.dll','ScreenOffTray.exe','ScreenOffTray.DriverSetup.exe'){
  if(!$collisionGate.Contains("FileExists(AddBackslash(Directory) + '$file')")){throw "A destination can overwrite an existing $file"}
}
$verify=[regex]::Match($text,'(?ms)^function VerifyUpgrade\(.*?^end;').Value
if(!$verify.Contains("OldExe := AddBackslash(PreviousDirectory) + 'ScreenOffTray.exe'") -or
   !$verify.Contains("CheckForMutexes('Local\ScreenOffTray')") -or
   !$verify.Contains('VerifyUpgradeDirectory(PreviousDirectory, VerifyMode, AfterCopy)') -or
   !$verify.Contains("VerifyUpgradeDirectory(ExpandConstant('{app}'), VerifyMode, True)") -or
   !$verify.Contains('VerifyUpgradeDirectory(WizardDirValue, VerifyMode, False)')){
  throw 'Upgrade must verify the old version and that both locations are stopped before and after relocation'
}
'PASS destination collision checks, old version, mutex and old/new process checks'

if($text -notmatch 'Result := IsFreshInstall or IsRelocatingUpgrade;'){
  throw 'Driver files are needed only for fresh installs and relocations'
}
foreach($file in 'MttVDD.inf','MttVDD.dll','mttvdd.cat'){
  if($text -notmatch ('(?m)^Source: "\{#SourceRoot\}\\Driver\\' + [regex]::Escape($file) + '".*; Check: NeedDriverFiles\s*$')){
    throw "Missing driver payload for a relocating upgrade: $file"
  }
}
$postInstall=[regex]::Match($text,'(?ms)^procedure CurStepChanged\(.*?^end;').Value
if($postInstall -notmatch '(?s)if IsUpgrade and \(not ResumeFirstInstall\) then begin\s*VerificationError := VerifyUpgrade\(True\);.*?InstalledVersionMatches\(.*?if IsRelocatingUpgrade then CompleteRelocation;.*?DriverReady := True; PostInstallFailed := False; Exit;\s*end;\s*Started := Exec\(.*?install --bundle-dir'){
  throw 'Relocating upgrades must finish after verification and skip driver installation'
}
'PASS relocating upgrade carries all three driver files and skips driver installation'

$cleanup=[regex]::Match($text,'(?ms)^procedure CompleteRelocation;.*?^end;').Value
$delete=[regex]::Match($text,'(?ms)^procedure RemoveOldPackageFile\(.*?^end;').Value
$allowlist=[regex]::Match($text,'(?ms)^  ProductFiles = (.*?);').Groups[1].Value
$cleanupFiles=([regex]::Matches($allowlist,"'([^']+)'") | ForEach-Object { $_.Groups[1].Value }) -join ''
$packagedFiles=foreach($line in [regex]::Matches($text,'(?m)^Source: "\{#SourceRoot\}\\([^"]+)"; DestDir: "\{app\}[^"]*"')){
  $line.Groups[1].Value
}
$difference=Compare-Object ($cleanupFiles -split '\|') $packagedFiles
if($difference -or $text -match '(?i)\bDelTree\s*\(' -or
   !$cleanup.Contains("RemoveOldPackageFile(AddBackslash(PreviousDirectory) + Files[I]);") -or
   !$cleanup.Contains("RemoveOldPackageFile(PreviousUninstallBase + '.exe');") -or
   !$cleanup.Contains("RemoveOldPackageFile(PreviousUninstallBase + '.dat');") -or
   !$cleanup.Contains("RemoveOldPackageFile(PreviousUninstallBase + '.msg');") -or
   !$cleanup.Contains('if PlainDirectoryPath(Path, False) then RemoveDir(Path);') -or
   !$cleanup.Contains('if PlainDirectoryPath(PreviousDirectory, False) then RemoveDir(PreviousDirectory);') -or
   !$delete.Contains('PlainDirectoryPath(ExtractFileDir(Path), False)') -or
   !$delete.Contains('FileAttributeReparsePoint') -or !$delete.Contains('DeleteFile(Path)')){
  throw 'Old-directory cleanup must remove only package files and the registered uninstaller, without recursing or following reparse points'
}
$quotedOldExe = 'CompareText(StartupValue, ''"'' + OldExe + ''"'') = 0'
if(!$prepare.Contains('PreviousUninstallBase := RegisteredUninstallBase(PreviousDirectory);') -or
   !$cleanup.Contains('RegisteredUninstallBase(NewDirectory)') -or
   !$cleanup.Contains($quotedOldExe) -or
   !$cleanup.Contains('else if CompareText(StartupValue, OldExe) <> 0 then') -or
   $cleanup -notmatch '(?s)RegWriteStringValue\(HKCU, StartupRunKey.*?Exit;.*?RemoveOldPackageFile\(' -or
   $launcher -notmatch '(?s)private static string FinishInstall\(.*?TryReadRegisteredDirectory\(out registered\).*?!SamePath\(directory, registered\).*?!FinishInstalledFiles\(directory\).*?StartProcessAsDesktopUser\('){
  throw 'Relocation must register and verify the new directory, move only the exact startup command, and launch from the new location'
}
'PASS allowlisted cleanup, matching startup commands and registered destination before launch'
'20 numeric upgrade cases, installer branch assertions and isolated log helper tests; no installation run.'
