---
name: Hostile packets and connections
description: 2026-12-30 — what a stranger on the LAN could do to either app with one packet or a handful of connections, how each was closed, and what is still open
type: project
---

**What was wrong.** Found in a code review, not from a user's report. Anybody on
the same network could:

- end the Mac app with one packet holding `-1e999`. `PacketValidator` parsed each
  packet, wrote it out again and decoded the copy; `JSONSerialization` raises an
  Objective-C exception when asked to write an infinity, and `try?` does not
  catch those;
- break the Windows conversation list for good with a date of `1e300`, which was
  saved and threw every time the list was built. An infinite date made every
  later history save fail;
- write a screen-sharing record, or an attachment pointing at any path, into the
  other person's history, by sending text that starts with `__REMOTE__:` or
  `__FILE__:`. On Windows an attachment on `\\host\share` makes Windows sign in to
  that host as soon as the bubble looks at the file;
- create or empty a file outside the inbox through `transfer_id`;
- stop the Mac sending or receiving with about 70 silent connections, which used
  up the shared thread pool;
- put up an error dialog per packet on Windows, with a null file name or a short
  key.

Separately, a Mac that could not bind TCP 54232 at launch looked online and
received nothing until it was restarted.

**Fix.** The rules are in PROTOCOL.md: **Validation Rules**, **Reserved Text
Prefixes**, and the connection limits under **Framing**. `WireValues` and
`MessageBody` hold them in code, once per platform, and
`inbound_packet_vector.json` makes both validators answer the same packets the
same way. Values already saved are repaired as history loads: a bad date reads as
1970, and a forged record shows as the text it was.

**Deliberate.** Every released version sends 32 lowercase hex characters for
`message_id` and `transfer_id`; this was checked over all tags, the Python client
included, before the validators began to insist on it. The space that defuses a
marker is a plain one because released Windows builds skip zero-width characters
when they compare. At a connection limit the quietest connection is hung up and
the new one let in, because a peer coming back online opens one per queued
message.

**How to apply.** New packet type or field: add its cases to the vector first. New
place that reads message text: ask `MessageBody`, and on Windows take a path only
from `AttachmentPath`.

**Still open.** Forged beacons can add any number of peers, because nothing limits
the peer list. A flood of valid packets still reaches the main thread one by one.
A forged attachment that an older version saved from a plain LAN message looks
exactly like a real one: Windows will not open a network path from it, but it
still shows as a file.

**Not checked.** Neither app was run. The Windows coordinator needs a UI thread,
so its use of the connection limits is covered only through the parts it calls. A
long transfer over slow Wi-Fi, and a screen share left still for several minutes,
are worth a look on real machines.
