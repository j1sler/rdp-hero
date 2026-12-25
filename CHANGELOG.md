# Changelog

## 0.3.4 (prototype) - not released yet

### Security

- In the question about an RDP server's unverified certificate, the name in it cannot add lines any more and is cut to 120 characters. Since
  0.2.0, somebody who answers in place of the server could put line breaks or a very long text into that name, and so write misleading text into
  the question or push the rest of it, together with Yes and No, off the screen. No was and is the default answer. Certificates you accepted stay
  accepted. If you once said Yes to a question that looked odd, remove that server under **Settings > Accepted RDP certificates**.

## 0.3.3 (prototype) - 2026-12-25

### Security

- When a step of the protection against other programs fails, RDP Hero now says so in a bar at the top of its window, with what is
  missing. Until now only the log had it. It also asks before it unlocks Passbolt then, once until you close it.
- After its second start, RDP Hero reads the limits on its process back from Windows, before and after it sets them. If they are
  missing at either look, or cannot be set, it says so.
- An unlock of Passbolt that began before a lock can no longer finish after it, also during the first setup and when it was started from the
  toolbar, the settings or the connection editor. An answer given after the lock no longer counts.
- Your Yes to sending the default account to a server counts for the username, domain and Passbolt entry it had when the question opened. Those
  count, also when the account is changed or replaced meanwhile. A password typed for a saved account goes out under the name the prompt showed.
- Reconnecting by itself no longer switches to another username or Passbolt entry, for example because a better match appeared. It waits.
  When you connect yourself and the sign-in is another one than in your last session in that tab, it shows both and asks. It does not ask
  when you just typed the sign-in, or when that session did not sign in to this server.
- Reconnecting by itself no longer repeats a sign-in that the server may have refused: the connection broke off after it, or no answer came in
  time. Since 0.3.0, SSH took that for a network failure and could send the same password up to five more times, enough to lock an account. RDP
  did the same for some codes. Now RDP Hero says so and waits for you. A server that is off is still waited for. One that is just restarting and
  already takes sign-ins, but fails them, now needs a click.
