<#
.SYNOPSIS
  Publishes RDP Hero self-contained (no .NET runtime needed on the target PC)
  and produces a portable zip, the Inno Setup installer and SHA256SUMS.txt for both.

.DESCRIPTION
  Runs all tests first, so it needs a signed-in desktop session: some tests need WebView2, the Remote
  Desktop control or the terminal in a protected process. CI has no desktop and leaves those out (see .github\workflows\ci.yml).
  -SkipTests only builds; run the tests on their own then.

.EXAMPLE
  .\installer\build-installer.ps1
  .\installer\build-installer.ps1 -SkipTests
#>
[CmdletBinding()]
param(
    [switch]$SkipTests
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$project = Join-Path $root 'src\RdpHero\RdpHero.csproj'
$publishDir = Join-Path $root 'artifacts\publish'

function Find-Tool([string]$name, [string[]]$candidates) {
    $cmd = Get-Command $name -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    foreach ($c in $candidates) { if (Test-Path $c) { return $c } }
    throw "$name not found. Looked on PATH and in: $($candidates -join ', ')"
}

# Prefer an SDK-bearing dotnet (the machine-wide one may only carry runtimes).
$dotnet = $null
foreach ($c in @("$env:LOCALAPPDATA\Microsoft\dotnet\dotnet.exe", "$env:ProgramFiles\dotnet\dotnet.exe", (Get-Command dotnet -ErrorAction SilentlyContinue).Source)) {
    if ($c -and (Test-Path $c) -and (& $c --list-sdks | Select-String '^10\.')) { $dotnet = $c; break }
}
if (-not $dotnet) { throw 'No .NET 10 SDK found.' }

$iscc = Find-Tool 'ISCC.exe' @(
    "$env:LOCALAPPDATA\Programs\Inno Setup 6\ISCC.exe",
    "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe",
    "$env:ProgramFiles\Inno Setup 6\ISCC.exe")

[xml]$csproj = Get-Content $project
$version = ($csproj.Project.PropertyGroup | ForEach-Object { $_.Version } | Where-Object { $_ } | Select-Object -First 1)
if (-not $version) { $version = '0.0.0' }
Write-Host "Building RDP Hero $version" -ForegroundColor Cyan

$zip = Join-Path $root "artifacts\RdpHero-Portable-$version.zip"
$setup = Join-Path $root "artifacts\installer\RdpHero-Setup-$version.exe"
$sums = Join-Path $root 'artifacts\SHA256SUMS.txt'
# If this build stops halfway, nothing of an earlier one may lie next to it and look like its result.
foreach ($old in $zip, $setup, $sums) { if (Test-Path -LiteralPath $old) { Remove-Item -LiteralPath $old -Force } }

if (-not $SkipTests) {
    & $dotnet test (Join-Path $root 'RdpHero.slnx') -c Release
    if ($LASTEXITCODE -ne 0) { throw 'Tests failed.' }
}

if (Test-Path $publishDir) { Remove-Item $publishDir -Recurse -Force }
& $dotnet publish $project -c Release -r win-x64 --self-contained true `
    -p:PublishReadyToRun=true -p:DebugType=none -o $publishDir
if ($LASTEXITCODE -ne 0) { throw 'dotnet publish failed.' }
# Ship the license, third-party notices and README with every build (MIT/BSD notice requirements).
foreach ($doc in 'LICENSE', 'THIRD-PARTY-NOTICES.md', 'README.md') { Copy-Item (Join-Path $root $doc) $publishDir }
Copy-Item (Join-Path $root 'licenses') (Join-Path $publishDir 'licenses') -Recurse

# Portable zip: same self-contained build, just extract and run RdpHero.exe.
Add-Type -AssemblyName System.IO.Compression.FileSystem
[System.IO.Compression.ZipFile]::CreateFromDirectory($publishDir, $zip, [System.IO.Compression.CompressionLevel]::Optimal, $false)
Write-Host "Portable zip: $zip" -ForegroundColor Green

& $iscc "/DAppVersion=$version" "/DPublishDir=$publishDir" (Join-Path $PSScriptRoot 'RdpHero.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup compile failed.' }

Write-Host "Installer: $setup" -ForegroundColor Green

# Names without folders: on the release page, all three files sit next to each other.
$lines = foreach ($file in $setup, $zip) {
    '{0}  {1}' -f (Get-FileHash -LiteralPath $file -Algorithm SHA256).Hash.ToLowerInvariant(), (Split-Path -Leaf $file)
}
[System.IO.File]::WriteAllText($sums, ($lines -join "`n") + "`n") # LF and no BOM, so that sha256sum can read it
Write-Host "Checksums: $sums" -ForegroundColor Green
