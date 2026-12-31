---
name: File transfers are whole or reported as failed
description: 2026-12-30 — how files were lost, corrupted or shown as Delivered when they were not, what now happens instead, and what a sender still cannot be told
type: project
---

**What was wrong.** Found by reading the code, on both platforms unless noted.

- macOS had no SIGPIPE guard on any socket, so a peer disconnecting mid-send
  ended the app without a crash report.
- Received bytes were never compared with the announced size. Windows also
  swallowed write errors, so a full disk produced a "received" file with a hole.
- Files left the saved queue before they were sent, so a restart lost them. One
  file that could not be opened blocked every later file to that contact.
- Every outgoing file in a thread was promoted to Delivered or Read when a later
  message was. A file the peer had refused could show blue ticks.
- Names such as `What next?.pdf` from a Mac cannot be created on Windows.

**What changed.** One bubble and one queue entry (`pending_files`, now with
`transfer_id`) per file from the moment it is chosen until it is sent or can
never be. Failures are a line on the bubble (`file_error`), in the words of
`FileFailure`. A file is finalised only at exactly the announced size, and gets
no receipt otherwise. No packet or required field changed.

**How to apply.**

- Shipped Windows (up to 2.2.5) keeps the temp file of a dropped transfer open
  until it is restarted. A retry under the same id is dropped in silence, so
  every retry after the first byte needs a new id.
- All shipped versions read to the end of the stream and then close. The sender
  waits for that close; a successful write proves nothing.
- `URLResourceValues.quarantineProperties` also adds a row to the user's own
  quarantine database. `FileTransferStore.markQuarantined` sets the attribute
  directly so that tests do not.
- `KeyManager` is not covered by `TestIsolation`. Tests give
  `FileTransferService` their own keys (`ownKeys` / `OwnKeys`).
- On the Windows test PC every TCP connection is accepted locally, even to a
  closed port, and closed about two seconds later. Tests must not use a closed
  port to mean "unreachable"; port 0 fails everywhere. It was measured on
  loopback only, and what does it is not known. If it also applies to the LAN, a
  small file to a peer that has just vanished can show Sent there.

**Still impossible.** A receiver cannot tell the sender that it refused or could
not save a file. That file stays at one tick and never shows Delivered.

**Not checked.** No desktop was used: dragging a bubble back onto its own chat,
the look of the failure line in both themes, and opening a quarantined file need
someone at a Mac and a Windows PC. `AppModel` cannot be constructed in either
test suite, so un-hiding a chat and restoring the queue at startup are untested.
