$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$output=Join-Path $root 'checks/tray-focused'
New-Item -ItemType Directory -Path $output -Force | Out-Null
$exe=Join-Path $output 'TrayFocusedTests.exe'
& "$env:WINDIR/Microsoft.NET/Framework64/v4.0.30319/csc.exe" /nologo /target:exe /platform:x64 /langversion:5 /codepage:65001 /r:System.Drawing.dll /r:System.Windows.Forms.dll "/out:$exe" "/resource:$(Join-Path $root 'app_main/ScreenOffTray/TrayGlyphs.png'),ScreenOffTray.Ui.TrayGlyphs.png" (Join-Path $root 'app_main/ScreenOffTray/TrayMenu.cs') (Join-Path $root 'app_tools/Windows/ApplicationIconCache.cs') (Join-Path $PSScriptRoot 'TrayFocusedTests.cs')
if($LASTEXITCODE -ne 0){throw 'Compile failed'}
& $exe
if($LASTEXITCODE -ne 0){throw 'Tray focused tests failed'}
