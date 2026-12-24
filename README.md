# RDP Hero

**Your connections are saved. Your passwords aren't.**

A tabbed connection manager for **RDP, SSH and serial** on Windows. It asks for the password when you connect, or fetches it
from your [Passbolt](https://www.passbolt.com/), and never writes it to disk. Free and open source (MIT).

**[Download the latest version](https://github.com/j1sler/rdp-hero/releases)** · [Quick start](#quick-start) ·
[Help out](#help-out) · [Security](SECURITY.md)

> **Early prototype (0.3.3): please use test systems and test accounts only.** Read the [disclaimer](#disclaimer) and the
> [known limits](SECURITY.md#known-limits-of-the-prototype) first.

![Demo: a session on a production server, importing a list from mRemoteNG, signing in, an SSH tab, coming back after a network drop, and locking](docs/images/demo.gif)

<sub>Recorded with version 0.3.1 in our test lab. Waiting times are cut.</sub>

## Quick start

1. Get the installer or the portable zip from [Releases](https://github.com/j1sler/rdp-hero/releases). The files are not signed
   yet, so Windows may warn you; compare them with `SHA256SUMS.txt`.
2. Press **+** and add a connection, or **Import…** a list from mRemoteNG, Remote Desktop Connection Manager, MobaXterm or
   PuTTY. No list at hand? Try [this made-up one](samples/sample-connections.xml).
3. Double-click a connection and sign in. Or type `srv01` or `ssh alice@srv01` into the search box to connect without saving.
4. Press **Lock** when you leave. RDP Hero clears its credential buffers and asks again next time; open sessions stay.

![RDP Hero with a production server in a red frame, favourites and the connection tree](docs/images/screenshot.png)

| Settings | Import assistant |
|---|---|
| ![Settings page with security and Passbolt options](docs/images/settings.png) | ![Import assistant with a preview of an mRemoteNG list](docs/images/import.png) |

## What is saved, and what is not

![Saved: server names, usernames, folders, key file paths and Passbolt ids. Never saved: passwords, passphrases, copies of SSH keys. Exception: the encrypted Passbolt private key](docs/images/what-is-saved.png)

[SECURITY.md](SECURITY.md) describes the design in detail, including its limits.

## Features

- **Tabs for every protocol**: embedded Windows Remote Desktop (RDP), SSH and serial terminals in one window.
- **Connection tree** with folders, drag and drop, duplicate, favourites and quick search (**Ctrl+K**). Folders pass on
  sign-in, port and sharing settings to the connections in them.
- **Quick connect**: type `srv01` or `ssh alice@srv01` into the search box to connect without saving.
- **Environments**: production folders get a red frame, extra questions before closing or pasting, and no shared drives.
- **Reconnect** after a network drop, or once a restarting server is back. Never after RDP Hero locked.
- **RDP**: NLA/CredSSP, strict server authentication ([one limit](SECURITY.md#known-limits-of-the-prototype)), Remote Credential Guard and Restricted Admin, dynamic
  resolution, mixed-DPI full screen, and detaching a live session into its own window.
- **SSH and Serial**: xterm.js terminal in WebView2, strict SSH host-key checking, sign-in with a password
  or a private key file, COM port settings.
- **Passbolt**: native API client (GPG/JWT login, server key pinning). Credentials are fetched per connection
  and matched to hosts automatically. Saved accounts store a username, domain, label and
  optional Passbolt id, never a password.
- **Auto-lock**: idle timeout, Windows lock and exit lock the vault and clear RDP Hero's own secret buffers
  (see [SECURITY.md](SECURITY.md) for the limits). Passbolt can lock sooner: after 1 or 5 minutes
  without use, or after each connection.
- **Harder to spy on**: RDP Hero refuses programs without administrator rights direct access to its memory. That stops simple
  password stealers, [not every kind of malware](SECURITY.md#malware-under-your-own-account).
- **Import and export**: brings over connections from mRemoteNG, Remote Desktop Connection Manager, MobaXterm, PuTTY and
  `.rdp` files, and exports your list as a backup or for another PC. Passwords are never included.
- **RDP clipboard sharing is off by default**; turn it on per connection.
- **Settings** (gear button or **Ctrl+,**): auto-lock, defaults for new RDP connections, terminal font and clipboard
  behaviour, trusted SSH servers and the Passbolt setup.

## Requirements

- Windows 10 1809 or newer (x64); developed on Windows 11.
- [Microsoft Edge WebView2 Runtime](https://developer.microsoft.com/microsoft-edge/webview2/) for SSH and
  Serial terminals (already installed on current Windows 11). RDP works without it.
- Optional: a Passbolt server (v4 or v5) for stored credentials. Best with
  [an account of its own](docs/passbolt-account.md) that only sees your server entries.

## Install

Download from the [Releases](https://github.com/j1sler/rdp-hero/releases) page:

- `RdpHero-Setup-<version>.exe`: installer. Installs per user by default, no admin rights needed.
- `RdpHero-Portable-<version>.zip`: extract anywhere and run `RdpHero.exe`.

**For yourself or for all users?** Setup asks. The normal choice, just for you, installs to `%LOCALAPPDATA%\Programs\RDP Hero`, and the
portable zip runs from wherever you put it. Any program that runs as you can change files there, so malware could replace
RDP Hero. **For all users** needs an administrator and installs to `C:\Program Files\RDP Hero`, where changing the files needs
administrator rights again. Keep that folder; another one may not be protected. It does not help if you work as an administrator all the time.

Close RDP Hero before you update it. Setup reminds you, but only about copies in your own Windows session. When you update it
for all users, everyone else who is signed in has to close it too.

Both are self-contained, so no .NET runtime is needed. The builds are **not code-signed yet**, so Windows
SmartScreen may warn you the first time. Settings live in `%APPDATA%\RdpHero` and stay there if you uninstall.

## Build from source

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download).

```powershell
git clone https://github.com/j1sler/rdp-hero.git
cd rdp-hero
dotnet build RdpHero.slnx -c Release
dotnet test RdpHero.slnx -c Release      # needs an interactive desktop session for the WPF/WebView2 tests
.\src\RdpHero\bin\Release\net10.0-windows\RdpHero.exe
```

To build the installer and portable zip yourself, install [Inno Setup 6](https://jrsoftware.org/isinfo.php)
and run:

```powershell
.\installer\build-installer.ps1           # output goes to .\artifacts\
```

It runs all tests first, so it needs a desktop session too; `-SkipTests` leaves them out. `SHA256SUMS.txt` with the checksums of both files
ends up in `artifacts` as well.

## Project layout

| Path | Contents |
|---|---|
| `src/RdpHero` | WPF application (views, view models, RDP/SSH/Serial sessions, Passbolt client) |
| `tests/RdpHero.Tests` | xUnit tests |
| `samples` | Made-up connection list for trying the import |
| `installer` | Inno Setup script and build script |
| `lab` | Optional scripts that build a local Hyper-V/Docker test lab (domain, Passbolt, SSH). See [lab/README.md](lab/README.md). |
| `docs/PROGRESS.md` | Design decisions, security rules and progress notes |

## Security

The security rules the code follows are listed in
[docs/PROGRESS.md](docs/PROGRESS.md#hard-security-rules-non-negotiable). To report a vulnerability, see
[SECURITY.md](SECURITY.md). Please do not open public issues for security problems.

## Help out

RDP Hero needs people who try it on something other than our lab. You don't have to write code:

- **[Test it in 5 minutes](CONTRIBUTING.md#test-1-import-a-list-and-look-for-passwords)** with a made-up connection list, no server
  needed, and check for yourself that no password is saved.
- **[Test it on your own setup](CONTRIBUTING.md#test-2-connect-to-a-test-machine)** and
  [send the result](https://github.com/j1sler/rdp-hero/issues/new?template=test_report.yml). Real Passbolt servers, serial devices
  and older Windows servers are what we need most.
- **[Report a bug](https://github.com/j1sler/rdp-hero/issues/new?template=bug_report.yml)** or
  **[suggest a feature](https://github.com/j1sler/rdp-hero/issues/new?template=feature_request.yml)**.
- **[Change code or docs](CONTRIBUTING.md#changing-code-or-docs)**. The guide covers the setup and the rules that don't change.

[docs/community-goals.md](docs/community-goals.md) says what the project aims for.

## Disclaimer

RDP Hero is free, open-source software provided **"as is", without warranty of any kind**, as stated in the
[MIT License](LICENSE). It is an early prototype that handles remote-access credentials. You use it at your own
risk. The authors and contributors are not liable for any damage, data loss, security incident or other
consequence of using it.

- Test it in a lab or with test accounts before using it with production systems or credentials.
- Follow your organisation's security policies and get approval before using it on systems you do not own.
- Only connect to systems you are authorised to access.

RDP Hero is an independent project. It is not affiliated with, endorsed by or sponsored by Microsoft,
Passbolt SA or the mRemoteNG project. All product names and trademarks belong to their owners.

## License

[MIT](LICENSE). Third-party components and their licenses are listed in
[THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
