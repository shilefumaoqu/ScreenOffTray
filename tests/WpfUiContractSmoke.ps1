param([string]$OutputDirectory="",[string]$ReferenceRoot="")
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$output=if($OutputDirectory){$OutputDirectory}else{Join-Path $root ('checks/ui28-contract-'+(Get-Date -Format 'yyyyMMdd-HHmmss'))}
New-Item -ItemType Directory -Path $output -Force|Out-Null
$framework=Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
if(!$ReferenceRoot){
 $ReferenceRoot=Join-Path $env:LOCALAPPDATA 'ScreenOffTray-Build/Tools/net48-1.0.3/build/'
 if(!(Test-Path -LiteralPath $ReferenceRoot)){
  $ReferenceRoot=Get-ChildItem -LiteralPath (Join-Path $env:LOCALAPPDATA 'Packages') -Directory -Filter 'OpenAI.Codex_*' -ErrorAction SilentlyContinue |
   ForEach-Object { Join-Path $_.FullName 'LocalCache\Local\ScreenOffTray-Build\Tools\net48-1.0.3\build' } |
   Where-Object { Test-Path -LiteralPath $_ } | Select-Object -First 1
 }
}
if(!$ReferenceRoot -or !(Test-Path -LiteralPath $ReferenceRoot)){throw 'Reference assemblies were not found; pass -ReferenceRoot'}
$referenceRoot=$ReferenceRoot
& (Join-Path $framework 'MSBuild.exe') (Join-Path $root 'app_main/ScreenOffTray.Settings/ScreenOffTray.Settings.csproj') /p:Configuration=Release ('/p:TargetFrameworkRootPath='+$referenceRoot) /v:quiet /nologo
if($LASTEXITCODE){throw 'Settings build failed'}
$generated=Join-Path $output 'SettingsWindow.smoke.g.cs'
$markup=[IO.File]::ReadAllText((Join-Path $root 'app_main/ScreenOffTray.Settings/obj/Release/SettingsWindow.g.cs'))
$markup=$markup.Replace('/ScreenOffTray.Settings;component/','/WpfUiContractSmoke;component/')
[IO.File]::WriteAllText($generated,$markup,[Text.UTF8Encoding]::new($true))
$refs=@('/r:System.Drawing.dll','/r:System.Web.Extensions.dll','/r:System.dll','/r:System.Core.dll',
 ('/r:'+(Join-Path $framework 'WPF/PresentationFramework.dll')),
 ('/r:'+(Join-Path $framework 'WPF/PresentationCore.dll')),
 ('/r:'+(Join-Path $framework 'WPF/WindowsBase.dll')),
 ('/r:'+(Join-Path $framework 'System.Xaml.dll')))
$binary=Join-Path $output 'WpfUiContractSmoke.exe'
$sources=@($generated,
 (Join-Path $root 'app_main/ScreenOffTray.Settings/NativeBackdrop.cs'),(Join-Path $root 'app_main/Shared/ThemeMode.cs'),
 (Join-Path $root 'app_main/ScreenOffTray.Settings/ThemePalette.cs'),(Join-Path $root 'app_main/ScreenOffTray.Settings/UiStrings.cs'),
 (Join-Path $root 'app_main/ScreenOffTray.Settings/ReleaseHistory.cs'),(Join-Path $root 'app_main/ScreenOffTray.Settings/SettingsWindow.cs'),(Join-Path $root 'app_main/ScreenOffTray.Settings/WindowSizingPolicy.cs'),
 (Join-Path $root 'app_main/ScreenOffTray.Settings/ApplicationIcons.cs'),(Join-Path $root 'app_tools/Windows/ApplicationIconCache.cs'),
 (Join-Path $root 'app_tools/Windows/AudioSourceNames.cs'),(Join-Path $root 'app_main/Shared/HotkeyBinding.cs'),
 (Join-Path $root 'app_request/Settings/SettingsWire.cs'),(Join-Path $PSScriptRoot 'WpfUiContractSmoke.cs'))
& (Join-Path $framework 'csc.exe') /nologo /utf8output /target:exe /platform:x64 /langversion:5 /optimize+ /codepage:65001 /main:WpfUiContractSmoke ('/out:'+$binary) ('/win32manifest:'+(Join-Path $root 'app_main/ScreenOffTray.Settings/app.manifest')) $refs ('/resource:'+(Join-Path $root 'app_main/ScreenOffTray.Settings/obj/Release/ScreenOffTray.Settings.g.resources')+',WpfUiContractSmoke.g.resources') ('/resource:'+(Join-Path $root 'app_main/ScreenOffTray.Settings/Assets/ReleaseHistory.json')+',ScreenOffTray.ReleaseHistory.json') $sources 2>&1|Tee-Object (Join-Path $output 'compile.txt')
if($LASTEXITCODE){throw 'Contract smoke compile failed'}
Copy-Item -LiteralPath (Join-Path $root 'app_main/ScreenOffTray.Settings/App.config') -Destination ($binary+'.config')
& $binary $output 2>&1|Tee-Object (Join-Path $output 'run.txt')
if($LASTEXITCODE){throw 'Contract smoke failed'}
Get-Content -LiteralPath (Join-Path $output 'results.txt')
