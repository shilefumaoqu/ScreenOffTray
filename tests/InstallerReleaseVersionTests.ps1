$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$text=Get-Content -LiteralPath (Join-Path $root 'Installer/ScreenOffTray.iss') -Raw -Encoding UTF8
$version=[version]([regex]::Match($text,'#define ReleaseVersion "([\d.]+)"').Groups[1].Value)
$upper=[uint32]([regex]::Match($text,'VersionLS > (\d+)').Groups[1].Value)
$build=[Math]::Max(0,$version.Build);$revision=[Math]::Max(0,$version.Revision)
$expected=($build -shl 16) -bor $revision
if($upper -ne $expected){throw 'Installer comparison threshold differs from release version'}
foreach($sample in @(@('0.2.0.0',$true),@('0.2.1.0',$true),@('0.2.2.0',$true),@('0.2.3.0',$true),@('0.2.4.0',$true),@('0.2.4.1',$true),@('0.2.5.0',$true),@('0.2.5.1',$true),@('0.2.6.0',$true),@('0.2.6.1',$true),@('0.2.7.0',$true),@('0.2.7.1',$true),@('0.2.8.0',$true),@('0.2.8.1',$true),@('0.2.9.0',$true),@('0.2.9.1',$true),@('0.2.10.0',$true),@('0.2.10.1',$true),@('0.2.11.0',$true),@('0.2.11.1',$true),@('0.2.12.0',$true),@('0.2.12.1',$false),@('0.3.0.0',$false))){
 $v=[version]$sample[0];$ms=($v.Major -shl 16) -bor $v.Minor;$ls=($v.Build -shl 16) -bor $v.Revision
 $accepted=!($ms -gt 2 -or ($ms -eq 2 -and $ls -gt $upper))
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
'22 numeric upgrade cases plus installer static branch assertions; reads actual Inno code/version; not an installation run.'
