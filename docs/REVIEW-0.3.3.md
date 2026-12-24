# What review found before 0.3.3

GPT 6.2 Sol reviewed the changes for 0.3.3, and the last fixes of 0.3.2 that nobody had reviewed again. It worked read-only and ran
nothing. Every finding was checked in the code first.

## Fixed

| Found | Since | Fixed | Test |
|---|---|---|---|
| High: when Windows created the second process without its limits, RDP Hero set them itself and reported full protection. A handle opened before that keeps its rights. | 0.3.2 | The limits are checked before they are set. Late ones stay a gap until RDP Hero closes. | `LimitsThatCameLateAreAGap` |
| Medium: an account that lost its Passbolt entry after its password was fetched, but before the server answered, changed when Passbolt locks. | 0.3.2 | Once the sign-in is being fetched, it stays what it was. | `AnAccountEditedAfterTheFetchChangesNothing` |
| Medium: two tabs could each ask about the missing protection, and a late No could undo a Yes. | not released | One question, one answer for all. | `TwoTabsShareOneQuestion` |
| Medium: an unlock from the toolbar, the settings or the editor went on when RDP Hero locked during a question. | the setup questions: 0.1.0 | Each answer only counts if no lock came in between. | `AYesGivenAcrossALockDoesNotCount`, `SetupStopsWhenRdpHeroLocks` |
| Low: the same limits in another order would have been reported as missing. | not released | They are compared by what they allow. | `LimitsAreComparedByWhatTheyAllow` |
| Low: Windows' crash report stayed on in a debugger, and the crash test took "access denied" for "gone". | 0.3.2 | Switched off first; the test looks at the error. | `ACrashEndsTheProcessAtOnce`; the debugger case by code review only |

The idle lock and the Windows lock close open questions with No, so in normal use the fourth one needed very unlucky timing.
