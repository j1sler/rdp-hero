# Shared settings for the RDP Hero home test lab. Dot-source from the other lab scripts.
# Windows PowerShell 5.1 compatible.

$ErrorActionPreference = 'Stop'

$LabRoot = if ($env:RDPHERO_LAB) { $env:RDPHERO_LAB } else { 'D:\RdpHeroLab' }
$LabRepo = Split-Path -Parent $PSScriptRoot
$LabIso = Join-Path $LabRoot 'iso\WindowsServer2025-Eval-26100.1742-en-us.iso'
$LabIsoBytes = 6014152704
$LabVmDir = Join-Path $LabRoot 'vms'
$LabCertDir = Join-Path $LabRoot 'certs'
$LabSecretsFile = Join-Path $LabRoot 'lab-secrets.json'
$LabLogDir = Join-Path $LabRoot 'logs'
$LabWslDistro = 'Ubuntu-24.04'

$LabDomain = 'lab.local'
$LabNetbios = 'LAB'
$LabSwitch = 'RdpHeroLab'
$LabNat = 'RdpHeroLabNat'
$LabPrefix = '10.77.0'
$LabGateway = "$LabPrefix.1"
$LabHostsMarker = '# RdpHeroLab'

# Hyper-V VM name, guest computer name, address, role. VMs never start with Windows.
$LabVms = @(
    [pscustomobject]@{ Name = 'RdpHeroLab-DC01';  Computer = 'DC01';  Ip = "$LabPrefix.10"; Role = 'dc';     Cert = 'dc01' }
    [pscustomobject]@{ Name = 'RdpHeroLab-SRV01'; Computer = 'SRV01'; Ip = "$LabPrefix.21"; Role = 'member'; Cert = 'srv01' }
    [pscustomobject]@{ Name = 'RdpHeroLab-SRV02'; Computer = 'SRV02'; Ip = "$LabPrefix.22"; Role = 'member'; Cert = 'srv02' }
)

$LabHostEntries = @(
    "$LabPrefix.10 dc01.$LabDomain"
    "$LabPrefix.21 srv01.$LabDomain"
    "$LabPrefix.22 srv02.$LabDomain"
    "127.0.0.1 passbolt.$LabDomain"
)

# DER of the CA's nameConstraints extension: permitted DNS lab.local, IP 10.77.0.0/24 and
# 127.0.0.1/32, nothing else. setup-lab.ps1 trusts the CA only with exactly these bytes.
$LabCaNameConstraintsHex = '3027a025300b82096c61622e6c6f63616c300a87080a4d0000ffffff00300a87087f000001ffffffff'
$LabMarker = '.rdphero-lab'
# SID that setup-lab.ps1 added to Hyper-V Administrators; remove-lab.ps1 undoes only that.
$LabHvAdminRecord = Join-Path $LabRoot 'hyperv-admin-added.sid'
# Thumbprints of the lab CAs setup-lab.ps1 trusted, one per line; remove-lab.ps1 removes only those.
$LabCaRecord = Join-Path $LabRoot 'lab-ca-added.thumbprints'

$LabHostsPath = Join-Path $env:SystemRoot 'System32\drivers\etc\hosts'
$LabHostsBackup = Join-Path $LabRoot 'hosts.original'
$LabDefaultHosts = @(
    '# Copyright (c) 1993-2009 Microsoft Corp.'
    '#'
    '# This is a sample HOSTS file used by Microsoft TCP/IP for Windows.'
    '#'
    '# localhost name resolution is handled within DNS itself.'
    '#	127.0.0.1       localhost'
    '#	::1             localhost'
)

# Reads the hosts file. A missing or zero-length file reads as empty; any other failure (a lock,
# access denied) is retried and then thrown, never mistaken for an empty file.
function Read-LabHostsFile {
    for ($try = 1; ; $try++) {
        try {
            if (-not (Test-Path -LiteralPath $LabHostsPath)) { return @() }
            return @([System.IO.File]::ReadAllLines($LabHostsPath))
        }
        catch [System.IO.IOException] {
            if ($try -ge 15) { throw }
            Start-Sleep -Seconds 2
        }
    }
}

