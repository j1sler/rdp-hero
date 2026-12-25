# RDP Hero — Progress & Decisions

Living document. Updated at the end of every work session.

## What this is

A modern, tabbed connection manager for **RDP / SSH / Serial** replacing mRemoteNG.
The Windows prototype uses .NET 10, WPF-UI and a dark glass-inspired layout.

## Try it

1. Open `prototype\RdpHero.exe` on Windows 11 with the .NET 10 Desktop Runtime and WebView2. Keep the executable alongside its assets, runtimes and libraries.
2. Click **Try the terminal offline**, then type `help`, `date`, `echo hello` or `clear`. This local preview uses the same xterm.js control as SSH and Serial. It cannot execute OS commands.
3. Close the preview. Choose a protocol or use **+** in the sidebar. Save a profile, then double-click its tree entry. Right-click for edit, duplicate or delete. Drag an entry onto a folder to move it.
4. **Ctrl+K** searches by name, address or port. Enter opens the first result. **Ctrl+Tab** and **Ctrl+Shift+Tab** cycle tabs. **Ctrl+W** closes the current tab when the WPF shell has focus.

### Passbolt and SSH

- Select **Unlock Passbolt**. Provide the HTTPS base URL, account UUID and ASCII-armored private key export. Keep the original export secure. Import protects a local copy with Windows CurrentUser DPAPI.
- Check the displayed OpenPGP fingerprint against a trusted copy before accepting it. The app computes the primary key fingerprint, validates subkey bindings and compares any existing pin. It commits the pin after verifying the signed response, nonce, domain and version.
- Login uses a signed and encrypted JWT challenge. Each connection fetches and decrypts a new secret. A 401 triggers one refresh and retry. The prototype supports JSON password resources with a username in the secret, plain metadata, or personal encrypted metadata. Metadata encrypted with the organisation's shared key works too (`/metadata/keys.json`; the keys stay in memory until the lock). Legacy plain-text secrets need further work. RDP also accepts an explicit username override.
- SSH uses a fixed Passbolt UUID when one is set. Without one, it uses the Passbolt entry that matches the host, or it asks for a username and password. Compare the SSH host key separately on first connection. Changed fingerprints and unreadable stores block the connection.

### Sign-in for RDP

- Each RDP connection has a **Sign in as** setting:
  - **Automatic** (the default): uses the Passbolt entry whose URL or name matches the host or connection name. Otherwise it uses the default saved account, after asking once per server, or it asks for credentials.
  - **Saved account**
  - **Passbolt entry** with a fixed ID
  - **Ask every time**
  - **Current Windows user** with Remote Credential Guard or Restricted Admin
- Saved accounts (sidebar person icon, or **Accounts…** in the editor) store a username, domain, label and optional Passbolt ID, never a password. Without a Passbolt ID, the password is asked once and kept in memory until the app locks: idle, Windows lock, the Lock button or exit. A failed sign-in before login completes forgets it.
- Matching scores a URL host match first, then an exact name, the short name against an FQDN, the connection name and a name token. One best match is used directly. A tie asks once per unlocked session. **Find in Passbolt…** in the editor previews the matches and can pin one as a fixed ID.
- **New connections** suggest servers from Passbolt (`ServerSuggestions`). The suggestions are entries with an `rdp://` or `ssh://` URL, a bare host URL, or a host-like name. Web URLs, other protocols and hosts already in the tree are skipped. Name and Host narrow the list as you type. Clicking a suggestion fills in name, host and port. If the URL is for this service, it sets Automatic sign-in; otherwise it pins the entry ID. A locked vault shows an unlock link and does not open a passphrase prompt by itself. Listing reads metadata only and never fetches a secret.
- A domain-less username from Passbolt would make Windows send the domain of the local account (`MicrosoftAccount\user` on a Microsoft-account PC). The server then rejects it with code 2055. `DOMAIN\user` usernames are therefore split for RDP. Automatic sign-in also has a "Domain for Passbolt usernames without one" field.
- Passbolt v4 plain metadata and v5 personal-key metadata can be searched. So can v5 entries encrypted with the organisation's shared metadata key. Entries that cannot be decrypted are counted.
- The idle interval is in **Settings** (gear button or Ctrl+,). Locking cancels vault requests and releases key and token references. Windows session lock, remote disconnect and exit also lock the vault. Authenticated protocol sessions stay open on vault lock. Close their tabs to disconnect.

### RDP and Serial

- Double-click an RDP profile to start the embedded Windows control. Remote Credential Guard and Restricted Admin use the current Windows identity. The control requests CredSSP and strict server authentication. Use a hostname covered by a trusted server certificate.
- The initial desktop uses the pane's physical pixel size and the monitor's scale factor. After login, resizing the pane asks the server for a new resolution (Server 2012 R2 / Windows 8.1 and newer). Older servers fall back to smart sizing.
- **Detach** moves a live session into its own movable window, `RdpDetachedWindow`. It opens maximized on another monitor if there is one. Closing it or clicking **Dock** returns the session to its tab, so closing never disconnects. Its own **Full screen** uses that window's monitor. The tab shows "Shown in a separate window" with **Bring back**. The WindowsFormsHost is moved, never recreated. `ScreenPlacement` positions windows in physical pixels, so mixed-DPI monitors work.
- **Full screen** is drawn by RDP Hero (`ContainerHandledFullScreen`). The live control moves into a borderless window covering the main window's monitor, and the session is resized to it. Touch the top edge for the bar (Exit full screen, Disconnect), or press Ctrl+Alt+Break. The Windows key and Alt+Tab go to the server while it is full screen. **All monitors** still uses the control's own full-screen window. If a live connection fails, record the exact message or disconnect code and behavior before changing settings.
- Serial accepts detected ports or a typed COM name. Select framing, baud rate and flow control. Use Disconnect before unplugging and Reconnect after reattaching. Terminal input and output use UTF-8.

