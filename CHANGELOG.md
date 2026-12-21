# Changelog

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