# Rewrites the hosts file: everything except our marked lines, plus $LabLines.
# Never leaves it truncated: writes a temp file and swaps it in atomically. Each retry re-reads
# the file, so changes made meanwhile by other tools (Docker Desktop) are kept. Needs admin.
function Set-LabHostsFile([string[]]$LabLines) {
    $marker = [regex]::Escape($LabHostsMarker)
    for ($try = 1; ; $try++) {
        $current = Read-LabHostsFile
        if (-not (Test-Path -LiteralPath $LabHostsBackup) -and $current.Count -gt 0 -and
            -not ($current | Where-Object { $_ -match $marker })) {
            Copy-Item -LiteralPath $LabHostsPath -Destination $LabHostsBackup
        }
        $base = $current
        if ($base.Count -eq 0) {
            # Really empty (an earlier failed write): rebuild from the original copy, or the Windows default.
            $base = if (Test-Path -LiteralPath $LabHostsBackup) { @(Get-Content -LiteralPath $LabHostsBackup) } else { $LabDefaultHosts }
        }
        $wanted = @($base | Where-Object { $_ -notmatch $marker }) + @($LabLines | ForEach-Object { "$_ $LabHostsMarker" })
        if (($current -join "`n") -eq ($wanted -join "`n")) { return $false }
        $tmp = "$LabHostsPath.rdphero.tmp"
        [System.IO.File]::WriteAllLines($tmp, [string[]]$wanted, [System.Text.Encoding]::ASCII)
        try {
            if ($current.Count -eq 0 -and -not (Test-Path -LiteralPath $LabHostsPath)) { Move-Item -LiteralPath $tmp -Destination $LabHostsPath }
            else { [System.IO.File]::Replace($tmp, $LabHostsPath, [NullString]::Value) } # $null would become ""
            return $true
        }
        catch [System.IO.IOException] {
            Remove-Item -LiteralPath $tmp -ErrorAction SilentlyContinue
            if ($try -ge 15) { throw }
            Start-Sleep -Seconds 2
        }
    }
}

# Owner, SYSTEM and Administrators only, for folders holding keys and passwords. Throws if it fails.
# -KeepExplicit leaves permissions set directly on the files inside (Hyper-V's per-VM access to disks).
function Protect-LabPath([string]$Path, [switch]$KeepExplicit) {
    $isDir = (Get-Item -LiteralPath $Path).PSIsContainer
    & icacls $Path /reset /Q | Out-Null # drop grants set directly on it; inherited ones go below
    if ($LASTEXITCODE -ne 0) { throw "Could not restrict access to $Path." }
    $inherit = if ($isDir) { '(OI)(CI)' } else { '' }
    & icacls $Path /inheritance:r /grant:r "$($env:USERNAME):$($inherit)F" "*S-1-5-18:$($inherit)F" "*S-1-5-32-544:$($inherit)F" /Q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not restrict access to $Path." }
    if ($isDir -and -not $KeepExplicit) {
        if (Get-ChildItem -LiteralPath $Path -Force | Select-Object -First 1) {
            & icacls (Join-Path $Path '*') /reset /T /Q | Out-Null # existing files inherit the restricted ACL
            if ($LASTEXITCODE -ne 0) { throw "Could not restrict access to the files in $Path." }
        }
    }
}

