<#
.SYNOPSIS
  Starts the RDP Hero lab for a test session. Stop it again with lab\stop-lab.ps1.

.EXAMPLE
  .\lab\start-lab.ps1                     # VMs, Passbolt and the WSL SSH target
  .\lab\start-lab.ps1 -Only Vms           # just the Windows servers
  .\lab\start-lab.ps1 -Only Vms -Vm SRV01 # DC01 is always started with a member server
#>
[CmdletBinding()]
param(
    [ValidateSet('All', 'Vms', 'Passbolt', 'Ssh')]
    [string[]]$Only = 'All',
    [ValidateSet('DC01', 'SRV01', 'SRV02')]
    [string[]]$Vm
)
. (Join-Path $PSScriptRoot 'lab-common.ps1')
Assert-LabOwner
function Want([string]$Part) { $Only -contains 'All' -or $Only -contains $Part }

if (Want 'Vms') {
    $selected = if ($Vm) { $LabVms | Where-Object { $Vm -contains $_.Computer -or $_.Role -eq 'dc' } } else { $LabVms }
    try { $null = Get-VM -Name $LabVms[0].Name -ErrorAction Stop }
    catch {
        throw 'Cannot reach the lab VMs. Run lab\setup-lab.ps1 first, and sign out and in once after it so the ' +
              '"Hyper-V Administrators" membership applies (or run this script as administrator).'
    }
    foreach ($item in $selected | Sort-Object Role) { # dc first
        $state = (Get-VM -Name $item.Name).State
        if ($state -ne 'Running') {
            Write-LabStep "Starting $($item.Computer)"
            Start-VM -Name $item.Name
        }
    }
    Write-LabStep 'VMs are booting; RDP answers after about a minute.'
}

if (Want 'Passbolt') {
    if (-not (Test-LabDockerRunning)) {
        Write-LabStep 'Starting Docker Desktop (stopped again by stop-lab.ps1)'
        Start-Process 'C:\Program Files\Docker\Docker\Docker Desktop.exe'
        New-Item -ItemType File -Force (Join-Path $LabRoot 'passbolt\.docker-started-by-lab') | Out-Null
        $deadline = (Get-Date).AddMinutes(3)
        $up = $false
        do {
            Start-Sleep -Seconds 5
            $up = Test-LabDockerRunning
        } until ($up -or (Get-Date) -gt $deadline)
        if (-not $up) { throw 'Docker Desktop did not start within 3 minutes.' }
    }
    Write-LabStep 'Starting Passbolt (https://passbolt.lab.local:8443)'
    Invoke-LabCompose @('up', '-d')
    $deadline = (Get-Date).AddMinutes(4)
    $ready = $false
    do {
        Start-Sleep -Seconds 5
        try {
            $ready = (Invoke-WebRequest 'https://passbolt.lab.local:8443/healthcheck/status.json' -UseBasicParsing -TimeoutSec 5).StatusCode -eq 200
        } catch { }
    } until ($ready -or (Get-Date) -gt $deadline)
    if (-not $ready) { Write-Warning 'Passbolt is not answering yet. Check: docker compose -p rdphero-lab-passbolt logs passbolt' }

    $registered = Join-Path $LabRoot 'passbolt\admin-registered.txt'
    if ($ready -and -not (Test-Path $registered)) {
        Write-LabStep 'Registering the Passbolt admin account admin@lab.local'
        $output = Invoke-LabCompose @('exec', '-T', 'passbolt', 'su', '-m', '-c',
            '/usr/share/php/passbolt/bin/cake passbolt register_user -u admin@lab.local -f Lab -l Admin -r admin',
            '-s', '/bin/sh', 'www-data') | Out-String
        $link = [regex]::Match($output, 'https://\S+/setup/\S+').Value
        if ($link) {
            Set-Content -Path $registered -Value "Registered $(Get-Date -Format s). Setup link (single use): $link"
            Write-Host "Finish the Passbolt account in Edge or Chrome with the Passbolt extension:" -ForegroundColor Yellow
            Write-Host "  $link" -ForegroundColor Yellow
        }
        else { Write-Warning "Could not read the setup link. Output:`n$output" }
    }
}

if (Want 'Ssh') {
    $script = (& wsl.exe -d $LabWslDistro -e wslpath -a ($PSScriptRoot + '\wsl-ssh.sh')).Trim()
    $result = & wsl.exe -d $LabWslDistro -u root -e bash $script start
    if ($LASTEXITCODE -ne 0) { throw 'The WSL SSH target did not start. Is port 2222 in use?' }
    Write-LabStep "WSL SSH target on localhost:2222 (user labssh): $result"
}

Write-Host ''
Write-Host "Passwords: $LabSecretsFile. Stop everything with lab\stop-lab.ps1." -ForegroundColor Green