### Folder defaults, environments and reconnect

- `FolderDefaults.Resolve` turns a saved connection into the one that is used: inherited values filled in, innermost folder first. Sessions must get their profile from `AppServices.Effective`, never from the saved node. `Inherit...` flags default to false, so older configs behave as before.
- `FolderDefaults.NewlySent` finds servers that would get a stored sign-in they did not get before. Folder edits and moves ask with it.
- `HostEnvironment` is set on folders. `AppServices.EnvironmentOf` takes the stricter one of the folders and of any saved connection to the same host, which also covers quick connections.
- `SessionReconnector` waits for the port and then connects with `quiet: true`. It needs the lock count (`CredentialCache.Generation`) and the effective profile to be the same as when the user connected. Every place that would open a dialog throws `UserNeededException` then. New prompts in the sign-in path must do the same.
- The RDP control's own auto-reconnect stays off. `RdpHost.WasConnectionLost` decides what counts as a network failure. A pulled cable gives code 267, which Microsoft's list does not have.

### Protection against other programs of the user

- `Program.Main` calls `ProcessProtection.HandOver` before WPF, settings or logs. The first process starts the same command line
  again with `DOTNET_EnableDiagnostics=0` and ends. .NET reads that variable before any code of ours runs, and neither its
  documentation nor its source (`CLRConfig`) has a `runtimeconfig.json` setting for it.
- A variable of our own marks the second process, because `DOTNET_EnableDiagnostics=0` may be set on a PC anyway.
- Threads keep the default permissions, so other programs can still open them. Only the default access list of the token would
  change that, and WebView2's processes and everything shared with them would inherit it.
- The second process is created with its access list, because a handle opened earlier would keep its rights. The user and OWNER RIGHTS
  get limited query, synchronize and terminate; SYSTEM and administrators keep everything.
- Never open RDP Hero's own process by id, and do not expect tools to: `Stop-Process`, `taskkill /F` and the Restart Manager ask for more
  than they get. The Restart Manager needs `PROCESS_VM_READ`, so setup looks for the mutex `App.RunningName` (`AppMutex`) instead.
- Windows' crash report hangs in front of a protected process, so it is switched off (`SetErrorMode`). Git Bash switches it off for
  everything it starts: tests of it have to switch it on first.
- `new App()` runs `OnStartup` as soon as its dispatcher runs. Tests need `ResourcesOnly`, otherwise the real window opens with the
  real settings (they did that until 0.3.2).
- `ProcessProtection.Gaps` names the steps that failed. `PassboltBootstrap.EnsureReadyAsync` asks before it unlocks then, so every
  unlock has to go through it. Every question and notice there is followed by `StillWanted`, because most callers pass no token. One unlock runs at a
  time (`_running`); the others wait for its result, unless it began before a lock. A debugger counts as a gap. Tests make steps fail with `ProcessProtection.Fail`.
- Tests start `RdpHero.Tests.exe` as the protected process (`ProtectionTarget`), never the real app with real settings.
- `AppServices.LockPassboltIfDue` locks Passbolt alone. It must not touch `Credentials` or its `Generation`: those mean that RDP Hero
  locked. A sign-in (`BeginSignIn`) or `HoldPassbolt` holds it off; one without Passbolt or waiting for a server
  (`needsPassbolt` says no) does not.

## Hard security rules (non-negotiable)

1. **No secret ever touches disk**: not config, not logs, not crash dumps, not Credential Manager.
2. Credentials live in **Passbolt**. Connections and saved accounts store only ids, usernames and domains.
3. Passbolt private key: DPAPI-protected (CurrentUser scope) on disk; passphrase asked once
   per session, kept in memory only, wiped on lock/exit.
4. **Auto-lock** after configurable idle (default 15 min) wipes all in-memory secrets.
5. Secrets fetched per connection at connect time, then zeroed (`SecretValue.Dispose`). Exception: a password typed for a
   saved account (no Passbolt ID) stays in `CredentialCache` (memory only) until lock, idle or exit.
6. Logs must never contain secrets — `SecretValue.ToString()` is `[redacted]`; there is a
   regression test for this (`SecretAndLogTests`).
7. **Ask the user before adding any crypto or credential dependency.**
8. SSH: strict host-key verification (unknown → prompt with fingerprint; changed → hard block). `known_hosts.json` is reloaded and
   written under a cross-process lock file.
9. RDP: NLA/CredSSP on by default; per-connection Remote Credential Guard + Restricted Admin;
   never write `.rdp` files containing passwords.
10. Passbolt: TLS verification + server-key fingerprint pinning on first use.
11. SSH keys: only the path is saved (`KeyFilePath`), the key is read per sign-in and never copied. `NoStoredSecretsTests` must keep passing; a new saved property has to be added to its list on purpose.

