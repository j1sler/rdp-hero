# RDP Hero 0.3.2 — hardening follow-up (documentation review)
Date: 2026-12-22. Prepared for the maintainer and the coding agent; not an implementation request until assigned.

## Scope
Reviewed the publicly published CHANGELOG.md and SECURITY.md for v0.3.2, not source code or runtime behavior. The process-access restrictions, disabled .NET diagnostic channel, suppressed Windows crash reporting, shorter optional Passbolt unlock lifetime, and least-privilege dedicated Passbolt account are worthwhile defense-in-depth measures. They are not a security guarantee on a compromised host.

## Follow-up priorities
1. **Visible degraded-protection state (higher priority).** SECURITY.md currently says the app starts with reduced protections when a hardening step fails and writes a warning to its log. Do not silently downgrade. Display a persistent, meaningful status in the UI when a hardening control cannot be applied or verified; make the reason and consequences clear without revealing credentials or sensitive diagnostics. Consider disabling Passbolt unlock / privileged credential operations until the user explicitly acknowledges degraded protection, based on a threat-model review. Avoid falsely showing a healthy security state. Design an accessible warning and document what controls are enforced vs best-effort. Test normal and failure paths in the isolated lab.
2. **Process ID change is not a standalone security control.** The current changelog notes that PID changes once during startup. Changing the PID alone provides no reliable security boundary; process creation with access restrictions already applied may be necessary. Review the relaunch rationale and keep the mechanism only insofar as it is needed for the real protection. Explain this accurately in the docs; do not remove a required protected-startup mechanism or weaken process restrictions merely to avoid relaunching. Test legitimate startup, accessibility, installer/uninstall compatibility, and documented failure states.

Preserve the stated threat model: this does not defend against administrators, all same-user attacks, keyloggers, replacement binaries, or compromised endpoint systems. Continue to recommend lab accounts, least-privilege Passbolt access, and separate trusted Windows accounts where appropriate. Code signing and real Passbolt 5 lab verification remain independent priorities.

Sources:
- https://raw.githubusercontent.com/j1sler/rdp-hero/main/CHANGELOG.md
- https://raw.githubusercontent.com/j1sler/rdp-hero/main/SECURITY.md
- https://raw.githubusercontent.com/j1sler/rdp-hero/main/docs/passbolt-account.md

No change to implementation or public release has been made as part of this review.
