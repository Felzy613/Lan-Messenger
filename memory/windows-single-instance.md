---
name: Windows single instance and toast clicks
description: 2026-12-30 — why messages reached a second, hidden copy of the Windows app instead of the open window, and what still needs checking at a real desktop
type: project
---

**Report.** "Lan is not working, every time you text I have to click on the pop
up because it doesn't show up on the lan that's open already."

**Cause.** Found by reading the code, not from the reporter's logs.

- `NotificationService` called `AppNotificationManager.Default.Register()` with
  no `NotificationInvoked` subscriber. Microsoft documents that Windows then
  starts a new process to handle each toast click.
- Nothing limited the app to one process, and the TCP listener's `ReuseAddress`
  let every copy bind 54232. One copy got each message and raised the toast; the
  window on screen belonged to another. The copy the click started looked right
  because it had just read history from disk, then went stale in its turn.
- Side effect: copies save whole history and config files over each other, so
  messages could be lost from history.

**Fix.** `SingleInstance` in `App.OnLaunched`, `NotificationInvoked` subscribed
before `Register()`, and toasts that carry their conversation id. macOS never had
this: LaunchServices runs one copy of a bundle and the delegate handles clicks.

**Also fixed in the same change.** `AppModel`'s packet switch had no case for
`ValidatedEdit`, so Windows validated and then silently dropped every edit made
over the LAN (relayed edits worked). An unrouted packet type now logs an error.

**Second gap, closed before release.** With close-to-tray off, closing the main
window released the lock, but WinUI keeps the process alive until its *last*
window closes. An open image preview or remote-desktop viewer therefore left a
copy holding 54232 with nothing stopping a second one. `BeginQuit` now says
goodbye, stops the network, releases the name, in that order, and the window's
`Closed` handler exits the app.

**How to apply.** If a user reports messages missing from an open window, count
the `LanMessenger.exe` processes in Task Manager before looking at the UI.

**Not checked.** An SSH session has no desktop, so clicking a real toast, and a
second launch raising a window hidden in the tray, need someone at a Windows PC.
