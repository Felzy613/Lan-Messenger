---
name: Chat UI fixes
description: 2026-12-30 — eleven faults in the chat screens (film crash, false read receipts, lost drafts, files sent to the wrong chat, picture bombs), what changed, and what still needs checking at a real desktop
type: project
---

**Report.** A review of both apps listed eleven faults in the chat screens. Each
was confirmed by reading the code before it was changed.

**Cause and fix.**

- *macOS: clicking a film ended the app.* SwiftUI's `VideoPlayer` needs AVKit and
  the binary linked only `_AVKit_SwiftUI`. `MoviePlayerView` wraps `AVPlayerView`
  instead, so the link is real. The film also played on after the preview closed,
  because a closed panel does not make SwiftUI's `onDisappear` fire;
  `MediaPreviewPanel.close()` stops it.
- *Read state.* macOS did not notify about the selected chat while another app
  was in front; Windows marked messages read, and told the sender, in the same
  situation. `ReadingState` on both platforms now asks whether the user could be
  reading.
- *macOS: a clicked notification opened nothing.* It now carries its
  conversation id, and a click that starts the app is held until history loads.
- *Windows: an archived or deleted chat stayed on screen* and threw away what was
  typed. The pane goes back to its empty state, and the composer is emptied only
  when the text was taken.
- *Windows: a pasted or dropped file went to whichever chat was open* once the
  clipboard had been read. The target is noted first. The picker and screenshot
  already did this, and macOS never had the race.
- *Editing lost the unsent draft*: on saving (Windows) and on going from one edit
  to another (macOS). `EditDraft` holds it on both.
- *Pictures.* A tiny file can claim a huge size and cost gigabytes to decode.
  `BoundedImage` / `ImageDecodeLimit` refuse over 120 megapixels and bound the
  rest. A broken picture on Windows left an empty bubble; it is a file bubble now.
- *macOS: Remove Contact erased the history without asking.* Both platforms now
  ask in the same words.
- *macOS: ⌘Z did nothing in the message box.* Undo was never switched on.

**How to apply.** After touching the preview, run `otool -L` on the built binary
and look for AVKit. Measured with ImageIO: a 16,000 × 16,000 GIF took about 2 GB
to make one thumbnail, which is why there is a source limit as well.

**Not checked.** Nobody has clicked through this on a real desktop. On Windows
that covers every view change: the empty state after archiving, focus moving
between apps, paste and drop, and the fallback for a broken picture. On macOS it
covers a film in the packaged app and a clicked notification.
