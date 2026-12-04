#requires -Version 7.0
param([string]$OutputDirectory = '')
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$source = Join-Path $root 'app_main/ScreenOffTray/Oled/WindowLayoutSnapshot.cs'
if (!(Test-Path -LiteralPath $source)) { throw "Production source is missing: $source" }

if (!$OutputDirectory) {
    $OutputDirectory = Join-Path $root ('checks/window-layout-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
}
$OutputDirectory = [IO.Path]::GetFullPath($OutputDirectory)
if (Test-Path -LiteralPath $OutputDirectory) { throw 'Use a fresh output directory; previous evidence is preserved' }
[void][IO.Directory]::CreateDirectory($OutputDirectory)

$framework = Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$compiler = Join-Path $framework 'csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw ".NET Framework compiler not found: $compiler" }
$binary = Join-Path $OutputDirectory 'WindowLayoutTests.exe'
$compileLog = Join-Path $OutputDirectory 'compile.txt'
$references = @('/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll')
& $compiler /nologo /target:winexe /platform:x64 /langversion:5 /codepage:65001 `
    '/main:WindowLayoutTests' ("/out:$binary") $references `
    $source (Join-Path $PSScriptRoot 'WindowLayoutTests.cs') *> $compileLog
if ($LASTEXITCODE -ne 0) {
    Get-Content -LiteralPath $compileLog
    throw 'Window layout fixture compilation failed'
}

$launcherPath = Join-Path $PSScriptRoot 'MemoryIsolationRun.ps1'
$launcher = Get-Content -LiteralPath $launcherPath -Raw
$match = [regex]::Match($launcher, "(?s)Add-Type -TypeDefinition @'\r?\n(.*?)\r?\n'@")
if (!$match.Success) { throw 'Existing private desktop launcher definition was not found' }
if (!('MemoryPrivateDesktop' -as [type])) { Add-Type -TypeDefinition $match.Groups[1].Value }

$owner = [MemoryPrivateDesktop]::new()
$process = $null
try {
    $process = $owner.Start($binary, $OutputDirectory, 'layout', 30, 1)
    if (!$process.WaitForExit(30000)) { throw 'Isolated window layout fixture exceeded 30 seconds' }
    $exitCode = $owner.ExitCode
    if ($exitCode -ne 0) {
        $failure = Join-Path $OutputDirectory 'failure.txt'
        if (Test-Path -LiteralPath $failure) { Get-Content -LiteralPath $failure }
        throw "Isolated window layout fixture failed with exit code $exitCode"
    }
    $result = Join-Path $OutputDirectory 'result.txt'
    if (!(Test-Path -LiteralPath $result)) { throw 'Fixture exited without its result receipt' }
    Get-Content -LiteralPath $result
} finally {
    if ($process) { $process.Dispose() }
    $owner.Dispose()
}
