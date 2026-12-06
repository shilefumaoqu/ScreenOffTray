param(
    [Parameter(Mandatory=$true)][string]$SettingsExecutable,
    [Parameter(Mandatory=$true)][string]$OutputDirectory
)
$ErrorActionPreference='Stop'
$root=Split-Path -Parent $PSScriptRoot
$output=(New-Item -ItemType Directory -Force -Path $OutputDirectory).FullName
$framework=Join-Path $env:WINDIR 'Microsoft.NET/Framework64/v4.0.30319'
$binary=Join-Path $output 'WpfCompositionRecoveryProbe.exe'
$measurements=Join-Path $output 'measurements'
$references=@('/r:System.dll','/r:System.Core.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll')
$sources=@(
    (Join-Path $PSScriptRoot 'WpfCompositionRecoveryProbe.cs'),
    (Join-Path $root 'app_request/Settings/SettingsPipeHost.cs'),
    (Join-Path $root 'app_request/Settings/SettingsWire.cs')
)
& (Join-Path $framework 'csc.exe') /nologo /utf8output /target:exe /platform:x64 /langversion:5 /optimize+ /codepage:65001 ('/out:'+$binary) $references $sources
if($LASTEXITCODE){throw 'Composition recovery probe compile failed'}
& $binary $SettingsExecutable $measurements
if($LASTEXITCODE){
    $failure=Join-Path $measurements 'failure.txt'
    if(Test-Path -LiteralPath $failure){Get-Content -LiteralPath $failure}
    throw 'Composition recovery probe failed'
}
Get-Content -LiteralPath (Join-Path $measurements 'results.txt')