# Refuses lab roots that could be someone else's data: relative paths, drive roots, links, and
# (unless -Create on an empty or new folder) folders without the lab marker.
function Assert-LabRoot([switch]$Create) {
    # Fully qualified local path like D:\RdpHeroLab (IsPathRooted also accepts "C:lab" and "\lab").
    if ($LabRoot -notmatch '^[A-Za-z]:\\[^\\]') { throw "RDPHERO_LAB must be a full path like D:\RdpHeroLab: $LabRoot" }
    $full = [System.IO.Path]::GetFullPath($LabRoot).TrimEnd('\')
    if ([System.IO.Path]::GetPathRoot($full).TrimEnd('\') -eq $full) { throw "The lab cannot live in a drive root: $full" }
    if (-not (Test-Path -LiteralPath $full)) {
        if ($Create) { return $full }
        throw "Lab folder $full does not exist."
    }
    $item = Get-Item -LiteralPath $full -Force
    if (-not $item.PSIsContainer -or ($item.Attributes -band [System.IO.FileAttributes]::ReparsePoint)) {
        throw "$full is not a plain folder."
    }
    if (Test-Path -LiteralPath (Join-Path $full $LabMarker)) { return $full }
    if ($Create -and -not (Get-ChildItem -LiteralPath $full -Force | Select-Object -First 1)) { return $full }
    throw "$full is not an RDP Hero lab folder (no $LabMarker marker). Choose an empty folder for RDPHERO_LAB."
}

# The VMs, switch, Docker project and WSL user have fixed names, so a PC can hold one lab only. This file
# names the folder that owns them; a second lab folder must never set up or delete another one's parts.
$LabOwnerFile = Join-Path $env:ProgramData 'RdpHeroLab.root'
function Assert-LabOwner([switch]$Claim) {
    $full = [System.IO.Path]::GetFullPath($LabRoot).TrimEnd('\')
    $owner = if (Test-Path -LiteralPath $LabOwnerFile) { "$(Get-Content -LiteralPath $LabOwnerFile -TotalCount 1)".Trim() } else { '' }
    if ($owner -eq $full) { return }
    # Also when that folder cannot be seen right now (drive offline): its VMs and Passbolt data still exist.
    if ($owner) {
        throw ("This PC already has a lab in $owner. Remove that one first (run remove-lab.ps1 with RDPHERO_LAB set to it). " +
            "Only if its VMs and Passbolt volumes are gone for good, delete $LabOwnerFile.")
    }
    if (-not $Claim) { throw "$full is not registered as this PC's lab. Run lab\prepare-lab.ps1 first." }
    Set-Content -LiteralPath $LabOwnerFile -Value $full -Encoding UTF8
}

function Write-LabStep([string]$Text) {
    Write-Host ("[{0:HH:mm:ss}] {1}" -f (Get-Date), $Text) -ForegroundColor Cyan
}

function Get-LabSecrets {
    if (-not (Test-Path $LabSecretsFile)) {
        throw "Missing $LabSecretsFile. Run lab\prepare-lab.ps1 first."
    }
    Get-Content $LabSecretsFile -Raw | ConvertFrom-Json
}

function New-LabPassword([int]$Length = 20) {
    # No y/z (German/English keyboard swap in VM consoles), no look-alikes, no shell or XML specials.
    $sets = @('ABCDEFGHJKLMNPQRSTUVWX', 'abcdefghijkmnpqrstuvwx', '23456789', '-+.')
    $rng = [System.Security.Cryptography.RandomNumberGenerator]::Create()
    $bytes = New-Object byte[] ($Length * 2)
    $rng.GetBytes($bytes)
    $rng.Dispose()
    $all = -join $sets
    [char[]]$chars = for ($i = 0; $i -lt $Length; $i++) {
        $set = if ($i -lt $sets.Count) { $sets[$i] } else { $all } # one of each class guaranteed
        $set[$bytes[$i] % $set.Length]
    }
    for ($i = $chars.Length - 1; $i -gt 0; $i--) {
        $j = $bytes[$Length + $i] % ($i + 1)
        $tmp = $chars[$i]; $chars[$i] = $chars[$j]; $chars[$j] = $tmp
    }
    -join $chars
}

function New-LabCredential([string]$User, [string]$Password) {
    New-Object System.Management.Automation.PSCredential($User, (ConvertTo-SecureString $Password -AsPlainText -Force))
}

function Test-LabAdmin {
    ([Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()).IsInRole(
        [Security.Principal.WindowsBuiltInRole]::Administrator)
}

function Get-LabDockerExe {
    $cmd = Get-Command docker -ErrorAction SilentlyContinue
    if ($cmd) { return $cmd.Source }
    $fallback = 'C:\Program Files\Docker\Docker\resources\bin\docker.exe'
    if (Test-Path $fallback) { return $fallback }
    throw 'Docker CLI not found. Install Docker Desktop.'
}

# Windows PowerShell 5.1 turns native stderr into terminating errors under 'Stop';
# docker writes progress there, so run it with 'Continue' and check the exit code.
function Invoke-LabNative([scriptblock]$Command) {
    $old = $ErrorActionPreference
    $ErrorActionPreference = 'Continue'
    try { & $Command 2>&1 | ForEach-Object { "$_" } }
    finally { $ErrorActionPreference = $old }
}

function Test-LabDockerRunning {
    $docker = Get-LabDockerExe
    Invoke-LabNative { & $docker info --format '{{.ServerVersion}}' } | Out-Null
    $LASTEXITCODE -eq 0
}

function Invoke-LabCompose([string[]]$Arguments) {
    $docker = Get-LabDockerExe
    $compose = Join-Path $PSScriptRoot 'passbolt\docker-compose.yaml'
    $envFile = Join-Path $LabRoot 'passbolt\.env'
    Invoke-LabNative { & $docker compose -f $compose --env-file $envFile @Arguments }
    if ($LASTEXITCODE -ne 0) { throw "docker compose $($Arguments -join ' ') failed." }
}
