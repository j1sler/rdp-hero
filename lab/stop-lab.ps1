<#
.SYNOPSIS
  Stops everything the RDP Hero lab runs, so it uses no CPU or RAM.

.PARAMETER Save
  Save the VMs' state instead of shutting them down (faster next start, uses disk space).
#>
[CmdletBinding()]
param(
    [ValidateSet('All', 'Vms', 'Passbolt', 'Ssh')]
    [string[]]$Only = 'All',
    [switch]$Save
)
. (Join-Path $PSScriptRoot 'lab-common.ps1')
$ErrorActionPreference = 'Continue'
function Want([string]$Part) { $Only -contains 'All' -or $Only -contains $Part }

if (Want 'Vms') {
    foreach ($item in $LabVms | Sort-Object Role -Descending) { # members first, DC last
        $vm = Get-VM -Name $item.Name -ErrorAction SilentlyContinue
        if ($vm -and $vm.State -eq 'Running') {
            Write-LabStep "$(if ($Save) { 'Saving' } else { 'Shutting down' }) $($item.Computer)"
            if ($Save) { Save-VM -Name $item.Name } else { Stop-VM -Name $item.Name -Force }
        }
    }
}

if (Want 'Passbolt') {
    $docker = $null
    try { $docker = Get-LabDockerExe } catch { }
    if ($docker) {
        if (Test-LabDockerRunning) {
            Write-LabStep 'Stopping Passbolt (data is kept)'
            try { Invoke-LabCompose @('stop') } catch { Write-Warning $_ }
            $marker = Join-Path $LabRoot 'passbolt\.docker-started-by-lab'
            if (Test-Path $marker) {
                Write-LabStep 'Stopping Docker Desktop (the lab started it)'
                Invoke-LabNative { & $docker desktop stop } | Out-Null
                if ($LASTEXITCODE -ne 0) { Write-Warning 'Could not stop Docker Desktop; quit it from the tray icon.' }
                Remove-Item $marker -ErrorAction SilentlyContinue
            }
        }
    }
}

if (Want 'Ssh') {
    # Only talk to WSL if it is already running; asking would boot it.
    $running = (& wsl.exe -l --running -q 2>$null) -join "`n" -replace "`0", ''
    if ($running -match [regex]::Escape($LabWslDistro)) {
        $script = (& wsl.exe -d $LabWslDistro -e wslpath -a ($PSScriptRoot + '\wsl-ssh.sh')).Trim()
        $result = & wsl.exe -d $LabWslDistro -u root -e bash $script stop
        Write-LabStep "WSL SSH target: $result (WSL shuts itself down when idle)"
    }
}

Write-Host 'Lab stopped.' -ForegroundColor Green
