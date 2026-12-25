# What review found before 0.3.3

GPT 6.2 Sol reviewed the changes for 0.3.3, and the last fixes of 0.3.2 that nobody had reviewed again. Then it reviewed the
fixes, five times. It worked read-only and ran nothing. Every finding was checked in the code first. The author ran each test named below also
without its fix, to see that it fails.

## First round

| Found | Since | Fixed | Test |
|---|---|---|---|
| High: when Windows created the second process without its limits, RDP Hero set them itself and reported full protection. A handle opened before that keeps its rights. | 0.3.2 | It looks before it sets them. A mismatch stays a gap until RDP Hero closes. | `LimitsThatCameLateAreAGap` |
| Medium: editing a saved account during its sign-in changed when Passbolt locks. | 0.3.2 | The sign-in itself says when it turns to Passbolt. | `PassboltStaysOpenForWhatTheSignInReallyUsed` |
| Medium: two tabs could each ask about the missing protection, and a late No could undo a Yes. | not released | One unlock at a time; the others wait for it. | `TwoTabsShareOneUnlock` |
| Medium: an unlock from the toolbar, the settings or the editor went on when RDP Hero locked during a question. | the setup questions: 0.1.0 | An answer only counts if no lock came in between. | `AYesGivenAcrossALockDoesNotCount`, `SetupStopsWhenRdpHeroLocks` |
| Low: the same limits in another order would have been reported as missing. | not released | The order no longer matters. | `LimitsAreComparedByWhatTheyAllow` |
| Low: Windows' crash report stayed on in a debugger, and the crash test did not look at how the process ended. | 0.3.2 | Switched off first. The test waits for the process and checks its exit code. | `ACrashEndsTheProcessAtOnce`; the debugger case by code review only |

The idle lock and the Windows lock close open questions with No, so in normal use the fourth one needed very unlucky timing.

## Second round, about those fixes

| Found | Fixed | Test |
|---|---|---|
| Medium: with one shared question, two tabs could still run the first setup at the same time. | The whole unlock is shared, not only the question. | `TwoTabsShareOneUnlock` |
| Medium: an automatic sign-in decided too early whether it uses Passbolt. The first fix guessed before the default account was chosen. | See above. | `PassboltStaysOpenForWhatTheSignInReallyUsed` |
| Low: a new attempt could take over an answer from before a lock. | It asks again. | `ANewAttemptDoesNotTakeOverAnAnswerFromBeforeTheLock`, `ACallerThatGivesUpDoesNotAnswerForTheOthers` |
| Low: after a lock during a notice of the setup, the next window still opened. A lock right after the unlock was reported as ready. | Checked after those notices and after the unlock. | `ALockDuringASetupNoticeOpensNothingElse`, `ALockRightAfterTheUnlockIsNotReady` |
| Medium and low: the documentation promised more than the checks can see. | Reworded. | |

## Third round, about the second

| Found | Fixed | Test |
|---|---|---|
| Medium: a lock during the notice "Save failed" was not noticed, and the unlock went on after it. | The unlock belongs to the time before the lock, whatever happens in between. | `ALockDuringTheNoticeOfAFailedSaveStopsTheUnlock` |
| Medium, since 0.1.0: a Yes to the default account also counted when the account was changed or replaced while the question was open. | See the fourth round. | `AYesSendsWhatTheQuestionShowed` |
| Medium: after a lock, other tabs waited until someone closed the window of the first one. | They no longer wait for that window. | `ALockEndsTheOthersAtOnce` |
| Low: a tab closed during its passphrase prompt answered for the others. | It does not. | `ACallerThatGivesUpDoesNotAnswerForTheOthers`, `APromptClosedByTheLockIsNotReported` |
| Found while fixing: a password typed for a saved account went out under a new username when the account was edited meanwhile. | See the fourth round. | `ATypedPasswordStaysWithTheNameThePromptShowed` |

## Fourth round, about the third

| Found | Fixed | Test |
|---|---|---|
| Medium: the account was compared again after the question, but not after the notice of a failed save that can follow it. | A sign-in now copies the account's username, domain and Passbolt entry when it turns to it, and uses that copy. Only the typed password in memory still depends on what the account is now. | `AYesSendsWhatTheQuestionShowed` |
| Medium: a password typed for an account that was removed meanwhile was still kept in memory for it. | It is used once and not kept. | `ATypedPasswordStaysWithTheNameThePromptShowed` |
| Low: wording. | Reworded. | |