- An SSH server that asks for the password itself ("keyboard-interactive") gets it once per attempt. Since 0.1.0, RDP Hero answered every such
  question with the same password, also when the server refused it and asked again, or wanted a new one.
  Advisory for both: [GHSA-h6hw-296v-j8mc](https://github.com/j1sler/rdp-hero/security/advisories/GHSA-h6hw-296v-j8mc).
- A network failure during an RDP sign-in no longer makes RDP Hero forget the password you typed or the Passbolt entry you picked.
- When a connection has a domain, the sign-in prompt says that it is added to a username without one.
- Several tabs that need Passbolt at the same time wait for one unlock instead of each asking.
- With **Lock Passbolt** set to lock sooner, what counts is whether a sign-in turned to Passbolt, also when its saved account is edited meanwhile.
- RDP Hero also asks Windows not to make a crash report when it runs in a debugger.

### Documentation

- SECURITY.md says which parts of the protection are checked and which are not. The process id that changes at start is only a side
  effect of the restart; it protects nothing by itself.

## 0.3.2 (prototype) - 2026-12-22

### Security

- RDP Hero refuses other programs under your account direct access to its memory, unless they have administrator rights. .NET's
  diagnostics channel is closed. That stops simple password stealers, not every kind of malware:
  [SECURITY.md](SECURITY.md#malware-under-your-own-account) says what remains.
- New setting **Lock Passbolt**: with everything else as before, after 1 or 5 minutes without use, or after each connection.
  Typed passwords and connected sessions stay. While Passbolt is locked, sessions that need it say that the server is back and wait for you.

### Changed

- Windows no longer makes a crash report of RDP Hero, because it could contain parts of its memory.
- RDP Hero starts itself a second time when it opens, so its process id changes once.
- Setup and uninstall ask you to close RDP Hero first. Without administrator rights they can no longer close it for you.

### Documentation

- What RDP Hero can and cannot do against malware, installing for all users, and
  [a separate Passbolt account](docs/passbolt-account.md) for RDP Hero.

## 0.3.1 (prototype) - 2026-12-22

- Dialogs and detached sessions have a dark title bar that matches the rest of RDP Hero. On Windows 10 it is Windows' own dark one.
- The remote desktop area stays dark while it connects. It used to flash white and grey.

## 0.3.0 (prototype) - 2026-12-22

### Security

- **Importing a list could save a password.** Addresses like `user:password@server` in an imported list ended up in
  `config.json`, password included. RDP Hero now drops the password while reading, and removes one that 0.2.0 saved. If you
  imported such a list with 0.2.0, delete old exports and backups and change that password.
  Advisory: [GHSA-m4hf-7j3m-25m2](https://github.com/j1sler/rdp-hero/security/advisories/GHSA-m4hf-7j3m-25m2).

### New

- Folder defaults: connections can take their sign-in, port and sharing settings from the folder they are in. The editor
  shows where a value comes from. RDP Hero asks before a changed or moved folder sends a stored sign-in to other servers.
- Quick connect: type `srv01`, `srv01:3390` or `ssh alice@srv01` into the search box (Ctrl+K). Nothing is saved unless you
  choose Save on the tab. Favourites and recent connections are above the tree.
- SSH keys: sign in with a private key file (OpenSSH, PEM or PuTTY). RDP Hero saves the path only and asks for the
  passphrase, or takes it from Passbolt.
- Reconnect: a session the network dropped comes back when the server answers again. "Connect when back" waits for a server
  that restarts. RDP Hero never signs in by itself after it locked, and never repeats a refused sign-in.
- Environments: mark folders as Production, Test or Lab. Production sessions have a red frame, always ask before closing
  or pasting line breaks into a terminal, and share drives only when the connection itself says so.
- Passbolt v5 entries encrypted with the organisation's shared key can be read.
- A test puts marked secrets through every kind of sign-in and checks that none reaches the disk.

### Fixed

- A `config.json` edited by hand no longer crashes the start when it has empty entries or duplicate ids.
- The import preview shows every server that would get a stored sign-in, including those that use Passbolt entries from
  the file.
- An impossible port in an RDP Hero export is no longer replaced by the usual one.
- RDP sessions notice a dead network after about 25 seconds, also when nothing is typed.

[docs/REVIEW-0.3.0.md](docs/REVIEW-0.3.0.md) lists everything found in testing and review before the release, with the fixes.

## 0.2.0 (prototype) - 2026-12-22

- RDP servers are checked before anything about you is sent: RDP Hero verifies the certificate on a connection of its
  own. If Windows cannot verify it, RDP Hero explains why and asks, once per server and certificate. Servers without
  Network Level Authentication and without a verified certificate are refused, and so are revoked certificates.
- Import assistant for mRemoteNG, Remote Desktop Connection Manager, MobaXterm, PuTTY, .rdp files and RDP Hero exports,
  with a preview. Passwords are never imported. Connections from someone else's list always ask for the sign-in and
  share nothing.
- Export of all connections to a file, without passwords.
- SSH connections can have a username, and can ask for the sign-in every time instead of looking in Passbolt.
- Prompts for a single connection show the server's address, not only the connection's name.

## 0.1.5 (prototype) - 2026-12-22

- Settings tab (gear button or Ctrl+,). It replaces the idle-minutes button in the sidebar.
- Security: idle lock, lock when minimized, question before closing connected sessions (on by default), forget the
  servers allowed to use the default account.
- Passbolt can be removed from this PC, for example to switch to another server or account.
- Trusted SSH servers are listed and can be removed after a reinstall.
- Defaults for new RDP connections: clipboard, printers, drives and all monitors.
- Terminal: font, size, scrollback and cursor; copy and paste with right-click or Ctrl+Shift+C / Ctrl+Shift+V; question
  before pasting line breaks.
- The terminal scrollbar matches the dark theme.

## 0.1.0 (prototype) - 2026-12-21

First public prototype.

- Tabbed RDP (embedded Windows Remote Desktop control), SSH and Serial sessions.
- Connection tree with folders, drag and drop, duplicate and quick search.
- RDP sign-in options: automatic Passbolt match, saved account, fixed Passbolt entry, ask every time, or the
  current Windows user with Remote Credential Guard / Restricted Admin.
- RDP full screen, multi-monitor detach, dynamic resolution.
- Native Passbolt client with server key pinning, DPAPI-protected private key and auto-lock.
- Strict SSH host-key verification, safe with several running instances.
- Stored credentials need your consent before they go to a changed or new server.
- Locking stops unfinished sign-ins.
- RDP clipboard sharing is off by default (opt-in per connection).
- Installer (per-user, no admin rights) and portable zip, both self-contained.
