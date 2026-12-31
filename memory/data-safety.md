---
name: Failed reads, writes and updates must not lose user data
description: 2026-12-30 — how a failed Keychain/DPAPI read, a damaged file or a failed update used to cost users their identity, contacts, queues or history, and the rules that prevent it now
type: project
---

**Cause.** One mistake in several places: a failure was treated as "nothing
there", and the next save made that true.

- `KeyManager` created a new key whenever the old one could not be read, and
  wrote it over the old one. Contacts then saw a stranger, and the history no
  longer decrypted.
- `ConfigStore` and `HistoryStore` started empty when their file did not decode.
  One bad field was enough, and write errors were swallowed.
- History is saved in the background and nothing waited for it at quit.
- The Python import is offered only when no config exists, but the username
  fallback saved one first.
- The updaters installed without a checksum when the sidecar could not be
  fetched, and a failed install could leave no app running and no message. A
  failed update check on Windows was shown as "You're up to date."

**Fix.** `SafeFile` (read, retry, set aside, back up, replace atomically),
`StartupCheck` (stop rather than go on without the real data), `StartupNotices`
(say what was worked around), `flush`/`Flush` at every exit, and updaters that
keep the old version until the new one is in place. The rules are in PROTOCOL.md
→ Local File Safety and docs/ARCHITECTURE.md → Data That Cannot Be Read.

**How to apply.**

- A user who "lost everything": look in the app-data folder for `.bak` and
  `.unreadable-*` files before anything else, and at `client.log` for `Storage`,
  `History` and `Startup` lines. The set-aside copy is the original file.
- A new file holding user data goes through `SafeFile`, and a new way of ending
  the process has to reach a history flush.
- A per-platform release without a `.sha256` cannot be installed from the app.

**Known limit.** Inno Setup does not restore files it already replaced if it
stops half way. The updater checks free space first, reopens the app and reports
the failure, but the installed files can then be a mix; running the installer
again repairs them.

**Checked outside the suite.** The real Windows startup was run in a throwaway
folder with a damaged, locked or partly bad config, a damaged history and a
damaged key. The suite could not have found what that did: the logger asked
`ConfigStore` for its folder while `ConfigStore` was still loading, so any
damaged config ended the app at every launch. `AppDataFolder` is the fix.

**Not checked.** A denied Keychain, the alerts themselves, signing
out of Windows, and a real update on either platform need someone at a desktop.
