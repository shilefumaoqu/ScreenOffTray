param([switch]$Candidate)
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
function Read-Text([string]$relative) {
    return Get-Content -LiteralPath (Join-Path $root $relative) -Raw -Encoding UTF8
}
function Expect([string]$text, [string]$pattern, [string]$name) {
    if ($text -notmatch $pattern) { throw "Release version mismatch: $name" }
}
function ExpectText([string]$text, [string]$value, [string]$name) {
    if (!$text.Contains($value)) { throw "Release version mismatch: $name" }
}

$assembly = Read-Text 'app_main/Shared/AssemblyInfo.cs'
$version = [regex]::Match($assembly, 'AssemblyFileVersion\("(\d+\.\d+\.\d+)\.0"\)').Groups[1].Value
if (!$version) { throw 'AssemblyFileVersion was not found.' }
$fullVersion = $version + '.0'
$installer = Read-Text 'support/packaging/ScreenOffTray.iss'
$installerVersion = [regex]::Match($installer, '#define ReleaseVersion "(\d+\.\d+\.\d+)"').Groups[1].Value
if ($installerVersion -ne $version) { throw 'Installer and assembly release versions differ.' }
$parts = [version]$version
$revision = [Math]::Max(0, $parts.Revision)
$expectedHigh = ($parts.Major -shl 16) -bor $parts.Minor
$expectedLow = ($parts.Build -shl 16) -bor $revision
$gate = [regex]::Match($installer, 'VersionMS > (\d+)\) or \(\(VersionMS = (\d+)\) and \(VersionLS > (\d+)\)\)')
if (!$gate.Success -or [uint32]$gate.Groups[1].Value -ne $expectedHigh -or [uint32]$gate.Groups[2].Value -ne $expectedHigh) { throw 'Installer upgrade high version differs from release version.' }
$threshold = [uint32]$gate.Groups[3].Value
$installed = [regex]::Match($installer, '(?s)function InstalledVersionMatches.*?#else\s+Result := \(HighVersion = (\d+)\) and \(LowVersion = (\d+)\);')
if (!$installed.Success -or [uint32]$installed.Groups[1].Value -ne $expectedHigh -or [uint32]$installed.Groups[2].Value -ne $expectedLow) { throw 'Installed file version check differs from release version.' }
if ($threshold -ne $expectedLow) { throw 'Installer upgrade threshold differs from release version.' }

Expect (Read-Text 'app_main/ScreenOffTray.Settings/app.manifest') ('<assemblyIdentity version="'+[regex]::Escape($fullVersion)+'" name="ScreenOffTray.Settings"') 'settings manifest'
ExpectText (Read-Text 'app_main/ScreenOffTray.Settings/SettingsWindow.xaml') 'Text="{DynamicResource Str_VersionTag}"' 'settings version binding'
$strings = Read-Text 'app_main/ScreenOffTray.Settings/UiStrings.cs'
ExpectText $strings 'AssemblyFileVersionAttribute' 'settings version source'
ExpectText $strings 'resources["Str_AboutVersion"] = AboutVersionText(english)' 'settings version resource'
# Windows PowerShell 5.1 reads a UTF-8 script without BOM as the legacy code
# page. Keep the expected Unicode code points ASCII-only so the product text
# is checked exactly without depending on how this script itself is decoded.
$chineseVersion = [string]::Concat([char]0x7248, [char]0x672C)
ExpectText $strings ('(english ? "Version " : "' + $chineseVersion + ' ") + ShortVersion') 'localized settings version text'
$fallback = [regex]::Match($strings, 'return "(\d+\.\d+\.\d+)";').Groups[1].Value
if ($fallback -ne $version) { throw 'Settings version fallback differs from release version.' }
Expect (Read-Text 'support/packaging/build.ps1') ('ScreenOffTray-'+[regex]::Escape($version)+'-Setup-x64\.exe') 'build output'
$helpFiles = @(Get-ChildItem -LiteralPath (Join-Path $root 'support/resources') -Filter '*.html' -File)
if ($helpFiles.Count -ne 1) { throw 'Expected one public help file.' }
$helpPath = $helpFiles[0].FullName
$help = Get-Content -LiteralPath $helpPath -Raw -Encoding UTF8
Expect $help ('ScreenOffTray '+[regex]::Escape($version)+'</h1>') 'Chinese help title'
Expect $help ('Version '+[regex]::Escape($version)+' targets Windows') 'English help title'
if (!$Candidate) { foreach ($relative in @('README.md','README_EN.md')) {
    $readme = Read-Text $relative
    Expect $readme ('releases/tag/v'+[regex]::Escape($version)) ($relative + ' release link')
    Expect $readme ('ScreenOffTray-'+[regex]::Escape($version)+'-Setup-x64\.exe') ($relative + ' installer name')
}
}
Write-Output ('PASS release '+$version+' is consistent across assembly, manifest, settings, help, installer, builder (README links checked unless Candidate is set)')
