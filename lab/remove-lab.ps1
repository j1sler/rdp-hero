<#
.SYNOPSIS
  Removes the RDP Hero lab and undoes every change setup-lab.ps1 made to this PC.
  Run from an elevated PowerShell. Use -KeepFiles to keep D:\RdpHeroLab (ISO, certs, passwords).
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param([switch]$KeepFiles)
. (Join-Path $PSScriptRoot 'lab-common.ps1')
# Validate the lab folder before touching anything: an unmarked or odd RDPHERO_LAB stops here.
$labFolder = Assert-LabRoot
Assert-LabOwner # ... and so does a folder that is not the one this PC's lab was built from.
$ErrorActionPreference = 'Continue'
$problems = @()

# Passbolt first, while Docker can still be reached (stop-lab.ps1 may quit Docker Desktop).
$composeFile = Join-Path $labFolder 'passbolt\.env'
if (Test-Path -LiteralPath $composeFile) {
    $docker = $null
    try { $docker = Get-LabDockerExe } catch { }
    if ($docker) {
        $startedDocker = $false
        if (-not (Test-LabDockerRunning)) {
            Write-LabStep 'Starting Docker Desktop to delete the Passbolt data'
            Start-Process 'C:\Program Files\Docker\Docker\Docker Desktop.exe'
            $startedDocker = $true
            $deadline = (Get-Date).AddMinutes(3)
            while (-not (Test-LabDockerRunning) -and (Get-Date) -lt $deadline) { Start-Sleep -Seconds 5 }
        }
        try {
            Invoke-LabCompose @('down', '-v')
            Write-LabStep 'Deleted the Passbolt containers and data volumes'
        }
        catch { $problems += "Passbolt containers or volumes were not deleted: $($_.Exception.Message)" }
        if ($startedDocker) { Invoke-LabNative { & $docker desktop stop } | Out-Null }
    }
    else { $problems += 'Docker is not installed or not found, so the Passbolt volumes could not be checked.' }
}

& (Join-Path $PSScriptRoot 'stop-lab.ps1') -Only Vms, Ssh

# Each step reports its own failure; anything already gone counts as done.
function Invoke-LabCleanup([string]$What, [scriptblock]$Step) {
    try { & $Step }
    catch { $script:problems += "${What}: $($_.Exception.Message)" }
}

foreach ($item in $LabVms) {
    Invoke-LabCleanup "Remove VM $($item.Computer)" {
        if (Get-VM -Name $item.Name -ErrorAction SilentlyContinue) {
            Write-LabStep "Removing VM $($item.Computer)"
            Remove-VM -Name $item.Name -Force -ErrorAction Stop
        }
    }
}
Invoke-LabCleanup 'Remove the lab NAT' {
    Get-NetNat -Name $LabNat -ErrorAction SilentlyContinue | Remove-NetNat -Confirm:$false -ErrorAction Stop
}
Invoke-LabCleanup 'Remove the lab switch' {
    if (Get-VMSwitch -Name $LabSwitch -ErrorAction SilentlyContinue) { Remove-VMSwitch -Name $LabSwitch -Force -ErrorAction Stop }
}
Invoke-LabCleanup 'Remove the lab hosts entries' { Set-LabHostsFile @() | Out-Null } # only lines marked "# RdpHeroLab"
Invoke-LabCleanup 'Remove the trusted lab CA' {
    # Exact certificates only: the ones setup-lab.ps1 added and recorded.
    $thumbprints = @(if (Test-Path -LiteralPath $LabCaRecord) { Get-Content -LiteralPath $LabCaRecord })
    foreach ($thumbprint in $thumbprints | Where-Object { $_ -match '^[0-9A-Fa-f]{40}$' } | Sort-Object -Unique) {
        $path = "Cert:\LocalMachine\Root\$thumbprint"
        if (Test-Path $path) {
            Write-LabStep "Removing trusted lab CA $thumbprint"
            Remove-Item $path -ErrorAction Stop
        }
    }
    foreach ($left in Get-ChildItem Cert:\LocalMachine\Root | Where-Object Subject -like 'CN=RDP Hero Lab CA*') {
        Write-Warning "Still trusted, because the lab did not record adding it: $($left.Subject) $($left.Thumbprint). Remove it in certlm.msc if you do not need it."
    }
}
# Lab CRLs (machine store from setup, user store from manual tests). certutil fails when there is
# nothing to delete, so success is judged by what is left in the store afterwards.
foreach ($scope in @(@(), @('-user'))) {
    Invoke-LabCleanup "Remove the lab CRL ($(if ($scope) { 'user' } else { 'machine' }) store)" {
        Invoke-LabNative { & certutil @scope -delstore CA 'RDP Hero Lab CA (lab.local only)' } | Out-Null
        $left = Invoke-LabNative { & certutil @scope -store CA } | Select-String -SimpleMatch 'RDP Hero Lab CA'
        if ($left) { throw 'a lab CRL is still in the CA store' }
    }
}

# Only the membership setup-lab.ps1 added and recorded; access you had before stays.
if (Test-Path -LiteralPath $LabHvAdminRecord) {
    $sid = (Get-Content -LiteralPath $LabHvAdminRecord -TotalCount 1).Trim()
    try {
        Remove-LocalGroupMember -SID 'S-1-5-32-578' -Member $sid -ErrorAction Stop
        Write-LabStep "Removed $sid from Hyper-V Administrators (added by the lab setup)"
    }
    catch [Microsoft.PowerShell.Commands.MemberNotFoundException] { }
    catch { $problems += "Could not remove $sid from Hyper-V Administrators: $($_.Exception.Message)" }
}

Invoke-LabCleanup 'Remove the WSL SSH target' {
    $script = (& wsl.exe -d $LabWslDistro -e wslpath -a ($PSScriptRoot + '\wsl-ssh.sh')).Trim()
    # Deletes the labssh user only if the lab created it.
    Invoke-LabNative { & wsl.exe -d $LabWslDistro -u root -e bash $script remove } | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "WSL cleanup exited with $LASTEXITCODE" }
}

if ($problems) {
    # Keep the files (passwords, compose settings, SID record) so a second run can finish the job.
    Write-Warning ("Lab removal is incomplete; $labFolder was kept so you can run this again:`n - " + ($problems -join "`n - "))
    exit 1
}
if (-not $KeepFiles) {
    Write-LabStep "Deleting $labFolder"
    Get-ChildItem -LiteralPath $labFolder -Recurse -File -Force | ForEach-Object { $_.IsReadOnly = $false }
    Remove-Item -LiteralPath $labFolder -Recurse -Force
    Remove-Item -LiteralPath $LabOwnerFile -Force -ErrorAction SilentlyContinue
}
Write-Host 'Lab removed.' -ForegroundColor Green