## Fifth round, about the fourth

| Found | Fixed | Test |
|---|---|---|
| Medium, since 0.3.0: reconnecting by itself used another Passbolt entry when that one matched better by then. | It only repeats the user and entry that worked, otherwise it waits for the user. | `ReconnectingDoesNotSwitchToAnotherPassboltEntry`, `ATabReconnectsOnlyWithTheSignInItHad` |
| Medium, since 0.1.0: the prompt did not say that the connection's domain is added to a bare username. | It does. | `ThePromptNamesTheDomainItAdds` |
| Low: a refused sign-in with an old account could forget the new password of the changed one. | It no longer does. | `ATypedPasswordStaysWithTheNameThePromptShowed` |
| Medium, about that fix: a click on Connect then used the other entry without saying so. | On a connect by hand it shows both and asks, except when the user just typed the sign-in or the last session had none for that server. The reviews of 0.4 found that the first versions left out some of these connects. | the same two |
| Medium, since 0.1.0: a network failure during an RDP sign-in counted as a refused password, which was then forgotten. | Only a refusal counts. | by code review; the codes are covered by `OnlyNetworkFailuresReconnect` |
| Low: `SECURITY.md` left out that automatic sign-in uses a sure match without asking. | It says so. | |

## A sign-in sent several times, found on 2026-12-25

Found by Claude Sonnet while it reviewed 0.4, and fixed here too. Sonnet then reviewed the first version of these fixes.

| Found | Fixed | Test |
|---|---|---|
| Medium, since 0.3.0: when an SSH server took the password and then closed the connection or stayed silent, reconnecting by itself sent it again, six times in all in the test. That can lock an account. The same for some RDP codes. | After the host key was accepted, a failure is never followed by another attempt without the user. For RDP, only a session that was up is followed by a new attempt, or a server that did not answer the certificate check before it. | `AnSshSignInThatMayBeRefusedIsNotRepeated`, `ACutSshSessionComesBack`; RDP by code review, its test comes with 0.4.0 |
| Medium: an SSH server that asks for the password itself got it again with every question, six times from one click in the test. | It gets it once per attempt. At the second question RDP Hero stops, without an empty answer, because that counts as well. | `AnSshSignInThatMayBeRefusedIsNotRepeated` |

## Not changed, on purpose

- **A new unlock waits while a window of an older setup is still open.** That window has to be closed first anyway.

- **Limits that Windows splits into several entries would be reported as missing.** Nothing is known to do that. It would be one warning
  too many, not one too few.
- **When both start variables are already set on a PC, RDP Hero does not start a second time.** It then only knows what it reads back:
  the limits are missing unless something else set them, and RDP Hero says so.
- **The server key that the user confirmed is saved also when RDP Hero locks right after the unlock.** It is no secret, and the answer was
  given before the lock.

## Known gaps, to be fixed in 0.4.0

An independent check on 2026-12-24 found two small gaps in the comparison with the last session. In both, the sign-in
only goes to the server that the user chose.

- **A changed key file with a typed username.** When an SSH connection has a key file but no username, RDP Hero asks for the username
  each time. If the key file of the connection was changed since the last session, typing the username counts as typing the whole
  sign-in, so the new key is used without the question. The key file is the one set in the connection.
- **Connect when back in a tab that never connected.** There is no last session to compare with, so RDP Hero signs in with what the
  connection and Passbolt give at that moment, without asking. It still opens no prompt and does not sign in after a lock.

Another one, known since 2026-12-25:

- **Connect when back after a refused sign-in.** RDP Hero 0.3.3 does not remember that the user's own attempt was refused. When they select
  **Connect when back** after it, the same sign-in goes out once more. 0.4.0 remembers it and waits.

## What was not tested

- `Lab_SessionsWorkInAProtectedProcess` (clipboard, detached window and full screen in a protected process) needs a Windows session
  with a screen. It failed here in a disconnected one, and so did the released 0.3.2 in the same place. The other lab tests passed.
- Security products that interfere, and RDP Hero in a debugger.
- When Passbolt locks after a sign-in that succeeds: the new tests end theirs with Disconnect.
- Reconnecting with another entry in a real session: the test simulates the session before it.
- Several tabs that wait for one unlock, with real windows. The tests use simulated ones.
- The look of the new bar on a real screen: its text, size and what it offers screen readers are checked by a test.
- Everything that [0.3.2](REVIEW-0.3.2.md#what-was-not-tested) lists.
