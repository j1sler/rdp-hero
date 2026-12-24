# Testing and contributing

RDP Hero has mostly been tested in **one** lab: Windows Server 2025, one Linux machine and a simulated Passbolt. The most
useful thing you can contribute is a test on your own setup. You don't need to write code, and "it did not work" is as
valuable as "it worked".

| You have | You can | Time |
|---|---|---|
| Just a Windows PC | [Test 1](#test-1-import-a-list-and-look-for-passwords): import a made-up list and check that no password is saved | 5 minutes |
| A test server or VM | [Test 2](#test-2-connect-to-a-test-machine): connect, lock, reconnect | 15 minutes |
| Passbolt, a serial device, a domain | [Test 3](#test-3-what-nobody-has-tested-yet): what nobody has tested yet | varies |
| An idea or a bug | [Suggest a feature](https://github.com/j1sler/rdp-hero/issues/new?template=feature_request.yml) or [report a bug](https://github.com/j1sler/rdp-hero/issues/new?template=bug_report.yml) | 5 minutes |
| C# experience | [Change code or docs](#changing-code-or-docs) | up to you |

## Before you start

- **Use test accounts and systems you may access.** RDP Hero is an early prototype. Don't test with production passwords.
- You need Windows 10 1809 or newer (x64). Download RDP Hero only from
  [Releases](https://github.com/j1sler/rdp-hero/releases) and compare the file with `SHA256SUMS.txt`.
- The files are not signed, so Windows may warn you. Keep your antivirus on.
- The portable version also keeps its settings in `%APPDATA%\RdpHero`. If you already use RDP Hero, export your connections
  first (**Settings → Export**).

## Test 1: import a list and look for passwords

The list is made up: the servers don't exist, and its passwords all start with `FAKE-PASSWORD`. RDP Hero must never write
one of them to disk.

1. Save [sample-connections.xml](https://raw.githubusercontent.com/j1sler/rdp-hero/main/samples/sample-connections.xml)
   (right-click, *Save link as*).
2. Start RDP Hero, press **+**, then **Import…** and **Choose file…**. The preview should list 5 connections in folders and say
   that 1 VNC connection was left out.
3. Import it. Look through the folders: do names, servers and ports match the file?
4. Close RDP Hero and run this in PowerShell. It should print **nothing**:
   ```powershell
   Get-ChildItem "$env:APPDATA\RdpHero" -Recurse -File | Select-String "FAKE-PASSWORD" -List | Select-Object Path
   ```
   If it prints a file, please report it privately, as described under [Security problems](#security-problems).
5. To clean up, delete the folder **Imported from mRemoteNG** in RDP Hero.

Even better: try a copy of a real list from mRemoteNG, Remote Desktop Connection Manager, MobaXterm or PuTTY. Tell us what was
missing or wrong, but don't post the list itself.

## Test 2: connect to a test machine

1. **Sign in** over RDP or SSH with a test account. For SSH, also try a private key file with a passphrase.
2. **Lock:** press **Lock**, or lock Windows. The open session should stay. A new connection should ask for the password again.
3. **Reconnect:** cut the network of the test machine for a minute, then bring it back. Without a lock in between, the session
   should come back by itself if RDP Hero still has the password. After a lock it must **not**: it should only say that the
   server answers again.
4. **Production:** mark the folder as Production (right-click, **Edit**). The session should get a red frame, and closing the
   tab should ask first.
5. **Display:** full screen, a second monitor, a scaled display. Is the picture sharp, and does everything come back afterwards?

## Test 3: what nobody has tested yet

- **Passbolt 5 with shared entries**, encrypted with the organisation's key. So far only tested against a simulated server.
- **Passbolt 4 or 5** in general: setup, unlocking, finding the right entry for a server.
- **Serial devices:** switches, routers, boards, with different speeds and flow control.
- **Remote Credential Guard and Restricted Admin** in a domain.
- **Certificates from a company CA** for Remote Desktop.
- **Older servers:** Windows Server 2012 R2 to 2022.

## Report your result

**[Fill in the test form](https://github.com/j1sler/rdp-hero/issues/new?template=test_report.yml).** It asks for your version,
what you tested and what happened. You need a GitHub account.

### Keep private things private

Issues are public. Before you post:

- **Never post** passwords, private keys, Passbolt exports or your `config.json`.
- **Replace** real server names, usernames and addresses, for example with `srv01.example` and `alice`. Check screenshots too.
- Logs in `%APPDATA%\RdpHero\logs` leave out hostnames and usernames. Still read them before you attach one.

### Security problems

Anything that could expose a password, a key or a session does not belong in a public issue.
**[Report it privately](https://github.com/j1sler/rdp-hero/security/advisories/new)**; [SECURITY.md](SECURITY.md) explains what
to include.

## Changing code or docs

Fixes, tests and clearer documentation are always welcome. For a new feature or a larger change, please open an issue first,
so you don't put work into something that doesn't fit. Issues marked
[good first issue](https://github.com/j1sler/rdp-hero/labels/good%20first%20issue) or
[help wanted](https://github.com/j1sler/rdp-hero/labels/help%20wanted) are a good place to start. Translations need some
groundwork first, because the texts are still part of the code; open an issue if you want to help with that.

### Set up

You need Windows and the [.NET 10 SDK](https://dotnet.microsoft.com/download). Fork the repository, then:

```powershell
git clone https://github.com/<your-name>/rdp-hero.git
cd rdp-hero
dotnet build RdpHero.slnx -c Release
dotnet test RdpHero.slnx -c Release
.\src\RdpHero\bin\Release\net10.0-windows\RdpHero.exe
```

The tests open windows for a few seconds, so run them while you are signed in to a desktop. Tests that need a lab are skipped.
You don't need a lab; [lab/README.md](lab/README.md) describes how to build one if you want to.

RDP Hero starts itself a second time and closes itself to debuggers and tools like `dotnet-dump`. Start it from the debugger (F5) to
debug it: then it does neither.

[docs/PROGRESS.md](docs/PROGRESS.md) explains how the code is organised, why things are the way they are, and which traps we
already fell into.

### Rules that don't change

They are what makes RDP Hero worth using. The full list is in the
[hard security rules](docs/PROGRESS.md#hard-security-rules-non-negotiable).

- No password, passphrase or key is ever written to disk or to a log. `NoStoredSecretsTests` checks this. If it fails because
  you added a saved setting, add that setting to its list only when it can't hold a secret.
- A stored sign-in never goes to another server without a question.
- Nothing signs in by itself after RDP Hero locked.
- New dependencies for encryption or credentials need agreement in an issue first.
- No personal data, real server names or local paths in code, tests or docs. Use `alice`, `CORP` or `srv01.corp.local`.

### Pull requests

1. Create a branch from `main` and keep to one topic.
2. Add or update a test for behaviour you change.
3. Run the build and the tests.
4. In the pull request, say what you tested by hand and what you could not test.

GitHub builds every pull request and runs the tests that work without a desktop. It leaves out the tests with WebView2, the
Remote Desktop control and the terminal in a protected process, so run all of them yourself. Changes to sign-in, locking or Passbolt get
a closer review and can take longer.

By contributing, you agree that your work is published under the [MIT license](LICENSE).
