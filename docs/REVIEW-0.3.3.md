# What review found before 0.3.3

GPT 6.2 Sol reviewed the changes for 0.3.3, and the last fixes of 0.3.2 that nobody had reviewed again. Then it reviewed the
fixes. It worked read-only and ran nothing. Every finding was checked in the code first. For each fix, the test was also run without
the fix to see that it fails.

## First round

| Found | Since | Fixed | Test |
|---|---|---|---|
| High: when Windows created the second process without its limits, RDP Hero set them itself and reported full protection. A handle opened before that keeps its rights. | 0.3.2 | It looks before it sets them. A mismatch stays a gap until RDP Hero closes. | `LimitsThatCameLateAreAGap` |
| Medium: editing a saved account during its sign-in changed when Passbolt locks. | 0.3.2 | The sign-in itself says when it uses Passbolt. | `PassboltStaysOpenForWhatTheSignInReallyUsed` |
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
| Low: after a lock during a notice, the next window still opened. A lock right after the unlock was reported as ready. | Checked after every notice and after the unlock. | `ALockDuringASetupNoticeOpensNothingElse`, `ALockRightAfterTheUnlockIsNotReady` |
| Medium and low: the documentation promised more than the checks can see. | Reworded. | |

## Not changed, on purpose

- **Limits that Windows splits into several entries would be reported as missing.** Nothing is known to do that. It would be one warning
  too many, not one too few.
- **When both start variables are already set on a PC, RDP Hero does not start a second time.** It then finds the limits missing and says so.

## What was not tested

- Security products that interfere, and RDP Hero in a debugger.
- The look of the new bar on a real screen: its text, size and what it offers screen readers are checked by a test.
- Everything that [0.3.2](REVIEW-0.3.2.md#what-was-not-tested) lists.
