<#
.SYNOPSIS
  Builds the RDP Hero home lab in Hyper-V. Run ONCE from an elevated PowerShell:

      powershell -ExecutionPolicy Bypass -File .\lab\setup-lab.ps1

  Safe to re-run: finished steps are skipped. Takes about 45-60 minutes unattended.

  -Rebuild DC01 (or SRV01/SRV02) deletes that VM and its disk and builds it again. Rebuilding DC01
  also rebuilds SRV01 and SRV02, because they belong to its domain.
  Leaves every VM shut down. Use lab\start-lab.ps1 / lab\stop-lab.ps1 afterwards.

  What it changes on this PC (lab\remove-lab.ps1 undoes all of it):
    - adds you to the local "Hyper-V Administrators" group (start/stop without admin; sign out once)
    - trusts the lab CA (LocalMachine\Root); it is name-constrained to lab.local + lab IPs
    - adds lab names to the hosts file between "# RdpHeroLab" markers
    - creates the internal switch "RdpHeroLab" (10.77.0.0/24) and, if possible, a NAT for it
    - creates three VMs under D:\RdpHeroLab\vms that never start automatically
#>
#Requires -RunAsAdministrator
[CmdletBinding()]
param(
    [ValidateSet('DC01', 'SRV01', 'SRV02')]
    [string[]]$Rebuild = @()
)

