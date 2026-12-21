<#
.PARAMETER RotateCa
  Accept a changed lab-ca.cer and re-pin it. Only after deliberately replacing the lab CA.

.SYNOPSIS
  Non-admin preparation for the RDP Hero lab: random lab passwords, the
  name-constrained lab CA and server certificates (OpenSSL in WSL), the
  Passbolt .env file and the WSL SSH target. Idempotent.
#>
[CmdletBinding()]
param([switch]$RotateCa)
. (Join-Path $PSScriptRoot 'lab-common.ps1')
$null = Assert-LabRoot -Create # new/empty folder, or an existing marked lab folder
Assert-LabOwner -Claim

foreach ($dir in $LabRoot, $LabCertDir, (Join-Path $LabRoot 'passbolt'), $LabLogDir, (Join-Path $LabRoot 'iso')) {
    New-Item -ItemType Directory -Force $dir | Out-Null
}
# Marks the folder as the lab's, so remove-lab.ps1 never deletes anything else.
Set-Content -LiteralPath (Join-Path $LabRoot $LabMarker) -Value 'RDP Hero home lab. Deleted by lab\remove-lab.ps1.'
# Keys and passwords: restrict before anything is written into these folders.
Protect-LabPath $LabCertDir
Protect-LabPath (Join-Path $LabRoot 'passbolt')

# --- passwords (lab only, never used anywhere real) -------------------------
if (-not (Test-Path $LabSecretsFile)) {
    Write-LabStep 'Generating lab passwords'
    [ordered]@{
        Note          = 'RDP Hero home lab only. Throwaway accounts; do not reuse.'
        LocalAdmin    = New-LabPassword
        LabUser       = New-LabPassword
        LabAdmin      = New-LabPassword
        WslSshUser    = New-LabPassword
        PassboltDb    = New-LabPassword 24
        PfxPassword   = New-LabPassword 24
    } | ConvertTo-Json | Set-Content -Path $LabSecretsFile -Encoding UTF8
}
Protect-LabPath $LabSecretsFile
$secrets = Get-LabSecrets

# --- certificates -------------------------------------------------------------
Write-LabStep 'Creating lab CA and certificates (OpenSSL in WSL)'
$script = (& wsl.exe -d $LabWslDistro -e wslpath -a ($PSScriptRoot + '\make-lab-certs.sh')).Trim()
$out = (& wsl.exe -d $LabWslDistro -e wslpath -a $LabCertDir).Trim()
$env:LAB_PFX_PASS = $secrets.PfxPassword
# Never fetched: setup-lab.ps1 installs the CRL into the Windows CA store, which the
# revocation check reads first. (Windows refuses file:// CRL locations.)
$env:LAB_CRL_URL = 'http://crl.lab.local/lab-ca.crl'
$env:WSLENV = 'LAB_PFX_PASS/u:LAB_CRL_URL/u'
try {
    & wsl.exe -d $LabWslDistro -e bash $script $out
    if ($LASTEXITCODE -ne 0) { throw 'Certificate creation failed.' }
}
finally {
    Remove-Item Env:\LAB_PFX_PASS -ErrorAction SilentlyContinue
    Remove-Item Env:\LAB_CRL_URL -ErrorAction SilentlyContinue
    Remove-Item Env:\WSLENV -ErrorAction SilentlyContinue
}

# Pin the CA: setup-lab.ps1 (elevated) only trusts this exact certificate.
$caFile = Join-Path $LabCertDir 'lab-ca.cer'
$caSha256 = (Get-FileHash -LiteralPath $caFile -Algorithm SHA256).Hash
$json = Get-Content $LabSecretsFile -Raw | ConvertFrom-Json
$pinned = if ($json.PSObject.Properties.Name -contains 'LabCaFileSha256') { $json.LabCaFileSha256 } else { $null }
if ($pinned -and $pinned -ne $caSha256 -and -not $RotateCa) {
    throw "lab-ca.cer changed since it was pinned ($pinned). If you replaced the lab CA on purpose, run again with -RotateCa."
}
if ($pinned -ne $caSha256) {
    $json | Add-Member -NotePropertyName LabCaFileSha256 -NotePropertyValue $caSha256 -Force
    $json | ConvertTo-Json | Set-Content -Path $LabSecretsFile -Encoding UTF8
}

# --- Passbolt compose settings --------------------------------------------------
$envFile = Join-Path $LabRoot 'passbolt\.env'
if (-not (Test-Path $envFile)) {
    @(
        "PASSBOLT_DB_PASSWORD=$($secrets.PassboltDb)"
        "LAB_CERT_DIR=$($LabCertDir -replace '\\', '/')"
    ) | Set-Content -Path $envFile -Encoding ASCII
    Protect-LabPath $envFile
}

# --- WSL SSH target -------------------------------------------------------------
Write-LabStep "Installing the SSH test target in WSL ($LabWslDistro, port 2222, not started)"
$sshScript = (& wsl.exe -d $LabWslDistro -e wslpath -a ($PSScriptRoot + '\wsl-ssh.sh')).Trim()
$env:LAB_SSH_PASS = $secrets.WslSshUser
$env:WSLENV = 'LAB_SSH_PASS/u'
try {
    & wsl.exe -d $LabWslDistro -u root -e bash $sshScript install
    if ($LASTEXITCODE -ne 0) { throw 'WSL SSH setup failed.' }
}
finally {
    Remove-Item Env:\LAB_SSH_PASS -ErrorAction SilentlyContinue
    Remove-Item Env:\WSLENV -ErrorAction SilentlyContinue
}

Write-LabStep 'Preparation done. Next: run lab\setup-lab.ps1 from an elevated PowerShell.'
