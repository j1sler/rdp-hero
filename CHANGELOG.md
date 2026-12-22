# Changelog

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