. (Join-Path $PSScriptRoot 'lab-common.ps1')
$null = Assert-LabRoot # must be the marked folder prepare-lab.ps1 created
Assert-LabOwner
New-Item -ItemType Directory -Force $LabLogDir, $LabVmDir | Out-Null
Start-Transcript -Path (Join-Path $LabLogDir ("setup-{0:yyyyMMdd-HHmmss}.log" -f (Get-Date))) | Out-Null
try {

# ---------------------------------------------------------------- checks
Write-LabStep 'Checking prerequisites'
if (-not (Get-Command New-VM -ErrorAction SilentlyContinue)) { throw 'Hyper-V PowerShell module is missing. Enable Hyper-V first.' }
if ((Get-Service vmms).Status -ne 'Running') { throw 'The Hyper-V service (vmms) is not running.' }
$lastSize = -1
while ((Test-Path $LabIso) -and (Get-Item $LabIso).Length -lt $LabIsoBytes -and (Get-Item $LabIso).Length -ne $lastSize) {
    $lastSize = (Get-Item $LabIso).Length
    Write-LabStep ("Waiting for the ISO download: {0:N1} of {1:N1} GB" -f ($lastSize / 1GB), ($LabIsoBytes / 1GB))
    Start-Sleep -Seconds 60 # stops waiting once the file has not grown for a minute
}
if (-not (Test-Path $LabIso) -or (Get-Item $LabIso).Length -ne $LabIsoBytes) {
    throw "The Windows Server ISO is missing or incomplete: $LabIso (expected $LabIsoBytes bytes)."
}
$secrets = Get-LabSecrets
foreach ($file in 'lab-ca.cer', 'dc01.pfx', 'srv01.pfx', 'srv02.pfx') {
    if (-not (Test-Path (Join-Path $LabCertDir $file))) { throw "Missing $file. Run lab\prepare-lab.ps1 first." }
}
$localAdmin = New-LabCredential 'Administrator' $secrets.LocalAdmin
$domainAdmin = New-LabCredential "$LabNetbios\Administrator" $secrets.LocalAdmin

# ---------------------------------------------------------------- this PC
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$hvAdmins = Get-LocalGroup -SID 'S-1-5-32-578'
try {
    Add-LocalGroupMember -Group $hvAdmins -Member $identity.User.Value -ErrorAction Stop
    # Recorded so remove-lab.ps1 undoes exactly this, and never access you had before.
    Set-Content -LiteralPath $LabHvAdminRecord -Value $identity.User.Value -Encoding ASCII
    Write-LabStep "Added $($identity.Name) to '$($hvAdmins.Name)' (takes effect after you sign out and in)"
}
catch [Microsoft.PowerShell.Commands.MemberExistsException] { }

$caFile = Join-Path $LabCertDir 'lab-ca.cer'
# Trust only the CA prepare-lab.ps1 pinned (in the ACL-restricted secrets file), and only with
# exactly the lab's name constraints. The bytes are read once: what is checked is what is imported.
$caBytes = [System.IO.File]::ReadAllBytes($caFile)
$caHash = -join ([System.Security.Cryptography.SHA256]::Create().ComputeHash($caBytes) | ForEach-Object { $_.ToString('X2') })
if (-not $secrets.LabCaFileSha256 -or $caHash -ne $secrets.LabCaFileSha256) {
    throw "$caFile does not match the CA pinned by prepare-lab.ps1. Refusing to trust it."
}
$ca = New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 (,$caBytes)
$constraints = $ca.Extensions | Where-Object { $_.Oid.Value -eq '2.5.29.30' }
$constraintsHex = if ($constraints) { -join ($constraints.RawData | ForEach-Object { $_.ToString('x2') }) } else { '' }
if (-not $constraints -or -not $constraints.Critical -or $constraintsHex -ne $LabCaNameConstraintsHex) {
    throw 'The lab CA is not limited to lab.local and the lab addresses; refusing to trust it.'
}
if (-not (Test-Path "Cert:\LocalMachine\Root\$($ca.Thumbprint)")) {
    Write-LabStep "Trusting lab CA $($ca.Thumbprint) (lab.local only)"
    $store = New-Object System.Security.Cryptography.X509Certificates.X509Store('Root', 'LocalMachine')
    $store.Open('ReadWrite')
    try { $store.Add($ca) } finally { $store.Close() }
    Add-Content -LiteralPath $LabCaRecord -Value $ca.Thumbprint -Encoding ASCII
}
# Windows will not fetch the CRL from anywhere, so it must already be in the store:
# without it schannel and the RDP client report "revocation status unknown".
Write-LabStep 'Installing the lab CA revocation list'
& certutil -addstore CA (Join-Path $LabCertDir 'lab-ca.crl') | Out-Null
if ($LASTEXITCODE -ne 0) { throw 'Could not add the lab CRL to the CA store.' }

if (Set-LabHostsFile $LabHostEntries) {
    Write-LabStep ("Updated hosts file" + $(if (Test-Path $LabHostsBackup) { " (original kept in $LabHostsBackup)" } else { '' }))
}

# ---------------------------------------------------------------- network
if (-not (Get-VMSwitch -Name $LabSwitch -ErrorAction SilentlyContinue)) {
    Write-LabStep "Creating internal switch $LabSwitch"
    New-VMSwitch -Name $LabSwitch -SwitchType Internal | Out-Null
}
$hostNic = Get-NetAdapter | Where-Object Name -eq "vEthernet ($LabSwitch)"
if (-not (Get-NetIPAddress -InterfaceIndex $hostNic.ifIndex -IPAddress $LabGateway -ErrorAction SilentlyContinue)) {
    New-NetIPAddress -InterfaceIndex $hostNic.ifIndex -IPAddress $LabGateway -PrefixLength 24 | Out-Null
}
if (-not (Get-NetNat -Name $LabNat -ErrorAction SilentlyContinue)) {
    try {
        New-NetNat -Name $LabNat -InternalIPInterfaceAddressPrefix "$LabPrefix.0/24" | Out-Null
        Write-LabStep 'NAT created: lab VMs can reach the internet'
    }
    catch { Write-Warning "No NAT ($($_.Exception.Message)). The lab works offline; Windows Update in the VMs will not." }
}

# ---------------------------------------------------------------- base disk
# Until a VM has finished Windows setup, its disk holds an answer file with the lab administrator
# password. If setup fails before that, the file stays, so nobody else may read the disks.
New-Item -ItemType Directory -Force $LabVmDir | Out-Null
Protect-LabPath $LabVmDir -KeepExplicit
$base = Join-Path $LabVmDir 'base-ws2025-standard.vhdx'
if (-not (Test-Path $base)) {
    Write-LabStep 'Building the base disk from the ISO (about 10 minutes)'
    $iso = Mount-DiskImage -ImagePath $LabIso -PassThru
    try {
        $isoLetter = ($iso | Get-Volume).DriveLetter
        $wim = "${isoLetter}:\sources\install.wim"
        $image = Get-WindowsImage -ImagePath $wim |
            Where-Object { $_.ImageName -match 'Standard' -and $_.ImageName -match 'Desktop Experience' } | Select-Object -First 1
        if (-not $image) { throw 'Standard (Desktop Experience) image not found in install.wim.' }
        Write-LabStep "Using image $($image.ImageIndex): $($image.ImageName)"
        $tmp = $base -replace '\.vhdx$', '.partial.vhdx' # Hyper-V insists on a .vhdx extension
        Remove-Item $tmp -ErrorAction SilentlyContinue
        New-VHD -Path $tmp -SizeBytes 80GB -Dynamic | Out-Null
        $disk = Mount-VHD -Path $tmp -Passthru | Get-Disk
        try {
            Initialize-Disk -Number $disk.Number -PartitionStyle GPT
            # EFI partition: created as basic data so it can be formatted and lettered, retyped after bcdboot.
            $sys = New-Partition -DiskNumber $disk.Number -Size 260MB -GptType '{ebd0a0a2-b9e5-4433-87c0-68b6b72699c7}' -AssignDriveLetter
            Format-Volume -Partition $sys -FileSystem FAT32 -NewFileSystemLabel 'System' -Confirm:$false | Out-Null
            $os = New-Partition -DiskNumber $disk.Number -UseMaximumSize -AssignDriveLetter
            Format-Volume -Partition $os -FileSystem NTFS -NewFileSystemLabel 'Windows' -Confirm:$false | Out-Null
            $sysLetter = (Get-Partition -DiskNumber $disk.Number -PartitionNumber $sys.PartitionNumber).DriveLetter
            $osLetter = (Get-Partition -DiskNumber $disk.Number -PartitionNumber $os.PartitionNumber).DriveLetter
            Expand-WindowsImage -ImagePath $wim -Index $image.ImageIndex -ApplyPath "${osLetter}:\" | Out-Null
            & bcdboot "${osLetter}:\Windows" /s "${sysLetter}:" /f UEFI | Out-Null
            if ($LASTEXITCODE -ne 0) { throw 'bcdboot failed.' }
            Remove-PartitionAccessPath -DiskNumber $disk.Number -PartitionNumber $sys.PartitionNumber -AccessPath "${sysLetter}:\"
            Set-Partition -DiskNumber $disk.Number -PartitionNumber $sys.PartitionNumber -GptType '{c12a7328-f81f-11d2-ba4b-00a0c93ec93b}'
        }
        finally { Dismount-VHD -Path $tmp }
        Rename-Item $tmp (Split-Path $base -Leaf)
        Set-ItemProperty $base -Name IsReadOnly -Value $true # parent of the VM disks; never boot it
    }
    finally { Dismount-DiskImage -ImagePath $LabIso | Out-Null }
}

# ---------------------------------------------------------------- VMs
if ($Rebuild -contains 'DC01') { $Rebuild = @('DC01', 'SRV01', 'SRV02') } # members belong to the old domain
foreach ($vm in $LabVms | Where-Object { $Rebuild -contains $_.Computer }) {
    if (Get-VM -Name $vm.Name -ErrorAction SilentlyContinue) {
        Write-LabStep "Rebuilding $($vm.Computer): removing the VM and its disk"
        Stop-VM -Name $vm.Name -TurnOff -Force -ErrorAction SilentlyContinue
        Remove-VM -Name $vm.Name -Force
    }
    Remove-Item -LiteralPath (Join-Path $LabVmDir "$($vm.Computer).vhdx") -Force -ErrorAction SilentlyContinue
}

function New-LabUnattend([string]$Computer) {
@"
<?xml version="1.0" encoding="utf-8"?>
<unattend xmlns="urn:schemas-microsoft-com:unattend">
  <settings pass="specialize">
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <ComputerName>$Computer</ComputerName>
      <TimeZone>$((Get-TimeZone).Id)</TimeZone>
    </component>
  </settings>
  <settings pass="oobeSystem">
    <component name="Microsoft-Windows-International-Core" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <InputLocale>$((Get-Culture).Name)</InputLocale>
      <SystemLocale>en-US</SystemLocale>
      <UILanguage>en-US</UILanguage>
      <UserLocale>$((Get-Culture).Name)</UserLocale>
    </component>
    <component name="Microsoft-Windows-Shell-Setup" processorArchitecture="amd64" publicKeyToken="31bf3856ad364e35" language="neutral" versionScope="nonSxS">
      <OOBE>
        <HideEULAPage>true</HideEULAPage>
      </OOBE>
      <UserAccounts>
        <AdministratorPassword>
          <Value>$($secrets.LocalAdmin)</Value>
          <PlainText>true</PlainText>
        </AdministratorPassword>
      </UserAccounts>
    </component>
  </settings>
</unattend>
"@
}

foreach ($vm in $LabVms) {
    if (Get-VM -Name $vm.Name -ErrorAction SilentlyContinue) { continue }
    Write-LabStep "Creating VM $($vm.Name)"
    $vhd = Join-Path $LabVmDir "$($vm.Computer).vhdx"
    if (-not (Test-Path $vhd)) { New-VHD -Path $vhd -ParentPath $base -Differencing | Out-Null }
    # The VM does not exist yet, so nothing else needs this disk: drop permissions left on it, so that only
    # the restricted ones of the folder apply. New-VM adds the VM's own access again.
    & icacls $vhd /reset /Q | Out-Null
    if ($LASTEXITCODE -ne 0) { throw "Could not restrict access to $vhd." }
    # It has never booted either: (re)write its answer file.
    $disk = Mount-VHD -Path $vhd -Passthru | Get-Disk
    try {
        $osPart = Get-Partition -DiskNumber $disk.Number | Sort-Object Size -Descending | Select-Object -First 1
        # Windows often re-assigns the letter the base disk had; add one only if it did not.
        $letter = (Get-Partition -DiskNumber $disk.Number -PartitionNumber $osPart.PartitionNumber).DriveLetter
        if ("$letter" -notmatch '^[A-Za-z]$') { # no letter shows as [char]0
            $osPart | Add-PartitionAccessPath -AssignDriveLetter
            $letter = (Get-Partition -DiskNumber $disk.Number -PartitionNumber $osPart.PartitionNumber).DriveLetter
        }
        if (-not (Test-Path "${letter}:\Windows\System32")) { throw "Could not find Windows on $vhd (drive '$letter')." }
        New-Item -ItemType Directory -Force "${letter}:\Windows\Panther" | Out-Null
        Set-Content -Path "${letter}:\Windows\Panther\unattend.xml" -Value (New-LabUnattend $vm.Computer) -Encoding UTF8
    }
    finally { Dismount-VHD -Path $vhd }
    New-VM -Name $vm.Name -Generation 2 -MemoryStartupBytes 2GB -VHDPath $vhd -SwitchName $LabSwitch -Path $LabVmDir | Out-Null
    Set-VM -Name $vm.Name -ProcessorCount 2 -DynamicMemory -MemoryMinimumBytes 1GB -MemoryMaximumBytes 4GB `
        -AutomaticStartAction Nothing -AutomaticStopAction ShutDown -AutomaticCheckpointsEnabled $false
    Set-VMFirmware -VMName $vm.Name -SecureBootTemplate MicrosoftWindows
}

foreach ($vm in $LabVms) {
    if ((Get-VM -Name $vm.Name).State -ne 'Running') { Start-VM -Name $vm.Name }
}

function Wait-LabVm([string]$Name, [pscredential]$Credential, [scriptblock]$Probe = { $env:COMPUTERNAME }, [int]$Minutes = 30,
    [object[]]$ArgumentList = @()) {
    $deadline = (Get-Date).AddMinutes($Minutes)
    $lastError = 'no attempt yet'
    while ((Get-Date) -lt $deadline) {
        try { return Invoke-Command -VMName $Name -Credential $Credential -ScriptBlock $Probe -ArgumentList $ArgumentList -ErrorAction Stop }
        catch { $lastError = $_.Exception.Message; Start-Sleep -Seconds 15 }
    }
    throw "$Name did not become ready within $Minutes minutes. Last error: $lastError"
}

# Ready = AD answers locally and the DC's DNS records exist (members find the domain through them).
# Queries localhost directly: the domain locator is exactly what may not work yet after promotion.
$LabAdReady = {
    param($domain)
    foreach ($svc in 'DNS', 'NTDS', 'Netlogon', 'ADWS') {
        if ((Get-Service $svc).Status -ne 'Running') { Start-Service $svc -ErrorAction SilentlyContinue }
    }
    $root = (Get-ADDomain -Server localhost -ErrorAction Stop).DNSRoot
    if (-not (Resolve-DnsName "_ldap._tcp.dc._msdcs.$domain" -Type SRV -Server 127.0.0.1 -DnsOnly -ErrorAction SilentlyContinue)) {
        & nltest /dsregdns | Out-Null # re-register the DC's SRV records, then retry
        throw "SRV records for $domain are not registered yet."
    }
    $root
}

function Set-LabNetwork([string]$Name, [pscredential]$Credential, [string]$Ip, [string]$Dns) {
    Invoke-Command -VMName $Name -Credential $Credential -ArgumentList $Ip, $Dns, $LabGateway -ScriptBlock {
        param($ip, $dns, $gateway)
        $nic = Get-NetAdapter | Where-Object Status -eq 'Up' | Select-Object -First 1
        if (-not (Get-NetIPAddress -InterfaceIndex $nic.ifIndex -IPAddress $ip -ErrorAction SilentlyContinue)) {
            Set-NetIPInterface -InterfaceIndex $nic.ifIndex -Dhcp Disabled
            Get-NetIPAddress -InterfaceIndex $nic.ifIndex -AddressFamily IPv4 -ErrorAction SilentlyContinue | Remove-NetIPAddress -Confirm:$false
            New-NetIPAddress -InterfaceIndex $nic.ifIndex -IPAddress $ip -PrefixLength 24 -DefaultGateway $gateway | Out-Null
        }
        Set-DnsClientServerAddress -InterfaceIndex $nic.ifIndex -ServerAddresses $dns
        Set-NetConnectionProfile -InterfaceIndex $nic.ifIndex -NetworkCategory Private -ErrorAction SilentlyContinue
        # Remote Desktop with NLA, and ping for troubleshooting.
        Set-ItemProperty 'HKLM:\System\CurrentControlSet\Control\Terminal Server' -Name fDenyTSConnections -Value 0
        Set-ItemProperty 'HKLM:\System\CurrentControlSet\Control\Terminal Server\WinStations\RDP-Tcp' -Name UserAuthentication -Value 1
        Enable-NetFirewallRule -Group '@FirewallAPI.dll,-28752'
        Enable-NetFirewallRule -Name 'FPS-ICMP4-ERQ-In*' -ErrorAction SilentlyContinue
        Remove-Item "$env:SystemRoot\Panther\unattend.xml" -ErrorAction SilentlyContinue
    }
}

# ---------------------------------------------------------------- DC01
$dc = $LabVms | Where-Object Role -eq 'dc'
Write-LabStep "Waiting for $($dc.Computer) to finish Windows setup"
# DomainRole 4/5 = domain controller. Checked with the domain login, which only exists after promotion.
$isDc = $false
try {
    $isDc = (Invoke-Command -VMName $dc.Name -Credential $domainAdmin -ErrorAction Stop -ScriptBlock {
        (Get-CimInstance Win32_ComputerSystem).DomainRole }) -ge 4
} catch { }
if (-not $isDc) {
    Wait-LabVm $dc.Name $localAdmin | Out-Null
    Set-LabNetwork $dc.Name $localAdmin $dc.Ip '127.0.0.1'
    Write-LabStep "Promoting $($dc.Computer) to domain controller for $LabDomain (about 10 minutes)"
    Invoke-Command -VMName $dc.Name -Credential $localAdmin -ArgumentList $LabDomain, $LabNetbios, $secrets.LocalAdmin -ScriptBlock {
        param($domain, $netbios, $dsrm)
        Install-WindowsFeature AD-Domain-Services -IncludeManagementTools | Out-Null
        Import-Module ADDSDeployment
        Install-ADDSForest -DomainName $domain -DomainNetbiosName $netbios -InstallDns -Force -NoRebootOnCompletion `
            -SafeModeAdministratorPassword (ConvertTo-SecureString $dsrm -AsPlainText -Force) -WarningAction SilentlyContinue | Out-Null
    }
    # A clean Windows restart: a hard reset right after promotion leaves AD half-started.
    Restart-VM -Name $dc.Name -Type Reboot -Force -Wait -For Heartbeat
}
Write-LabStep "Waiting for Active Directory and DNS on $($dc.Computer)"
try { Wait-LabVm $dc.Name $domainAdmin -Probe $LabAdReady -ArgumentList $LabDomain -Minutes 12 | Out-Null }
catch {
    Write-LabStep "Active Directory is not up yet ($($_.Exception.Message)). Restarting $($dc.Computer) cleanly once."
    Restart-VM -Name $dc.Name -Type Reboot -Force -Wait -For Heartbeat
    try { Wait-LabVm $dc.Name $domainAdmin -Probe $LabAdReady -ArgumentList $LabDomain -Minutes 20 | Out-Null }
    catch {
        $diag = try {
            Invoke-Command -VMName $dc.Name -Credential $domainAdmin -ErrorAction Stop -ScriptBlock {
                Get-Service NTDS, DNS, Netlogon, ADWS, DFSR, KDC | ForEach-Object { "$($_.Name)=$($_.Status)" }
                Get-WinEvent -FilterHashtable @{ LogName = 'Directory Service', 'DFS Replication', 'DNS Server'; Level = 1, 2 } `
                    -MaxEvents 6 -ErrorAction SilentlyContinue | ForEach-Object { "[$($_.LogName) $($_.Id)] $($_.Message -replace '\s+', ' ')" }
            }
        } catch { "diagnostics unavailable: $($_.Exception.Message)" }
        throw ("$($dc.Computer) is promoted but Active Directory does not come up. Rebuild it with: " +
               "setup-lab.ps1 -Rebuild DC01`n" + ($diag -join "`n"))
    }
}

Write-LabStep 'Creating lab users (labuser, labadmin)'
Invoke-Command -VMName $dc.Name -Credential $domainAdmin -ArgumentList $secrets.LabUser, $secrets.LabAdmin, $LabDomain -ScriptBlock {
    param($userPw, $adminPw, $domain)
    $PSDefaultParameterValues['*-AD*:Server'] = 'localhost'
    foreach ($u in @(@{ Name = 'labuser'; Pw = $userPw; Display = 'Lab User' }, @{ Name = 'labadmin'; Pw = $adminPw; Display = 'Lab Admin' })) {
        if (-not (Get-ADUser -Filter "SamAccountName -eq '$($u.Name)'")) {
            New-ADUser -Name $u.Display -SamAccountName $u.Name -UserPrincipalName "$($u.Name)@$domain" `
                -AccountPassword (ConvertTo-SecureString $u.Pw -AsPlainText -Force) -Enabled $true -PasswordNeverExpires $true
        }
    }
    Add-ADGroupMember -Identity 'Domain Admins' -Members labadmin -ErrorAction SilentlyContinue
    Set-DnsServerForwarder -IPAddress 1.1.1.1, 9.9.9.9 -ErrorAction SilentlyContinue
}

# ---------------------------------------------------------------- members
foreach ($vm in $LabVms | Where-Object Role -eq 'member') {
    $joined = $false
    try {
        $joined = Invoke-Command -VMName $vm.Name -Credential $domainAdmin -ScriptBlock { (Get-CimInstance Win32_ComputerSystem).PartOfDomain } -ErrorAction Stop
    } catch { }
    if (-not $joined) {
        Write-LabStep "Waiting for $($vm.Computer), then joining it to $LabDomain"
        Wait-LabVm $vm.Name $localAdmin | Out-Null
        Set-LabNetwork $vm.Name $localAdmin $vm.Ip $dc.Ip
        # A new static address needs a few seconds before it is usable, and the domain is found
        # through DC01's DNS: wait for that, then join (the probe retries the whole step).
        $join = {
            param($domain, $pw, $netbios, $dcIp)
            Clear-DnsClientCache
            if (-not (Resolve-DnsName "_ldap._tcp.dc._msdcs.$domain" -Type SRV -Server $dcIp -DnsOnly -ErrorAction SilentlyContinue)) {
                throw "Cannot find $domain through DNS at $dcIp yet."
            }
            if ((Get-CimInstance Win32_ComputerSystem).PartOfDomain) { return $true }
            $cred = New-Object System.Management.Automation.PSCredential("$netbios\Administrator", (ConvertTo-SecureString $pw -AsPlainText -Force))
            Add-Computer -DomainName $domain -Credential $cred -Force -WarningAction SilentlyContinue -ErrorAction Stop
            $true
        }
        Wait-LabVm $vm.Name $localAdmin -Probe $join -ArgumentList $LabDomain, $secrets.LocalAdmin, $LabNetbios, $dc.Ip -Minutes 10 | Out-Null
        Restart-VM -Name $vm.Name -Type Reboot -Force -Wait -For Heartbeat
        Wait-LabVm $vm.Name $domainAdmin -Probe { (Get-CimInstance Win32_ComputerSystem).PartOfDomain } | Out-Null
    }
    Invoke-Command -VMName $vm.Name -Credential $domainAdmin -ArgumentList $LabNetbios -ScriptBlock {
        param($netbios)
        $rdpUsers = Get-LocalGroup -SID 'S-1-5-32-555'
        if (-not (Get-LocalGroupMember -Group $rdpUsers | Where-Object Name -eq "$netbios\labuser")) {
            Add-LocalGroupMember -Group $rdpUsers -Member "$netbios\labuser"
        }
    }
}

# ---------------------------------------------------------------- RDP certificates
foreach ($vm in $LabVms) {
    Write-LabStep "Installing the lab RDP certificate on $($vm.Computer)"
    $session = New-PSSession -VMName $vm.Name -Credential $domainAdmin
    try {
        Copy-Item -Path (Join-Path $LabCertDir "$($vm.Cert).pfx") -Destination 'C:\Windows\Temp\rdp.pfx' -ToSession $session -Force
        # The guests get the CA bytes that passed the pin and constraint checks above, not the file again.
        Invoke-Command -Session $session -ArgumentList $secrets.PfxPassword, $caBytes -ScriptBlock {
            param($pfxPw, [byte[]]$caBytes)
            $cert = Import-PfxCertificate -FilePath C:\Windows\Temp\rdp.pfx -CertStoreLocation Cert:\LocalMachine\My `
                -Password (ConvertTo-SecureString $pfxPw -AsPlainText -Force)
            Remove-Item C:\Windows\Temp\rdp.pfx -Force
            # The server trusts the lab CA too, so it builds and presents a complete chain.
            $root = New-Object System.Security.Cryptography.X509Certificates.X509Store('Root', 'LocalMachine')
            $root.Open('ReadWrite')
            try { $root.Add((New-Object System.Security.Cryptography.X509Certificates.X509Certificate2 (,$caBytes))) }
            finally { $root.Close() }
            # TermService runs as NETWORK SERVICE and must read the private key.
            $rsa = [System.Security.Cryptography.X509Certificates.RSACertificateExtensions]::GetRSAPrivateKey($cert)
            $keyFile = if ($rsa -is [System.Security.Cryptography.RSACng]) {
                Join-Path $env:ProgramData "Microsoft\Crypto\Keys\$($rsa.Key.UniqueName)"
            } else {
                Join-Path $env:ProgramData "Microsoft\Crypto\RSA\MachineKeys\$($rsa.CspKeyContainerInfo.UniqueKeyContainerName)"
            }
            & icacls $keyFile /grant '*S-1-5-20:R' | Out-Null
            $ts = Get-CimInstance -Namespace root\cimv2\TerminalServices -ClassName Win32_TSGeneralSetting -Filter "TerminalName='RDP-tcp'"
            Set-CimInstance -InputObject $ts -Property @{ SSLCertificateSHA1Hash = $cert.Thumbprint } | Out-Null
        }
    }
    finally { Remove-PSSession $session }
}

# ---------------------------------------------------------------- SSH on SRV01
$srv01 = $LabVms | Where-Object Computer -eq 'SRV01'
Write-LabStep 'Enabling OpenSSH Server on SRV01 (domain accounts can sign in)'
Invoke-Command -VMName $srv01.Name -Credential $domainAdmin -ScriptBlock {
    if (-not (Get-Service sshd -ErrorAction SilentlyContinue)) {
        Add-WindowsCapability -Online -Name OpenSSH.Server~~~~0.0.1.0 | Out-Null
    }
    Set-Service sshd -StartupType Automatic
    Start-Service sshd
    if (-not (Get-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -ErrorAction SilentlyContinue)) {
        New-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -DisplayName 'OpenSSH Server (sshd)' -Enabled True `
            -Direction Inbound -Protocol TCP -Action Allow -LocalPort 22 | Out-Null
    }
    # Windows creates the rule for the Private profile only; after the domain join the network
    # is "DomainAuthenticated", so port 22 would stay blocked.
    Set-NetFirewallRule -Name 'OpenSSH-Server-In-TCP' -Profile Any -Enabled True
}

# ---------------------------------------------------------------- done
Write-LabStep 'Shutting the lab down (it uses no CPU or RAM until lab\start-lab.ps1)'
foreach ($vm in $LabVms | Sort-Object Role -Descending) { Stop-VM -Name $vm.Name -Force }

Write-Host ''
Write-Host 'Lab ready.' -ForegroundColor Green
Write-Host "  Accounts and passwords: $LabSecretsFile"
Write-Host "  Domain: $LabDomain ($LabNetbios). RDP: dc01/srv01/srv02.$LabDomain. SSH: srv01.$($LabDomain):22, localhost:2222 (WSL)."
Write-Host '  Sign out and back in once so start-lab.ps1 / stop-lab.ps1 work without admin.'
}
finally { Stop-Transcript | Out-Null }