## Stack decisions

| Concern | Choice | Why |
|---|---|---|
| UI framework | WPF + WPF-UI 4.3 (NuGet id `wpf-ui`) | Fluent dark, native Windows, mRemoteNG parity |
| RDP | Microsoft RDP ActiveX `mstscax.dll` (`MsRdpClient`) in `WindowsFormsHost` | FreeRDP forbidden; ActiveX is the mature path |
| SSH | SSH.NET (`Renci.SshNet`) | Pure managed, no external process |
| Terminal | xterm.js 5.5.0 in WebView2 (`src\RdpHero\Assets\xterm\`) | Same UI for SSH + Serial |
| Serial | `System.IO.Ports` | Built-in |
| Passbolt | Native API client (JWT + OpenPGP challenge) with BouncyCastle | No official .NET SDK |
| Config | JSON in `%APPDATA%\RdpHero`, atomic writes, corrupt-safe | Non-secret data only |

## Verification and limits

The Release tests cover sign-in modes, account caching and wiping, Passbolt host matching (plain, personal and shared-key metadata), moving the live RDP control into the full-screen window and back, configuration and tree behavior, SSH trust and closed-port failure, generated OpenPGP keys, real Windows DPAPI, mocked HTTPS responses, key substitution, token rotation, lock cancellation and log scans. STA tests load the installed RDP control and configure each mode without connecting. They also exercise the WPF shell, dialogs, tab commands and actual WebView2 preview. Run the tests in a Windows desktop session where WebView2 can launch its renderer.

SSH sign-in and lock handling were checked against the lab SSH target. A full RDP sign-in was checked against the lab's Windows Server 2025. Live Passbolt and physical serial hardware remain unverified. Multi-monitor layout, remote keyboard capture and DPI behavior need live checks. Use test resources first. Managed strings, third-party library buffers and native controls can keep copies beyond the lifetime of an application-owned buffer. Crash-dump exclusion has not been verified. Avoid production secrets until those requirements have been validated.

## Architecture

```
src\RdpHero\
  Program.cs               Main: protects the process first, then starts the app
  App.xaml(.cs)            composition root: LogService → ConfigService → WpfDialogService → AppServices → MainViewModel → MainWindow
  MainWindow.xaml(.cs)     title bar, toolbar (search + New*), TreeView, splitter, TabControl; geometry persistence; Ctrl+K / Ctrl+Tab handling
  Models\
    ConnectionNodes.cs     ConnectionNode (abstract, polymorphic $type) → FolderNode / RdpConnection / SshConnection / SerialConnection
    AppConfig.cs           Version, PassboltSettings, UiSettings, Connections
    FolderSettings.cs      HostEnvironment, what a folder passes on, KeyFilePath (keeps paths, refuses anything else)
    Settings.cs            RdpDefaults, TerminalSettings (setters limit hand-edited values)
  Services\
    ConfigService.cs       %APPDATA%\RdpHero\config.json, atomic save, corrupt-file backup, injectable dir for tests
    LogService.cs          %APPDATA%\RdpHero\logs\rdphero-yyyyMMdd.log, never throws
    SecretValue.cs         in-memory secret, ToString redacted, Dispose zeroes bytes
    ProcessProtection.cs   restart without .NET diagnostics, access list of the process
    RdpServerCheck.cs      certificate check before an RDP sign-in, and the per-certificate question
    FolderDefaults.cs      inherited settings, environment, which servers would newly get a stored sign-in
    QuickConnect.cs        reads servers typed into the search box; refuses passwords
    SessionReconnector.cs  waits for a server and connects again without ever asking
    Import\                readers for other connection managers, own export format, rules for foreign lists
    AppServices.cs         IDialogService + service container
    NodeCloner.cs          Clone (duplicate) + CopyValues (edit dialog keeps same instance → open tabs stay in sync)
    Ssh\
      SshSession.cs        connect/auth/host-key/shell bridge; ConnectTimeout; Dispose zeroes SecretValue
      SshKeyFile.cs        opens a private key file for one sign-in
      HostKeyStore.cs      %APPDATA%\RdpHero\known_hosts.json; Verify() prompt-unknown/hard-block-changed
  Services\Passbolt\       DPAPI import, OpenPGP, HTTPS client, bootstrap and unlock lifecycle
  Controls\
    RdpHost.cs             mstscax AxHost, WindowsFormsHost in RdpSessionView, COM events for login and disconnect
    TerminalOutputQueue.cs bounded output buffer: holds the reader back briefly, then drops the oldest
    TerminalControl.xaml(.cs)  WebView2 host for xterm; ready task plus input and resize events, Write/Clear
  Assets\xterm\            xterm.js 5.5.0 + addon-fit (global `FitAddon`) + index.html, terminal.js, errors.js (no inline script: CSP); copied to output
  ViewModels\
    TreeNodeViewModel.cs   tree wrapper + ExpansionTracker (collapsed-ids set) + TreeFilter.Build
    TabItemViewModel.cs    one open tab; disposes ISessionView
    SettingsViewModel.cs   settings tab; every change is applied and saved at once
    MainViewModel.cs       all commands: open/close/next/prev tab, new folder/rdp/ssh/serial, edit, rename, delete, duplicate, move (drag&drop, cycle-safe)
  Views\
    ISessionView.cs        Cleanup() contract for session tabs
    SessionViewFactory.cs  connection type → view
    WpfDialogService.cs    dialogs implemented with WPF-UI/MessageBox
    Dialogs\               ConfirmDialog (a lock closes it as No), InputDialog, ConnectionEditDialog (type-specific panels + validation), PassphraseDialog
    SshSessionView         Passbolt-backed terminal, reconnect and host-key approval
    SerialSessionView      COM port read loop and xterm input
    TerminalPreview        local help, echo, date and clear
tests\RdpHero.Tests\       unit tests and Windows integration checks
```

## Gotchas discovered (keep for future sessions)

### WPF-UI 4.3 (`wpf-ui` package, `Wpf.Ui.xml` is the local reference)
- NuGet folder/id is **`wpf-ui`**, not `wpfui`.
- `FluentWindow` has **no `TitleBar` property**. Use `ExtendsContentIntoTitleBar="True"`
  and put `<ui:TitleBar>` as the first content row.
- `SymbolIcon.Symbol` is typed `SymbolRegular` (enum); members like `Folder24`, `Desktop24`,
  `Code24`, `PlugConnected24`, `Info24`, `Search24` exist.
- Context7 queries for wpfui are budget-limited; prefer reading `Wpf.Ui.xml` in the nuget cache.

### WPF / XAML runtime traps (all cost debugging time)
- **Multi-modifier `KeyBinding Modifiers="Control Shift"` and `"Control,Shift"` both throw
  `XamlParseException` (TypeConverterMarkupExtension) at runtime** even though single
  `Modifiers="Control"` works. BAML line numbers in the exception do NOT map to source lines —
  don't trust them for locating the culprit. Workaround used: handle Ctrl+Tab in
  `MainWindow.OnPreviewKeyDown`.
- `TreeView.SelectedItem` is read-only in XAML markup (MC3065) → use `SelectedItemChanged`.
- `ComboBox.Items` has no `AddRange`; `GridLength` exposes `.Value`;
  `UnhandledExceptionEventArgs` uses `.ExceptionObject`.

### System.Text.Json traps
- **Get-only collection properties are NOT populated on deserialize** (silently!).
  `FolderNode.Children` had to become settable for config round-trip to work.
  Regression test: `ConfigServiceTests.SaveLoad_RoundTrip_PreservesTreeAndTypes`.
- Polymorphism via `[JsonPolymorphic]`/`[JsonDerivedType]` on `ConnectionNode` works
  (discriminator `$type`, values `folder`/`rdp`/`ssh`/`serial`).
- The test project's implicit usings do **not** include `System.IO` with `UseWPF=true` —
  add explicit `using System.IO;` in test files.

### SSH.NET 2026.0.1 (confirmed from `Wpf.Ui.xml`-style local XML docs)
- Host-key event is `HostKeyReceived` of type `EventHandler<HostKeyEventArgs>` (NOT
  `HostKeyReceivedEventArgs`); `HostKeyEventArgs` has settable `CanTrust`, `FingerPrintSHA256`,
  `FingerPrintMD5`, `HostKeyName`, `KeyLength`, `Certificate`.
- **Throwing inside `HostKeyReceived` aborts key exchange → `Connect()` throws** — this is the
  hard-block pattern for a rejected/changed host key. `CanTrust = false` alone does not abort.
- `KeyboardInteractiveAuthenticationMethod(username)` + `AuthenticationPrompt` event; prompts have
  `Id`/`Request`/`IsEchoed` and a settable `Response`. We answer password-ish prompts only.
- `CreateShellStream("xterm-256color", cols, rows, 0, 0, 65536)`; `ShellStream.DataReceived`
  (`ShellDataEventArgs.Data` byte[]), `ChangeWindowSize(cols, rows, 0, 0)` for pty resize.

### WebView2 / xterm
- `CoreWebView2` has **no `Dispatcher` property** — marshal via the `WebView2` control's (or the
  UserControl's) `Dispatcher`.
- xterm `addon-fit.js` is UMD: global `FitAddon` with class `FitAddon.FitAddon`, `fit()` and
  `proposeDimensions()` → `{cols, rows}`.
- JS→C#: `window.chrome.webview.postMessage(obj)` → `WebMessageReceived.WebMessageAsJson`;
  C#→JS: `PostWebMessageAsJson` → `message` event. Output travels base64-encoded UTF-8.

### RDP control
- Without NLA (classic RDP security or TLS only) mstscax shows a modal refusal and sends nothing. With NLA it sends
  the NTLM response before it checks the certificate. `RdpServerCheck` therefore probes the certificate first.
- .NET's `dynamic` COM binder caches type information from the first STA thread that uses the control. When that
  thread ends, later use fails with `InvalidComObjectException`. The app has one UI thread; tests share one through
  `WindowsDesktop.OnControlThread`.

### xunit
- `Assert.Equal(expected, actual, "message")` on strings can bind to the
  `IEnumerable<char>` overload and fail to compile — use the 2-arg form and put context in a comment,
  or `Assert.True(a == b, "message")`.

## Build, test and package

Run from the solution directory in PowerShell with the .NET 10 SDK.

```powershell
dotnet build RdpHero.slnx -c Release
dotnet test RdpHero.slnx -c Release
dotnet publish src\RdpHero\RdpHero.csproj -c Release --no-restore -o prototype
```

### Local test lab

`lab\README.md` describes the local test setup:
- a Hyper-V `lab.local` domain with DC01, SRV01 and SRV02
- Passbolt CE in Docker
- a WSL SSH target

Every part is off until `lab\start-lab.ps1` starts it, and `lab\stop-lab.ps1` turns it off again. The lab CA is name-constrained to `lab.local`. Its CRL must sit in the Windows CA store, because schannel and the RDP client do not fetch `file://` CRLs and otherwise fail with "revocation status unknown".

### Installer

```powershell
.\installer\build-installer.ps1            # tests, self-contained win-x64 publish, Inno Setup compile, checksums
.\installer\build-installer.ps1 -SkipTests
```

The command writes `artifacts\installer\RdpHero-Setup-<Version>.exe` and a portable `artifacts\RdpHero-Portable-<Version>.zip`. The zip holds the same self-contained build. Extract it anywhere and run `RdpHero.exe`. The portable build still stores its data in `%APPDATA%\RdpHero`. The version comes from `<Version>` in `RdpHero.csproj`. Building it needs Inno Setup 6. Install it with `winget install JRSoftware.InnoSetup --scope user`.
- Without `-SkipTests` it runs all tests and needs a signed-in desktop session, like `dotnet test` on its own. CI has no desktop and leaves out three groups: `WindowsPrototypeTests`, `RdpEnforcementTests` and `TheTerminalWorksInAProtectedProcess`. A green CI run therefore does not cover them; run all tests on a desktop before a release.
- It also writes `artifacts\SHA256SUMS.txt` with the SHA-256 of the setup and the zip, one `<hash>  <file name>` per line. Upload it with exactly those two files. After publishing, download all three into one folder and compare: `Get-FileHash *.exe, *.zip` must show the same values (upper and lower case do not matter).
- The build is self-contained, so the target PC needs no .NET runtime. It still needs the WebView2 Runtime, which Windows 11 includes. Setup shows a warning if the runtime is missing.
- Setup installs per user to `%LOCALAPPDATA%\Programs\RDP Hero` and needs no admin rights. Admins can choose an all-users install. Silent install: `/VERYSILENT /CURRENTUSER`.
- Uninstall keeps `%APPDATA%\RdpHero`, which holds the config, known_hosts, the DPAPI-protected key and logs.
- The build is unsigned. SmartScreen may warn on first run ("More info" → "Run anyway"), and some company policies block unsigned executables.

The client uses the Windows-registered MsRdpClient10NotSafeForScripting control. Its non-dispatch interface slots come from the installed mstscax.dll type library. The project needs the Windows Forms framework reference alongside WPF. No generated interop assemblies are required.

## Checkpoints

### 2026-12-21: open-source release preparation

- **Status:** Done.
- **Change:** Added the MIT license, README with disclaimer, third-party notices, security policy, contributing guide, changelog, CI and issue/PR templates. Setup and zip ship the license and notices. Removed personal identifiers. RDP clipboard sharing is off by default.
- **Evidence:** An external pre-publish review found no committed secrets.

### 2026-12-21: findings from the pre-publish review

- **Status:** Done.
- **Change:** Consent before a stored credential goes to a changed or unlisted server. A lock stops unfinished SSH sign-ins and closes confirmations. SSH host keys are safe with several instances. Logs carry no hostnames, usernames, ids or paths. Size limits for terminal output, Passbolt responses and OpenPGP data. Content security policy for the terminal page. Lab: SSH on loopback only, VM disks restricted to the owner, exact cleanup of the CA and SSH user, one registered lab per PC.
- **Evidence:** 121 tests pass. They cover each fix, the real RDP control against a server without NLA, and 6 MB of output through a real WebView2. The lab SSH test, including a lock right before the password is sent, passed against the live target. Two more external reviews of these fixes found gaps, which are closed as well.
- **Unverified:** The changed parts of `lab/setup-lab.ps1` and `lab/remove-lab.ps1` were only syntax-checked (they need an elevated full rebuild). Remote Credential Guard and Restricted Admin need live servers.
- **Next:** Check the server certificate before NLA starts, code signing, live RDP and Passbolt checks.

### 2026-12-22: 0.1.0 published

- **Status:** Done.
- **Change:** Published https://github.com/j1sler/rdp-hero with a fresh history and the prerelease `v0.1.0` (setup, portable zip, checksums). Private vulnerability reporting, Dependabot alerts and secret push protection are on.
- **Evidence:** The CI run on `main` passed, and the public downloads match `SHA256SUMS.txt`.
- **Next:** Server certificate check before NLA starts, code signing, live RDP and Passbolt checks.

### 2026-12-22: README screenshot

- **Status:** Done.
- **Change:** Added `docs/images/screenshot.png` to the README: the real window with demo connections and the offline terminal.
- **Evidence:** Image checked for personal data and metadata.
- **Next:** The terminal scrollbar is white and does not match the dark theme.

### 2026-12-22: settings tab

- **Status:** Done, released in 0.1.5.
- **Change:** Settings tab for security, Passbolt, new RDP connections, the terminal, trusted SSH servers and files. Terminal copy and paste go through RDP Hero, which asks before pasting line breaks. The Passbolt key and `known_hosts.json` now follow the config folder, so tests never touch the real ones.
- **Evidence:** 131 tests pass, 10 of them new. They cover live font changes and real pastes through WebView2. The lab SSH test checks the connected state behind the close question.
- **Unverified:** The close question with a live RDP session and with serial hardware.
- **Next:** Server certificate check before NLA starts.

### 2026-12-22: certificate check, import and export

- **Status:** Done, released in 0.2.0.
- **Change:** RDP Hero verifies an RDP server's certificate before it signs in. Import assistant for mRemoteNG, RDCMan, MobaXterm, PuTTY, .rdp files and its own export format. Export of all connections. Optional username for SSH.
- **Review:** An external review found gaps in how imports from someone else were isolated, in chain and revocation checks and in file limits. All findings are fixed and have tests.
- **Evidence:** 172 tests pass, and three more against the lab. The certificate check and a complete RDP sign-in passed against the lab's Windows Server 2025, including the lock and close behaviour. The importer also read mRemoteNG's own sample files (not in this repository because of their license) and a real MobaXterm list.
- **Unverified:** Certificates from a domain CA with the Remote Desktop template and Kerberos with self-signed certificates on a domain PC. MobaXterm RDP sessions follow published notes, not a real file.
- **Next:** Code signing, live Passbolt checks.

### 2026-12-22: feature proposal for 0.3 to 0.5

- **Status:** Done. The maintainer chose all of 0.3, with key files only.
- **Change:** Compared other connection managers and drafted three releases. 0.3 daily use: folder defaults, quick connect,
  SSH keys, reconnect, environment guard, shared Passbolt entries. 0.4 reach and diagnosis: jump hosts, RD Gateway, SFTP,
  connection doctor. 0.5 many servers: split view, guarded broadcast, snippets, workspaces, bulk edit.
- **Evidence:** Public issue votes of mRemoteNG and Tabby, vendor pages, Hacker News comments. Reddit threads could not be read.
- **Next:** The maintainer confirms the scope of 0.3 and whether SSH agent support may add a dependency.

### 2026-12-22: 0.3.0, everyday use

- **Status:** Done, released in 0.3.0.
- **Change:** All six features of the 0.3 proposal: folder defaults, quick connect with favourites and recent connections, SSH key files (no SSH agent, so no new dependency), reconnect, environments, shared Passbolt metadata. Fixed a leak of 0.2.0: importing addresses like `user:password@server` saved the password.
- **Review:** Three rounds by GPT 6.2 Sol. All findings but three are fixed and have tests; `docs/REVIEW-0.3.0.md` lists them with the reasons for the three.
- **Evidence:** 272 of 272 tests pass, 97 of them new, none skipped. Five ran against the lab: RDP sign-in and lock, a pulled network cable with reconnect, the same after a lock, SSH key sign-in with a passphrase, and cut SSH connections. The leak was reproduced on `v0.2.0`.
- **Unverified:** Shared metadata against a real Passbolt 5 (needs an account with a passphrase in the lab), Remote Credential Guard, Restricted Admin, serial hardware. The third round's fixes were not reviewed again. The lab's domain controller needs about a minute after a cold start; RDP sign-ins fail with code 6151 until then.
- **Advisory:** [GHSA-m4hf-7j3m-25m2](https://github.com/j1sler/rdp-hero/security/advisories/GHSA-m4hf-7j3m-25m2) for the 0.2.0 leak.
- **Next:** Live check with a real Passbolt 5, code signing. Then 0.4: jump hosts, RD Gateway, SFTP, connection doctor, certificate watch.

### 2026-12-22: 0.3.0 published

- **Status:** Done.
- **Change:** Prerelease `v0.3.0` (setup, portable zip, checksums) and the security advisory GHSA-m4hf-7j3m-25m2 for the 0.2.0 import leak.
- **Evidence:** CI passed on `main`, both files carry the release commit, and the public downloads match `SHA256SUMS.txt`.
- **Next:** Live check with a real Passbolt 5, code signing, then 0.4.

### 2026-12-22: 0.2.0 downloads removed

- **Status:** Done.
- **Change:** Removed the 0.2.0 setup and portable zip from its release because of GHSA-m4hf-7j3m-25m2. The release page stays, with a note that points to 0.3.0. The tag and source are unchanged.
- **Evidence:** Both public links answer 404, and the 0.3.0 download works.
- **Next:** Live check with a real Passbolt 5, code signing, then 0.4.

### 2026-12-22: ways to contribute

- **Status:** Done.
- **Change:** `CONTRIBUTING.md` starts with three tests for people without a development setup. Issue forms for test results, bugs and ideas; security problems lead to private reporting. `samples/sample-connections.xml` is a made-up list with fake passwords, so anyone can check that none is saved. README section "Help out", linked to the community goals.
- **Evidence:** 269 tests pass and 5 lab tests are skipped. `SampleListTests` checks that the sample behaves as the guide says. Forms parse, internal links resolve, and private reporting is on. The search command from the guide was tried with and without a planted password.
- **Next:** Open a few starter issues when the maintainer wants to.

### 2026-12-22: launch images and demo

- **Status:** Done.
- **Change:** New main screenshot, a 30-second demo (`docs/images/demo.gif`, mp4 in the ignored `artifacts/launch`), a graphic of what is saved, and a README top with download, demo, quick start and a test-accounts note.
- **Evidence:** Recorded from the real 0.3.0 windows against the lab with a separate config, including a real network cut. Every cut was checked for passwords, personal names and the PC name. README links resolve.
- **Known look issues:** dialogs have a light Windows title bar, and the RDP area flashes white for a moment while connecting.
- **Next:** Fix the two look issues and record again before the launch.

### 2026-12-22: lab passwords replaced

- **Status:** Done.
- **Change:** Every lab password is new, after a command printed the old ones into a local work log. They were never in this repository.
- **Evidence:** The new ones work and the old ones are refused for the domain accounts, the local administrators and the SSH user. 274 of 274 tests pass, lab tests included.
- **Learned:** After a reset, a domain accepts the previous password for network sign-ins for another hour. Resetting twice ends that.
- **Next:** Keep the lab passwords encrypted instead of in a plain file.

### 2026-12-22: 0.3.1 and the final demo

- **Status:** Done, released in 0.3.1.
- **Change:** Dark title bars through the `Sheet` style (`DarkTitleBar`). The RDP control is created at one pixel, hidden, and only shown once the sign-in is complete. The demo opens on a live session, says "RDP and SSH in one window", and says that RDP Hero clears its credential buffers instead of that passwords are gone.
- **Evidence:** 275 of 275 tests pass, five of them against the lab. Every recorded frame was measured while connecting and reconnecting: nothing is brighter than the remote desktop.
- **Learned:** Giving the `WindowsFormsHost` a dark background does not stop the flash; the control paints itself.
- **Next:** Starter issues, then the launch posts. Lab passwords are still in a plain file.

### 2026-12-22: starter issues

- **Status:** Done.
- **Change:** Five public issues: key file path from PuTTY (good first issue), and testers for shared Passbolt 5 entries, serial devices, Remote Credential Guard and Restricted Admin, and screen readers.
- **Evidence:** The facts in them were checked against the code, and their links open.
- **Next:** The launch posts. Lab passwords are still in a plain file.

### 2026-12-22: launch texts

- **Status:** Done, local only.
- **Change:** Post drafts for 0.3.1 in the ignored `artifacts/launch`. No draft for Hacker News, whose guidelines do not allow generated or AI-edited text.
- **Evidence:** Links open, and the claims match `SECURITY.md`. The rules of the subreddits could not be read automatically.
- **Next:** The maintainer posts. Lab passwords are still in a plain file.

### 2026-12-22: 0.3.2, closed to other programs of the user

- **Status:** Done on the branch `harden-0.3.2`. Not pushed, tagged or released.
- **Change:** RDP Hero starts itself once more without .NET's diagnostics channel and with an access list that refuses direct access to
  its memory. Passbolt can lock after 1 or 5 minutes without use or after each connection. Setup asks to close RDP Hero. SECURITY.md says
  what malware under the same account can still do; new guide `docs/passbolt-account.md`.
- **Evidence:** 308 of 308 tests pass, six against the lab. One runs RDP (clipboard both ways, detached, full screen) and an SSH terminal
  inside a protected process. The portable zip and an installed copy were checked from a separate program without administrator
  rights: no pipe, memory access refused, starts minimized, one process. The window offers assistive tools the same elements as 0.3.1.
- **Review:** Two rounds by GPT 6.2 Sol. Fixed: the first process was open while it held a handle to the second, a variable set on the
  PC skipped part of the protection, sign-ins without Passbolt kept it open, wording. Not changed: threads stay open to other programs, the setup
  marker is per Windows session, and a failed step is logged but does not stop the start. The changes after the second round
  were not reviewed again.
- **Found on the way:** Windows' crash report hung in front of a protected process, so it is off now. UI tests opened the real window
  with the real settings.
- **Unverified:** Speech of Narrator and other screen readers, installing for all users, Windows 10, real Passbolt, Remote Credential
  Guard and Restricted Admin with the protection.
- **Next:** The maintainer decides about publishing 0.3.2. Set the date in CHANGELOG.md then.

### 2026-12-22: 0.3.2 published

- **Status:** Done.
- **Change:** Prerelease `v0.3.2` (setup, portable zip, checksums). `docs/REVIEW-0.3.2.md` lists the findings and what was not changed.
- **Evidence:** CI passed on `main`, the program carries the release commit, and the public downloads match `SHA256SUMS.txt`.
- **Next:** Listen to it once with Narrator (issue 5), then the launch posts. Their drafts still name 0.3.1. Lab passwords are still in a plain file.

### 2026-12-22: launch texts for 0.3.2

- **Status:** Done, local only.
- **Change:** The post drafts in the ignored `artifacts/launch` name 0.3.2, with careful wording about malware and the separate Passbolt account.
- **Evidence:** All links in them open.
- **Next:** The maintainer tries 0.3.2 and Narrator, then posts. Lab passwords are still in a plain file.

### 2026-12-24: 0.3.3, the state of the protection is visible

- **Status:** Done on the branch `protection-state`. Not pushed, tagged or released.
- **Change:** A bar in the window says when a step of the process protection failed, and unlocking Passbolt asks first then. The reviews
  also found older problems in signing in, which are fixed: a Yes that counted for a changed account, reconnecting with another
  Passbolt entry, an unlock that went on across a lock. CHANGELOG.md and `docs/REVIEW-0.3.3.md` list them.
- **Evidence:** 345 of 345 tests pass without the lab. In the lab, 5 of 6 pass: RDP sign-in and lock, the certificate, a cut cable with reconnect, both SSH tests. The
  sixth needs a session with a screen; the released 0.3.2 fails it here in the same way.
- **Review:** Six rounds by GPT 6.2 Sol, which also covered the last 0.3.2 fixes. The newest commit was reviewed as part of 0.4.
- **Unverified:** The look of the bar on a real screen, Narrator, a security product that interferes, real Passbolt.
- **Next:** Look at the bar once, run the sixth lab test with a screen, then the maintainer decides about the release.

### 2026-12-24: 0.3.3 prepared for release

- **Status:** Done on the branch `release/0.3.3`. Not pushed, tagged or released.
- **Change:** The build script writes `SHA256SUMS.txt`. The build notes say that it needs a desktop and what CI leaves out. The changelog says
  when a connect by hand does not ask. `docs/REVIEW-0.3.3.md` and SECURITY.md name two small gaps that stay until 0.4.0.
- **Evidence:** 345 tests pass, the 6 lab tests were skipped. A trial build with `-SkipTests` made the setup and the zip as 0.3.3, and
  `sha256sum -c` accepts both. It is not the release build; nothing was installed or started.
- **Review:** A read-only check of the whole state by Claude Sonnet 5.5 found nothing that blocks the release. The open points it named are
  the changes above. Sonnet is from the same model family as the author, so this does not replace the usual independent review.
- **Unverified:** The changes of this entry were not reviewed. Installing 0.3.3, updating from 0.3.2 and uninstalling were not tried. What the entry
  above lists is still open too.
- **Next:** The maintainer looks at the bar, runs the sixth lab test with a screen, tries setup, update and uninstall, and gets a short review by
  another model family. Then the date in CHANGELOG.md, a fresh build from the release commit, and publishing.

### 2026-12-25: 0.3.3, a sign-in goes out only once

- **Status:** Done on the branch `release/0.3.3`. Not pushed, tagged or released.
- **Change:** Reconnecting by itself never repeats a sign-in that the server may have refused. Since 0.3.0, SSH sent the password up to six times when
  the server took it and closed the connection. An SSH server that asks for the password itself now gets it once per attempt instead of
  without a limit. Both could lock an account. The released 0.3.2 has both faults.
- **Evidence:** 350 tests pass without the lab. In the lab, 5 of 6 pass on this state: RDP sign-in and lock, the certificate, a cut cable with reconnect, both SSH
  tests. The sixth needs a connected Windows session with a screen and fails in a disconnected one, as before. Without the fixes, the new tests count 6 and
  more than 300,000 passwords.
- **Review:** Two rounds by Claude Sonnet 5.6. The first one found the second fault, the second one has nothing against a release.
- **Unverified:** Real servers that refuse in one of these two ways, and the Windows RDP control in this case (the test for it is on the 0.4 branch). One-time codes with
  "keyboard-interactive" do not work, as in 0.3.2.
- **Next:** As above. The maintainer also decides whether 0.3.0 to 0.3.2 need a security advisory.

### 2026-12-25: 0.3.3 published

- **Status:** Done. The maintainer decided to release it with an advisory.
- **Change:** Prerelease `v0.3.3` (setup, portable zip, checksums) and the advisory GHSA-h6hw-296v-j8mc for 0.1.0 to 0.3.2: the same SSH password could be
  sent many times, which can lock an account.
- **Evidence:** 350 tests passed in the release build, CI passed on `main`, the program carries the release commit, and the public downloads match
  `SHA256SUMS.txt`. In the lab, on a fresh Windows Server 2025: 0.3.2 installed, updated to 0.3.3, started, uninstalled (settings stay), and
  the portable version started. No known vulnerable packages.
- **Unverified:** The bar on a real screen, and `Lab_SessionsWorkInAProtectedProcess` (clipboard, detached, full screen), which needs a session with a
  screen. No review by another model family or a person for the last sign-in fixes. The release page says what was not tested.
- **Next:** Run that lab test with a screen. The launch posts still name 0.3.2.

### 2026-12-25: 0.3.4 prepared, one small fix

- **Status:** Ready on the branch `release/0.3.4`. Not pushed, tagged or released.
- **Change:** The name in a server's certificate cannot add lines to the question about it any more and is cut to 120 characters. The fault is in
  0.2.0 to 0.3.3. The maintainer wanted a very small version, so nothing else changed.
- **Evidence:** 356 tests pass without the lab. In the lab, 5 of 6 pass: the certificate, RDP sign-in and lock, a cut cable with reconnect, both SSH tests. The sixth
  needs a Windows session with a screen and was not run. Without the fix, the new test fails for all four misleading names.
- **Review:** Claude Sonnet 5.6, read-only: nothing critical, high or medium. Its low findings about the texts are fixed. Sonnet is from the same
  model family as the author, so this is not an independent audit.
- **Known:** The 120 characters are still chosen by whoever made the certificate and can hold a sentence. With very wide characters, the question can still be
  higher than a small screen. 0.4 handles both better.
- **Unverified:** The question on a real screen, the sixth lab test, a real fake server in the lab.
- **Next:** Release build, install and update test. Then the maintainer decides about publishing. It gets a security advisory, as the maintainer decided.
