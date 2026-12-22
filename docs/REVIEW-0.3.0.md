# Review of 0.3.0

Before release, the changes for 0.3.0 were tested against the lab and reviewed three times by an AI reviewer (GPT 6.2 Sol
through Codex, read-only). Every finding was checked in the code. This page lists what was found, what was done about it and
which test covers it. The first entry exposed a password in a published version. A few of the smaller ones, such as the
handling of impossible ports and hand-edited files, were in 0.2.0 as well.

## Affects 0.2.0

**Importing a list could save a password (fixed in 0.3.0).** Some connection lists contain addresses like
`user:password@server`. The importer took everything before the `@` as the username of an SSH connection, and kept the whole
text as the host of an RDP one. The password was then written to `config.json` in plain text, although RDP Hero promises to
never import passwords. Advisory: [GHSA-m4hf-7j3m-25m2](https://github.com/j1sler/rdp-hero/security/advisories/GHSA-m4hf-7j3m-25m2).

- You are affected if you imported a list with such addresses in 0.2.0. Passwords in the usual password fields of other
  programs were never imported.
- 0.3.0 drops the password while it reads the list. It also removes one that 0.2.0 left in `config.json`, at the latest when
  you close the program. The connection editor refuses such an address as well.
- Exports and backups made with 0.2.0 can still contain it. If you are affected, delete them and change that password.
- Tests: `AnImportedAddressLosesItsPassword`, `ALeakedPasswordIsCleanedOutOfAnOldConfig`.

## Found while testing, before release

| Found | Fixed | Test |
|---|---|---|
| Windows reports code 267 for a dead network. Microsoft's list does not have it, so an RDP session would never have reconnected after a pulled cable. | After a sign-in, everything counts as a network failure that neither the server nor a person caused. Before it, only a short list does, so a refused password is never sent again. | `OnlyNetworkFailuresReconnect`, `Lab_ReconnectsAfterTheNetworkDropsButNotAfterALock` |
| An encrypted PKCS#8 key was reported as damaged instead of asking for its passphrase. | Recognised by its header. | `AsksForThePassphraseEachTimeAndKeepsNothing` |
| Serial consoles in a production folder had no question before pasting, and the question did not follow folder changes. | Decided at every paste, for SSH and serial. | `PastingIntoProductionAlwaysAsks` |

## Found by the reviews, before release

### Sign-ins going to the wrong place

| Found | Fixed | Test |
|---|---|---|
| A folder edit was already active while RDP Hero asked about it. A session that reconnected in that moment could use the new sign-in before the answer. | The question compares copies. The edit applies after Yes. | `ChangingAFolderAsksBeforeOtherServersGetAStoredSignIn` |
| One field held the Passbolt entry for a password or for a key's passphrase. Removing the key path turned the passphrase into the password for the server. | Two separate fields. Entries that hold or held a passphrase are never picked as a password automatically. | `ConnectionEditorOffersTheFolder`, `APassphraseEntryIsNeverUsedAsAPassword` |
| An unusable key path silently switched to signing in with a password. | It stays a key sign-in that fails, until you agree to use a password. | `AnUnusableKeyPathNeverTurnsIntoAPasswordSignIn` |
| Leaving a folder that supplies a key, or removing the key there, switched to a password without a question. | RDP Hero asks, wherever the key came from. | `LosingAKeyToAPasswordIsAskedForToo` |
| "Ask every time" for SSH got lost when a folder was edited. | The folder editor shows and keeps it. | `FolderEditorReadsAndWritesEverySetting` |
| The import preview left out servers that would use a Passbolt entry from the file, and could show another port than the one used. | The preview comes from a trial import. | `TheImportPreviewShowsWhatWillReallyBeUsed`, `AnAccountTheBackupBringsAlongIsPartOfThePreview` |
| A folder whose account was missing in the file could fall back to the sign-in of an outer folder. | It asks for the sign-in. | `AnAccountTheBackupBringsAlongIsPartOfThePreview` |
| An impossible port was replaced by the usual one, which can belong to another service. | It is kept and fails to connect, or the entry is left out of an import. | `AnImportKeepsIdsOnlyAndNeverRepairsAPort` |

### Reconnecting

| Found | Fixed | Test |
|---|---|---|
| A lock while the session was still fine was forgotten once the network dropped. A key without a passphrase or the Windows sign-in could then be used without you. | Any lock since you connected ends the right to reconnect. | `ALockWhileTheSessionWasFineCountsToo` |
| A lock while the terminal was still starting did not stop the first sign-in. | It waits for a new click. | `ALockWhileTheTerminalStartsStopsTheFirstSignIn` |
| After an edit, RDP Hero waited for the old server and signed in to the new one. Switching the setting off did not stop a running attempt. | Both are checked after the wait and again right before the sign-in. | `AnEditedConnectionIsNotTheOneTheUserStarted`, `SwitchingItOffStopsAWaitThatIsRunning`, `Lab_KeySignInAndLostConnections` |
| A prompt could open after a lock, and an automatic attempt could open the Passbolt setup. | Checked after every step. Automatic attempts use an open vault only. | `ALockWhileAPromptIsOpenEndsTheKeySignIn`, `AQuietSignInUsesTheOpenVaultAndStaysOutOfTheSetup` |

### Production guards

| Found | Fixed | Test |
|---|---|---|
| Saving a quick connection outside the production folder removed the guards. | A host counts as the strictest environment any saved connection gives it. | `AProductionServerStaysOneWhenTypedByHand`, `ShellShowsProductionShortcutsAndQuickConnect` |
| Editing or deleting the connection removed the guards of its running session. | A session keeps the guards it started with. | `AProductionServerStaysOneWhenTypedByHand` |
| Two spellings of one IPv6 address counted as two servers. | One spelling is used for comparing. | `AProductionServerStaysOneWhenTypedByHand` |
| Full screen had no red frame. | It has one. With **All monitors**, Windows draws the screen, so only the title says PRODUCTION. | `FullScreenKeepsTheProductionFrame` |

### Robustness

| Found | Fixed | Test |
|---|---|---|
| Empty entries, duplicate ids or unknown values in a `config.json` edited by hand could crash the start or switch off production guards. | Repaired while loading. | `AHandEditedConfigNeitherCrashesNorLosesItsGuards` |
| Text in the field for a Passbolt entry id could be saved, for example a passphrase typed there by mistake. | Imports and the passphrase field keep valid ids only. | `AnImportKeepsIdsOnlyAndNeverRepairsAPort` |
| Serial favourites got lost in a backup. | Kept. | `TheImportPreviewShowsWhatWillReallyBeUsed` |

## Not changed, on purpose

- **No question when the URL of a Passbolt entry starts to match another of your servers.** Automatic sign-in trusts the URLs
  in your vault, for shared entries as for personal ones. See the known limits in [SECURITY.md](../SECURITY.md#known-limits-of-the-prototype).
- **Key files on drives you mapped yourself are allowed.** Reading one can make Windows sign in to that file server. Paths
  like `\\server\share` are refused, and lists from someone else never bring a key path.
- **Choosing a server that Passbolt suggests saves its name and address.** That is what a saved connection is. Passwords and
  usernames are not copied.
- **The paste question covers terminals only.** Windows sends the shared clipboard of an RDP session directly. Sharing it is
  off unless you turn it on.

## What was not tested

- Entries with shared metadata were tested with generated keys and a simulated server, not with a real Passbolt 5.
- Remote Credential Guard, Restricted Admin and serial hardware.
- The fixes from the third review have tests, but were not reviewed a fourth time.
