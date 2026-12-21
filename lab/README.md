# RDP Hero home test lab

A small, disposable copy of a company environment on one Windows PC, for testing RDP Hero against a real
domain, Passbolt and SSH. It is switched off unless you start it. Shut-down VMs and stopped containers use only
disk space (about 40 GB).

The lab lives in `D:\RdpHeroLab` by default. Set the `RDPHERO_LAB` environment variable to a full path
(for example `E:\RdpHeroLab`) to put it elsewhere; the paths below then change accordingly. A PC can hold one lab at a time.

> **Lab only.** These scripts create Domain Admin accounts, trust a lab root CA on your PC and start a
> password-login SSH server in WSL (loopback only, `localhost:2222`). Use them on a machine you control, on a
> trusted network, and run `remove-lab.ps1` when you no longer need the lab. Never reuse lab passwords.

| Part | Where | Accounts |
|---|---|---|
| Domain `lab.local` (NetBIOS `LAB`) | Hyper-V, internal switch `RdpHeroLab`, 10.77.0.0/24 | `LAB\labuser` (RDP user on SRV01/SRV02), `LAB\labadmin` (Domain Admin), `LAB\Administrator` |
| `dc01.lab.local` 10.77.0.10 | Windows Server 2025 Standard eval (180 days), domain controller + DNS | admins only |
| `srv01.lab.local` 10.77.0.21 | Member server, RDP + OpenSSH Server (port 22) | `LAB\labuser`, `LAB\labadmin`, local `Administrator` |
| `srv02.lab.local` 10.77.0.22 | Member server, RDP | same as SRV01 |
| Passbolt CE 5.18 | Docker Desktop, `https://passbolt.lab.local:8443` | `admin@lab.local` (you create the key in the browser) |
| Linux SSH | WSL `Ubuntu-24.04`, `localhost:2222` | `labssh` |

Passwords are random and live in `D:\RdpHeroLab\lab-secrets.json`, readable only by you, SYSTEM and Administrators. They are throwaway lab
accounts; do not reuse them anywhere.

| Field in `lab-secrets.json` | Account |
|---|---|
| `LocalAdmin` | built-in `Administrator` on every server (`SRV01\Administrator`, ...); after promotion also `LAB\Administrator` |
| `LabUser` | `LAB\labuser` |
| `LabAdmin` | `LAB\labadmin` |
| `WslSshUser` | `labssh` on `localhost:2222` |

RDP certificates come from a lab CA that `setup-lab.ps1` trusts on this PC. The CA is **name-constrained** to `lab.local`,
10.77.0.0/24 and 127.0.0.1, so it cannot vouch for any other site. Always connect by **FQDN** (`srv01.lab.local`) or IP; short
names like `srv01` are not on the certificates and RDP Hero will refuse them, as it should.

## One-time setup

1. `lab\prepare-lab.ps1` (no admin, already done): creates the passwords, certificates and the WSL SSH user.
2. Wait for the ISO download to finish: `D:\RdpHeroLab\iso\WindowsServer2025-Eval-26100.1742-en-us.iso` (6,014,152,704 bytes).
3. Open **PowerShell as administrator** and run:
   ```powershell
   cd <path to your rdp-hero checkout>
   powershell -ExecutionPolicy Bypass -File .\lab\setup-lab.ps1
   ```
   It takes 45 to 60 minutes and needs no input. Re-running it is safe: finished steps are skipped. The log is in `D:\RdpHeroLab\logs`.
   It leaves every VM shut down.
   If a VM ends up broken, `setup-lab.ps1 -Rebuild SRV01` (or `SRV02`) rebuilds it from the base disk.
   `-Rebuild DC01` rebuilds all three VMs, because the member servers belong to DC01's domain.
4. Sign out of Windows and back in once. After that, `start-lab.ps1` / `stop-lab.ps1` work without admin (setup adds you to
   *Hyper-V Administrators*).

## Each test session

```powershell
cd <path to your rdp-hero checkout>
.\lab\start-lab.ps1                         # everything
.\lab\start-lab.ps1 -Only Vms -Vm SRV01     # just DC01 + SRV01 (DC01 always comes along)
.\lab\start-lab.ps1 -Only Passbolt, Ssh
# ... test ...
.\lab\stop-lab.ps1                          # shuts everything down; -Save keeps VM state for a faster restart
```

Run the app from the build output (`dotnet build RdpHero.slnx -c Release`, then
`src\RdpHero\bin\Release\net10.0-windows\RdpHero.exe`) or install the build from `installer\build-installer.ps1`.

## First Passbolt session

1. `start-lab.ps1 -Only Passbolt` prints a one-time setup link, which is also saved in `D:\RdpHeroLab\passbolt\admin-registered.txt`.
   Open it in Edge or Chrome, install the Passbolt extension, and choose a passphrase.
2. Create entries to test matching (passwords from `lab-secrets.json`):
   - `srv01.lab.local`, username `labadmin`, URI `rdp://srv01.lab.local`
   - `SRV02 local admin`, username `SRV02\Administrator` (password `LocalAdmin`), URI `srv02.lab.local`
   - `web01` twice (two different usernames) to test the "several matches" picker
   - `wsl ssh`, username `labssh`, URI `ssh://localhost:2222`
3. Download your private key: **Profile → Keys inspector → Private key**. Your user ID is in the profile page URL.
4. In RDP Hero: **Unlock Passbolt**. Use server `https://passbolt.lab.local:8443`, your user ID and the key file, then compare the fingerprint
   with the one Passbolt shows.

## Test checklist

Sign-in
- [ ] New RDP connection `srv01.lab.local` with **Automatic** and no accounts: it asks; `LAB\labuser` works.
- [ ] **Accounts…** → add `labuser`, domain `LAB`, make it the default. Connect SRV01 and SRV02: one password prompt in total.
- [ ] **Lock**, then connect again: it asks again. Idle auto-lock does the same.
- [ ] Wrong password: status says it could not sign in, and the next Connect asks again.
- [ ] **Ask every time** and **Passbolt entry (fixed ID)** modes.
- [ ] Passbolt **Automatic**: SRV01 uses the `srv01.lab.local` entry without asking. `web01` (add a hosts line or connect by
  IP with that name) shows the picker once per unlocked session. **Find in Passbolt…** lists matches and can pin one.
- [ ] Note the "entries use shared encrypted metadata" count. If it is above 0, your Passbolt encrypts names with the
  organisation key, and RDP Hero's matching needs that support before it goes to work.

Display
- [ ] **Full screen**: covers the monitor and taskbar, remote resolution matches, and the Windows key goes to the server.
- [ ] Pointer to the top edge shows the bar; **Exit full screen** and **Disconnect** work; **Ctrl+Alt+Break** toggles.
- [ ] Resize the RDP Hero window: after a moment the remote desktop resolution follows (no blur).
- [ ] Close the tab while in full screen: no crash, the session ends.

SSH
- [ ] `srv01.lab.local:22` with no Passbolt ID: prompt, `labuser@lab.local` or `lab\labuser`; host key prompt on first use.
- [ ] `localhost:2222` as `labssh`; with Passbolt unlocked it uses the `wsl ssh` entry automatically.

Not testable here: Remote Credential Guard and Restricted Admin need this PC in the domain (Kerberos).

## Remove the lab

From an elevated PowerShell: `.\lab\remove-lab.ps1` (add `-KeepFiles` to keep the ISO, certificates and passwords). It deletes
the VMs, switch, NAT, hosts lines, CA trust and CRLs, Passbolt containers and data, the WSL `labssh` user, and your
*Hyper-V Administrators* membership.
