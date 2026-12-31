---
name: Message delivery
description: 2026-12-30 — messages that were lost, came back, or showed a false status, on both apps and in the relay Worker, and what still needs checking
type: project
---

**Goal.** A message is never silently lost, brought back, or shown with a status
it does not have.

**Causes.** Found by reading the code and reproduced in tests.

- Worker: a mailbox was one KV value, read and written back whole. Stores that
  overlapped lost messages while answering `ok:true` (1 of 5 kept).
- Apps: a message was queued only after its first attempt failed, so quitting
  while it said "Sending" lost it. Edits and deletes were tried once.
- Apps: "via relay" was final, though the copy expires after 72 hours.
- Apps: duplicates were recognised only by looking in history, so a message
  deleted there came back when a second copy arrived.
- Apps: one malformed relay record hid the whole mailbox for three days.
- Windows only: a relay address without `https://` threw where nothing caught it;
  a beacon from the same address did not update name, capabilities or relay
  mailbox; "stopped typing" went to the chat switched to.

**Fix.** One KV key per record in the Worker. In both apps an outbox saved before
the first attempt, one connection per peer in order (`MessagingService`), and
`DeliveredLedger` for ids that have left history. PROTOCOL.md → Text Send and
Cloud Relay Fallback have the rules.

**Decisions worth keeping.**

- A copy that expired is posted again only to a Worker that answers `tracked`.
  The old Worker cannot say it was collected.
- The quote of a relayed reply is in two extra encrypted fields, not in the text,
  because older apps show unknown markers to the user.
- A peer we hear nothing from at all keeps its queue waiting. Dialling its
  remembered address could reach another device.
- `/store` is still open to anybody. Limits contain it; signing stores would need
  a protocol change.

**How to apply.** The Worker is deployed by hand. Either side works with the older
version of the other. Until it is deployed, simultaneous stores can still lose
messages from apps older than this one; the new apps upload one at a time.

**Not checked.** The live Worker and the released apps were not run: both
directions were tested with the old and new code locally. Settings text, the
composer and typing need someone at a real Mac and Windows PC.
