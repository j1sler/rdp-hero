# What testing and review found before 0.3.2

GPT 6.2 Sol reviewed the changes twice, read-only. Every finding was checked in the code. The fixes from the second round, and the crash
fix below, were not reviewed again.

## Fixed

| Found | Fixed | Test |
|---|---|---|
| For a moment the first process held a handle to the protected one and was open itself. | It protects itself first. | by code review |
| With `DOTNET_EnableDiagnostics=0` already set on a PC, the restart was skipped, and the process was not protected from its first moment. | A variable of our own marks the second process. | `ItAlsoHandsOverWhenOneVariableIsSetAnyway` |
| A problem in the first process never reached the log. | The second process is told about it. | `AProblemInTheFirstProcessIsNotForgotten` |
| A sign-in without Passbolt, for example one waiting at a certificate question, kept Passbolt open. | Only sign-ins that may need Passbolt do. | `OnlySignInsThatMayNeedPassboltKeepItOpen`, `ASignInWithoutPassboltDoesNotKeepItOpen` |
| An account that got a Passbolt entry during a sign-in did not count. | It is asked again each time. | `AnAccountEditedDuringTheSignInCounts` |
| README and SECURITY.md promised more than the protection does. | Reworded. | |

## Found in our own tests

| Found | Fixed | Test |
|---|---|---|
| Windows' crash report cannot enter the protected process. After a crash the process stayed in memory, with everything in it. | The crash report is switched off. | `ACrashEndsTheProcessAtOnce` |
| Setup can no longer close a running RDP Hero without administrator rights. Windows wants the right to read its memory for that. | Setup and uninstall ask to close it. | `SetupLooksForTheNameTheProgramHolds`, and tried by hand |
| A normal start after one as administrator could have crashed. | The marker for setup is only a hint. | `AMarkerItMayNotOpenDoesNotStopTheProgram` |
| UI tests opened the real window with the real settings of the person running them. | They load the styles only. | |

## Not changed, on purpose

- **Other programs can still open RDP Hero's threads.** A skilled attacker can use that. Closing it would change the permissions of everything
  the program creates, WebView2's processes included, and window hooks would remain. It is listed in [SECURITY.md](../SECURITY.md#malware-under-your-own-account).
- **Setup only sees copies in its own Windows session.** With one marker for all sessions, one user could block another user's own
  installation.
- **A failed protection step does not stop RDP Hero.** It writes a warning to the log.

## What was not tested

- The spoken output of Narrator and other screen readers. The window offers them the same elements as 0.3.1.
- Installing for all users, and Windows 10.
- A real Passbolt server, and Remote Credential Guard and Restricted Admin with the protection.
