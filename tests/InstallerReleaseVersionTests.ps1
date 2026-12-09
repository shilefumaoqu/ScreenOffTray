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
foreach($sample in @(@('0.1.65535.65535',$true),@('0.2.0.0',$true),@('0.2.12.0',$true),@('0.2.65535.65535',$true),@('0.3.0.0',$true),@('0.3.0.1',$true),@('0.3.1.0',$true),@('0.3.1.1',$true),@('0.3.2.0',$true),@('0.3.2.1',$true),@('0.3.3.0',$true),@('0.3.3.1',$true),@('0.3.4.0',$true),@('0.3.4.1',$true),@('0.3.5.0',$true),@('0.3.5.1',$false),@('0.4.0.0',$false),@('1.0.0.0',$false))){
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

if($text -notmatch '(?m)^DisableDirPage=no\s*$'){throw 'Installer must always show the destination directory page'}
if($text -notmatch '(?s)if IsUpgrade then begin\s*if CompareText\(RemoveBackslashUnlessRoot\(WizardDirValue\), RemoveBackslashUnlessRoot\(PreviousDirectory\)\) <> 0 then begin\s*Result :='){
 throw 'Upgrade and rollback must reject a destination different from the registered installation directory'
}
if($text -notmatch '(?s)if \(CurPageID = wpSelectDir\) and IsUpgrade then begin\s*WizardForm.DirEdit.ReadOnly := True;\s*WizardForm.DirBrowseButton.Enabled := False;'){throw 'The existing installation directory must be read-only on the destination page'}
'PASS destination page and registered-directory gate'
$collisionGate=[regex]::Match($text,"(?s)if \(Result = ''\) and \(not IsUpgrade\) and\s*\(FileExists.*?Exit;\s*end;").Value
foreach($file in 'Microsoft.Web.WebView2.Core.dll','Microsoft.Web.WebView2.Wpf.dll','WebView2Loader.dll'){
 if(-not $collisionGate.Contains("FileExists(AddBackslash(WizardDirValue)+'$file')")){throw "First installation can overwrite an existing $file"}
}
'PASS WebView2 destination collision checks are limited to first installation'
'18 numeric upgrade cases plus installer static branch assertions; reads actual Inno code/version; not an installation run.'
