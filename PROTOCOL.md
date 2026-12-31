# LAN Messenger Protocol Specification

Protocol version: 1.1  
Current implementations: macOS Swift/SwiftUI and Windows C#/WinUI 3  
Compatibility target: native clients must remain interoperable with each other
and with any legacy client that implements the version 1.0 packet set.

This file is authoritative for wire format, encryption, validation, and local
persistence compatibility. Update it before or with any behavior change that
crosses a platform boundary.

## Table Of Contents

1. [Design Goals](#design-goals)
2. [Constants](#constants)
3. [Transport](#transport)
4. [Discovery](#discovery)
5. [Presence](#presence)
6. [Framing](#framing)
7. [Packet Fields](#packet-fields)
8. [Packet Types](#packet-types)
9. [Cryptography](#cryptography)
10. [History Format](#history-format)
11. [Config Format](#config-format)
12. [Validation Rules](#validation-rules)
13. [Operational Flows](#operational-flows)
14. [Remote Desktop](#remote-desktop)
15. [Compatibility Notes](#compatibility-notes)

## Design Goals

- Peer-to-peer LAN messaging with no server dependency.
- Zero-config discovery across common home and office networks.
- Cross-platform compatibility between macOS and Windows.
- End-to-end encryption for message text and file chunks.
- Local encrypted history that survives restarts.
- Backward-compatible packet evolution: new optional fields must be safe for
  older clients to ignore.

## Constants

| Name | Value |
|---|---|
| UDP discovery port | `54231` |
| TCP message/file port | `54232` |
| Multicast group | `239.255.42.99` |
| Multicast TTL | `1` |
| Discovery interval | `1.5 s` |
| Peer timeout | macOS UI: `20 s`; Windows UI: `7 s` |
| TCP frame max size | `52_428_800` bytes (`50 MiB`) |
| File chunk plaintext size | `65_536` bytes (`64 KiB`) |
| Max advertised file size | `2 GiB` |
| History cap | `200` messages per peer IP |
| AES-GCM nonce size | `12` bytes |
| AES-GCM tag size | `16` bytes |
| Media frame max size | `4_194_304` bytes (`4 MiB`) |
| Media video fragment size | `16_384` bytes (`16 KiB`) |
| Media session accept window | `10 s` |
| Media reconnect window | `30 s` |

The peer-timeout difference is UI state only. It does not change packet format.

The media constants apply only to the remote-desktop media channel described in
[Remote Desktop](#remote-desktop). They do not affect the JSON frame format.

## Transport

LAN Messenger uses two fixed ports:

- UDP `54231` for discovery datagrams.
- TCP `54232` for all framed message, receipt, typing, and file-transfer packets.

There is no server, rendezvous service, account system, or relay. A peer's
current LAN IP address is learned from discovery or saved contact state.

## Discovery

Discovery packets are raw UTF-8 JSON datagrams sent to UDP port `54231`.
They are never TCP-framed.

### Discovery Targets

Each running client periodically sends the same discovery payload to:

- each interface's directed subnet broadcast address, for example
  `192.168.1.255`;
- multicast group `239.255.42.99`;
- limited broadcast `255.255.255.255`;
- unicast hints such as current peer IPs or saved last-known contact IPs.

Discovery uses every eligible IPv4 interface rather than relying on the OS
default route. This matters on machines with VPN, Ethernet, Wi-Fi, Hyper-V, WSL,
or other virtual adapters.

### Discovery Packet

`discovery`, `discovery_reply`, and `goodbye` all have the same shape:

```json
{
  "type": "discovery",
  "username": "Alice",
  "port": 54232,
  "public_key_b64": "base64-of-32-byte-x25519-public-key",
  "ips": ["192.168.1.42", "10.0.0.5"]
}
```

| Field | Type | Required | Notes |
|---|---|---|---|
| `type` | string | yes | `discovery`, `discovery_reply`, or `goodbye` |
| `username` | string | yes | Sender display name |
| `port` | integer | yes | Sender TCP port, normally `54232` |
| `public_key_b64` | string | yes | Standard base64 of raw 32-byte X25519 public key |
| `ips` | array of strings | yes | Sender's local IPv4 addresses |
| `relay_id_hash` | string | no | SHA-256 hex of the sender's private `relay_id`; used as the cloud-relay mailbox address. Older clients omit this field and must be tolerated by receivers. |
| `caps` | array of strings | no | Optional capability tokens the sender implements, for example `["remote-desktop-v1"]`. Absent means "assume nothing beyond the base protocol". Receivers must tolerate unknown tokens and a missing field. |

A receiver must also tolerate a **malformed** `caps` — a bare string, a number,
an object, a null, or an array with non-string entries — by treating it as
absent, never by rejecting the datagram. A peer with a broken capability field is
still a peer, and dropping its beacon would remove it from the network entirely
over a field that is optional by definition. Receivers should bound what they
retain: discovery is unauthenticated UDP from anyone on the LAN, and the
reference implementations keep at most 16 tokens of at most 64 characters.

`caps` exists because `PacketValidator` drops unknown packet types silently. A
sender that has no way to know whether a peer implements an extension will wait
forever for a reply that is never coming. Advertising the capability turns that
hang into a disabled menu item and an accurate "this peer's version does not
support it" message. Add a token here when an extension needs to be negotiated
before first use; do not add one for extensions that degrade safely, such as
`reply_to_*`.

### Discovery Reply

When a client receives `discovery`, it sends exactly one `discovery_reply` back
to `{source_ip}:54231` over UDP. Do not send discovery replies to TCP port
`54232`. Do not reply to `discovery_reply` or `goodbye`; replying to either
creates a ping-pong loop or contradicts the departure.

### Goodbye

A `goodbye` is a departure announcement. A client emits it when it is leaving
the LAN — clean quit, system sleep/suspend, or local network loss — so peers can
mark it offline immediately instead of waiting out the silence timeout. It is
sent to the same targets as a beacon (subnet broadcast, multicast, limited
broadcast, and unicast hints), repeated a few times because UDP is lossy and it
is a one-shot signal.

Receivers must:

- never reply to a `goodbye`;
- never treat it as a heartbeat (it must not refresh `last_seen`);
- mark the peer identified by `public_key_b64` offline at once.

`goodbye` is additive and optional. Clients that predate it simply drop the
packet (their validator rejects unknown types) and fall back to the silence
timeout — graceful degradation, never a failure.

### Self Suppression

Drop discovery packets if:

- source IP is one of this machine's current local IPv4 addresses;
- `public_key_b64` equals this client's public key;
- `public_key_b64` is empty or malformed;
- `type` is not one of `discovery`, `discovery_reply`, or `goodbye`.

## Presence

Online/offline status is LAN-local and derived from a per-peer state machine, not
a single timestamp comparison. The cloud relay carries messages only and plays no
part in presence.

Inputs:

- **Heartbeat** — a `discovery`, `discovery_reply`, or any inbound TCP packet
  from a peer refreshes its `last_seen` and marks it online.
- **Goodbye** — marks the peer offline immediately.
- **Liveness probe** — when a peer goes quiet, the observer unicasts a
  `discovery` to each address the peer has advertised (its `ips`) to reconfirm it
  before declaring it offline.
- **Outbound reachability** (Windows) — a successful outbound TCP send (message
  or file) to a peer's live address refreshes that peer's `last_seen`, same as
  an inbound heartbeat, so a peer we are talking to stays online between its own
  beacons. It refreshes the key the send was addressed to, and only while that
  key is still recorded at the address that answered — never "whoever is at
  this IP".
- **Authenticated traffic** — a fresh `text` or a received file that decrypts
  under a key marks that key online at the packet's source address if it was
  not already online elsewhere. This is how a peer whose beacons never reach
  this machine (discovery reception firewalled, a virtual adapter confusing the
  network-profile classification) becomes reachable.
- **Address handover** — when discovery places a key at an address another
  online peer was recorded at, that other peer is marked offline: an address
  belongs to one device at a time.
- Unencrypted inbound TCP packets (typing, receipts) refresh a peer only when
  they come from an address that key is known at; see Conversation Identity.

State, evaluated about once per second against `now - last_seen`:

| Age since last_seen | State | Behavior |
|---|---|---|
| `< 5 s` | Online | healthy |
| `5 s – 12 s` | Online (probing) | still shown online; unicast probe each tick |
| `≥ 12 s` | Offline | gray |

The probing window is what lets the offline timeout be short without flicker: a
quiet peer is actively reconfirmed rather than passively assumed dead the instant
a few beacons are lost. The 1.5 s beacon interval gives roughly three beacons of
slack before probing begins.

Peers are retained in memory after they go offline (their public key is needed to
queue/relay messages); presence is an explicit field on the record. Non-contact
peers that stay offline for more than five minutes are pruned. Losing the local
network marks every peer offline at once; regaining it triggers an immediate
beacon and relay drain. Timeouts are local policy — each client may choose its
own and they carry no wire dependency.

## Framing

All TCP packets use the same length-prefixed frame:

```text
+-----------------------------+---------------------------+
| 4-byte uint32 big-endian len | UTF-8 JSON body           |
+-----------------------------+---------------------------+
```

Rules:

- Length is an unsigned 32-bit integer in network byte order.
- Body is exactly `length` bytes of UTF-8 JSON.
- Reject and close on length `<= 0` or `> 50 MiB`.
- The length is only a claim. Grow the read buffer as bytes arrive; never
  allocate `length` bytes up front.
- One logical packet equals one frame.
- No multiplexing or stream-level compression exists.

Limits on inbound connections (receiver policy; nothing is announced):

| Limit | Value |
|---|---|
| Open JSON connections | `128` in all, `64` from one address |
| Idle connection | closed after `30 s` (macOS) or `60 s` (Windows) without data |
| Time for one frame to arrive | `60 s` plus `1 s` per 64 KiB of its length |
| Frames over `1 MiB` being read at once | `4` in all, `2` from one address |

At a limit the new connection is accepted and the one that has gone longest
without a complete frame is closed: the address's own at its limit, otherwise
one from whichever address holds the most. A connection upgraded by
`media_attach` is no longer counted and has none of these timeouts. A sender must
therefore be ready to open a new connection for its next packet, as every
released client is.

## Packet Fields

Most TCP packets include:

| Field | Type | Notes |
|---|---|---|
| `type` | string | Packet discriminator |
| `sender` | string | Display name |
| `sender_public_key_b64` | string | Standard base64 raw X25519 public key |
| `port` | integer | Sender's TCP port |

Discovery uses `public_key_b64` rather than `sender_public_key_b64`.

All four are required in every TCP packet, and so is every field a packet type
lists as required: present, of the stated type, and not `null`. See
**Validation Rules** for the accepted ranges.

## Packet Types

### text

Encrypted text message.

```json
{
  "type": "text",
  "message_id": "a3f1b2c4d5e6f7a8b9c0d1e2f3a4b5c6",
  "timestamp": 1715000000.123,
  "sender": "Alice",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232,
  "nonce": "base64-12-byte-nonce",
  "ciphertext": "base64-ciphertext-plus-tag",
  "reply_to_message_id": "optional-32-hex-message-id",
  "reply_to_preview": "optional preview",
  "reply_to_sender": "optional sender label"
}
```

| Field | Type | Required | Notes |
|---|---|---|---|
| `message_id` | string | yes | 32 lowercase hex chars, no dashes |
| `timestamp` | number | yes | Unix epoch seconds |
| `nonce` | string | yes | Base64 of 12 bytes |
| `ciphertext` | string | yes | Base64 of AES-GCM ciphertext plus 16-byte tag |
| `reply_to_message_id` | string | no | Native reply extension |
| `reply_to_preview` | string | no | Native reply extension, unencrypted metadata |
| `reply_to_sender` | string | no | Native reply extension, unencrypted metadata |

AAD: raw UTF-8 bytes of `message_id`.  
Plaintext: UTF-8 message text.

Plaintext is what a person typed and nothing else. History marks the app's own
records with a prefix in the same field, so a receiver must not store text that
begins with one as it stands. See **Reserved Text Prefixes**.

On successful decrypt, the receiver appends history and sends `sent_receipt`.
When the user opens the conversation, the receiver sends `read_receipt` for
incoming unread messages.

Senders may legitimately re-send the same `text` packet (queue retries after a
transient TCP failure, or a lost `sent_receipt`). Receivers SHOULD treat a
`message_id` that already exists in the conversation's history as a duplicate:
do not append it again, but do re-send `sent_receipt` — a re-send implies the
sender never saw the first acknowledgement. Both native clients implement this;
a future client without duplicate suppression may show a retried message twice.

History alone is not enough to recognise a duplicate, because a message can leave
it: deleted here, its conversation deleted, or pushed out by the 200-entry cap.
Both clients note the id of an incoming message as it leaves, in
`delivered.json` beside the history file (`{"<peer key>": {"ids": [...], "at":
<unix seconds>}}`, 1,000 ids per peer, 500 peers), and treat an id found there as
a duplicate too. The id of a `delete_message` that names an unknown message is
noted the same way, so a delete that overtakes its message still wins.

### typing

Unencrypted typing indicator.

```json
{
  "type": "typing",
  "active": true,
  "sender": "Alice",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232
}
```

| Field | Type | Required | Notes |
|---|---|---|---|
| `active` | boolean | yes | `true` when typing, `false` when stopped |

Clients throttle repeated `active=true` sends to avoid flooding.

A sender repeats `active: true` at least every 6 seconds while the user types.
`active: false` can be lost like any packet, so a receiver ends the indicator by
itself 10 seconds after the last `active: true`.

### sent_receipt

Unencrypted delivery acknowledgement from receiver to sender.

```json
{
  "type": "sent_receipt",
  "message_id": "a3f1b2c4d5e6f7a8b9c0d1e2f3a4b5c6",
  "sender": "Alice",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232
}
```

`sent_receipt` means the receiver successfully decrypted the original `text`
packet. UI maps this to `Delivered`.

### read_receipt

Same shape as `sent_receipt`, but `type` is `read_receipt`.

`read_receipt` means the receiver opened/read the conversation. UI maps this to
`Read`. Clients should send it once per incoming message and persist
`read_receipt_sent` to avoid duplicate receipts after restart.

### delete_message

Unencrypted "delete for everyone" notice. Same shape as `sent_receipt`.

```json
{
  "type": "delete_message",
  "message_id": "a3f1b2c4d5e6f7a8b9c0d1e2f3a4b5c6",
  "sender": "Alice",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232
}
```

A sender may only request deletion of their own outgoing messages. On
receipt, the recipient marks the matching history entry as deleted: it clears
`text` and any reply preview fields and sets `deleted` to `true`, leaving a
"this message was deleted" placeholder in the UI. `delete_message` carries no
message content, so it is sent unencrypted.

A receiver applies it only to an entry that is **incoming from that peer** —
the same gate `edit_message` uses, and for the same reason: the peer knows the
`message_id` of every message we sent them, so a `delete_message` naming one of
our own outgoing messages must be refused rather than allowed to blank what we
said.

Like an edit, a delete is kept in `pending_controls` until a LAN write succeeds,
and is carried by a relay control record while the peer is away.
"Delete for me" (removing a message only from the local copy of a
conversation) is a local-only operation and never sends a packet.

### edit_message

Encrypted replacement text for a message the sender already sent. Shaped like a
`text` packet, but `message_id` is the id of the **original** message rather
than a new one.

```json
{
  "type": "edit_message",
  "message_id": "a3f1b2c4d5e6f7a8b9c0d1e2f3a4b5c6",
  "timestamp": 1715000123.456,
  "sender": "Alice",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232,
  "nonce": "base64-12-byte-nonce",
  "ciphertext": "base64-ciphertext-plus-tag"
}
```

`timestamp` is when the edit was made, not when the original was sent; the
original's timestamp is left untouched so the message keeps its place in the
thread. Encryption is identical to `text` — X25519/HKDF/AES-GCM with the AAD set
to the raw UTF-8 `message_id`, which here is the original message's id.

A receiver applies the edit only to an entry that is **incoming from that
peer**. This is a security rule, not a tidiness one: the peer already knows the
`message_id` of every message we sent them, so an `edit_message` naming one of
our own outgoing messages must be rejected rather than allowed to rewrite what
we said. Attachments (`text` values with the `__FILE__:` prefix) and messages
already marked `deleted` are never editable. An `edit_message` for an unknown
`message_id` is dropped. Edits can arrive out of order (one waits in the relay
mailbox while a later one is written over the LAN), so an edit applies only if
its `timestamp` is finite and later than the entry's `edited_at`. A sender makes
each edit's timestamp later than the previous one even if its clock was set back.

On success the entry's `text` is replaced and `edited` / `edited_at` are set.
Reply metadata on the original is left as-is — an edit changes the body, not
what the message was replying to.

An edit is saved in `pending_controls` before it is sent and stays there until a
LAN write succeeds, across restarts. While the peer is away it is also carried
through the cloud relay as a control record (see Relay Control Records). Only the
last change to a message is kept: a newer edit replaces a waiting one, and a
delete replaces them all. An original still in the sender's pending-message queue
is rewritten in place as well, so the superseded text is not what gets delivered.

Clients that do not implement `edit_message` reject it as an unknown type and
keep showing the original text, which stays consistent with what was sent.

### file_start

Starts an encrypted file transfer. Metadata is not encrypted.

```json
{
  "type": "file_start",
  "transfer_id": "c1d2e3f4a5b6c7d8e9f0a1b2c3d4e5f6",
  "filename": "photo.jpg",
  "size": 1048576,
  "sender": "Alice",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232
}
```

| Field | Type | Required | Notes |
|---|---|---|---|
| `transfer_id` | string | yes | 32 lowercase hex chars, no dashes |
| `filename` | string | yes | Receiver sanitizes before writing |
| `size` | integer | yes | Exact total of plaintext bytes, `0..2 GiB` |

A sender opens the file before it sends `file_start`, and announces the size of
the file it opened. A folder, a missing or unreadable file, and anything over
2 GiB (2,147,483,648 bytes) is refused on the sending side: a receiver drops
such a `file_start` without an answer.

A `file_start` for a transfer that is already arriving on the same address is
ignored.

Receiver creates:

```text
{inbox_dir}/{transfer_id}_{sanitized_filename}.part
```

### file_chunk

Encrypted chunk for the active transfer.

```json
{
  "type": "file_chunk",
  "transfer_id": "c1d2e3f4a5b6c7d8e9f0a1b2c3d4e5f6",
  "sender": "Alice",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232,
  "nonce": "base64-12-byte-nonce",
  "ciphertext": "base64-ciphertext-plus-tag"
}
```

AAD: raw UTF-8 bytes of `transfer_id`.  
Plaintext: up to 64 KiB of file bytes.

Chunks do not carry sequence numbers. Receivers must preserve TCP arrival order
while decrypting and writing. The current macOS app uses a serial dispatch queue;
the Windows app uses a per-transfer channel with a single reader.

A chunk that would take the total past `size`, does not decrypt, or cannot be
written ends the transfer. Later chunks are ignored.

### file_end

Completes a file transfer.

```json
{
  "type": "file_end",
  "transfer_id": "c1d2e3f4a5b6c7d8e9f0a1b2c3d4e5f6",
  "sender": "Alice",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232
}
```

The receiver finalizes only when it has written exactly `size` bytes. Otherwise,
and whenever the connection ends before `file_end`, it deletes the temp file,
says in the conversation that the file did not arrive, and sends **no**
`sent_receipt`. That missing receipt is all the sender is told: there is no
packet for a failed transfer. The failure is shown only when a chunk has proved
the sender's key by decrypting, or when the connection came from an address that
key is known at. `file_start` itself is an unauthenticated claim.

After `file_end` the sender half-closes the connection and waits for the
receiver to close it. Every released version reads to the end of the stream and
then closes, so this shows that everything was read, though not that it was
saved. If the connection breaks earlier, the file goes back to the queue and is
sent again **under a new `transfer_id`**: Windows up to 2.2.5 keeps the temp
file of an interrupted transfer open, and silently drops a second one of the
same name.

The receiver closes the temp file and renames it to a deduplicated final path.
If `photo.jpg` exists, try `photo_1.jpg` through `photo_999.jpg`, then use an
8-hex fallback suffix.

### remote_invite

Offers a remote-desktop session. Sent by the peer that wants to view, which the
handshake calls the **initiator**. See [Remote Desktop](#remote-desktop).

```json
{
  "type": "remote_invite",
  "session_id": "9f2c4a6e8b0d1f3a5c7e9b1d3f5a7c9e",
  "sender": "Alice",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232,
  "nonce": "base64-12-byte-nonce",
  "ciphertext": "base64-ciphertext-plus-tag"
}
```

`session_id` is a 32-character lowercase hex value with the same shape as
`message_id`. It is plaintext because the receiver needs it to look up the
session before it can decrypt anything.

The ciphertext is an encrypted JSON body, sealed with the ordinary session key
(X25519/HKDF/AES-GCM, `info = "lan-messenger"`) and AAD set to the raw UTF-8
`session_id`:

```json
{
  "eph_pub_b64": "base64-32-byte-ephemeral-x25519-public-key",
  "params": { "protocol": 1, "video": "h264", "displays": 2 }
}
```

Sealing the ephemeral key rather than sending it in the clear does not stop an
attacker who cannot complete the triple DH anyway; it hardens against
unauthenticated peers making a host do X25519 work, and it authenticates
`params` for free. `params` is canonicalized into the handshake transcript, so a
field added here later cannot be silently downgraded by a man in the middle.

An invite from a peer that is not a saved contact must be dropped without a
prompt. An invite arriving while the receiver already has a live or pending
session with that peer must be declined with `reason: "busy"`.

"Live or pending" is judged again when the user presses Allow, not only when the
invite arrives: a second prompt can be answered while the first one's session is
running. A client shares one session at a time, with one peer.

### remote_accept

Grants a `remote_invite`. The sender of this packet is the **responder** — the
host whose screen will be shared.

```json
{
  "type": "remote_accept",
  "session_id": "9f2c4a6e8b0d1f3a5c7e9b1d3f5a7c9e",
  "sender": "Bob",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232,
  "nonce": "base64-12-byte-nonce",
  "ciphertext": "base64-ciphertext-plus-tag"
}
```

The sealed body mirrors the invite and carries the responder's ephemeral key
plus the parameters it actually agreed to:

```json
{
  "eph_pub_b64": "base64-32-byte-ephemeral-x25519-public-key",
  "params": { "protocol": 1, "video": "h264", "display": 0 }
}
```

Accepting grants **viewing only**. Input control is a separate escalation the
host approves later, over the media channel's control sub-channel — never
implied by `remote_accept`.

After sending this, the host opens a ~10 s window in which it will honour
exactly one `media_attach` bearing this `session_id`.

### remote_decline

Refuses an invite, or reports that a session could not be set up.

```json
{
  "type": "remote_decline",
  "session_id": "9f2c4a6e8b0d1f3a5c7e9b1d3f5a7c9e",
  "reason": "declined",
  "sender": "Bob",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232
}
```

`reason` is an unencrypted, machine-readable token: `declined`, `busy`,
`unsupported`, `disabled`, `no_encoder`, or `timeout`. Receivers must tolerate
unknown values and show a generic message. Nothing here is sensitive — the
initiator already knows it asked.

Sending `declined` for a policy refusal and `disabled` for "the feature is
switched off" leaks slightly more than a single opaque token, and that is the
intended trade: a user who has switched the feature off wants their peer to be
told that, not left guessing.

### remote_end

Terminates a session from either side, at any point, including before the media
channel is attached.

```json
{
  "type": "remote_end",
  "session_id": "9f2c4a6e8b0d1f3a5c7e9b1d3f5a7c9e",
  "reason": "user_stopped",
  "sender": "Alice",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232
}
```

`reason` tokens: `user_stopped`, `idle_timeout`, `screen_locked`, `app_quit`,
`error`. This is best-effort — one TCP write, no retry. Both sides must also
tear down on socket close alone, because a crashing peer never sends it. It is
sent over TCP 54232 rather than the media channel precisely so it still works
when the media channel is what broke.

`remote_end` is never queued for offline delivery and never goes through the
cloud relay. A session that is not live has nothing to end.

An inviter that gives up sends `remote_end` for a session the receiver may still
be asking its user about. The receiver closes that prompt and sends nothing back.
The packet is not encrypted, so it closes a prompt only when both the key and the
source address are the ones the invite came from.

### media_attach

The first and only JSON frame on a connection that is about to become a media
channel. See [Media Channel Attach](#media-channel-attach).

```json
{
  "type": "media_attach",
  "session_id": "9f2c4a6e8b0d1f3a5c7e9b1d3f5a7c9e",
  "sender": "Alice",
  "sender_public_key_b64": "base64-public-key",
  "port": 54232
}
```

On acceptance the socket leaves the JSON frame loop permanently and speaks the
binary media framing for the rest of its life. A `media_attach` whose
`session_id` does not match an open accept window is dropped and the connection
closed.

## Cryptography

### Key Agreement

Each client owns a persistent X25519 keypair.

- macOS stores the raw private key in Keychain service
  `com.dave.lanmessenger`, account `privateKey`.
- Windows stores the raw private key encrypted with DPAPI at
  `%APPDATA%\LanMessenger\private.key.dpapi`.

A new keypair is created only when the store says that none exists. A key that
is there but cannot be read (locked, denied, damaged) is left untouched and the
app does not start without it: a stand-in key is a different person to every
contact, and cannot decrypt the history.

Public keys are sent as standard RFC 4648 base64 of the raw 32-byte X25519
public key.

### Session Key Derivation

For message and file content:

```text
shared_secret = X25519(my_private, peer_public)
session_key = HKDF-SHA256(
  ikm = shared_secret,
  salt = empty bytes,
  info = "lan-messenger",
  length = 32
)
```

The empty salt is intentional. Do not replace it with a random salt unless the
packet format is versioned to carry that salt.

### Message/File Encryption

```text
nonce = random 12 bytes
sealed = AES-256-GCM(session_key, nonce, plaintext, aad)
wire_ciphertext = ciphertext || 16-byte tag
```

Transmit:

- `nonce`: base64(nonce)
- `ciphertext`: base64(wire_ciphertext)

### History Key Derivation

Local history encryption does not use peer key agreement.

```text
history_key = HKDF-SHA256(
  ikm = raw 32-byte local private key,
  salt = empty bytes,
  info = "lan-messenger-history",
  length = 32
)
```

History AAD: raw UTF-8 bytes of `history-v1`.

## History Format

History is stored as encrypted JSON at:

- macOS: `~/Library/Application Support/LanMessenger/history.enc`
- Windows: `%APPDATA%\LanMessenger\history.enc`

How this file and the config are loaded, backed up and replaced is under
**Local File Safety**. An entry that does not decode is left out on its own; the
rest of the history loads.

Outer encrypted file:

```json
{
  "nonce": "base64-12-byte-nonce",
  "ciphertext": "base64-ciphertext-plus-tag"
}
```

Inner plaintext JSON:

```json
{
  "zKr1Wt0q9Cq9b3Gm1vXl4c5f0YdS6UeQp2Hn8mJ7aB4=": [
    {
      "sender": "Alice",
      "text": "Hello",
      "incoming": true,
      "timestamp": 1715000000.123,
      "message_id": "a3f1b2c4d5e6f7a8b9c0d1e2f3a4b5c6",
      "status": "",
      "read_receipt_sent": false,
      "reply_to_message_id": null,
      "reply_to_preview": null,
      "reply_to_sender": null,
      "deleted": false,
      "edited": false,
      "edited_at": null,
      "read_receipt_owed": false
    }
  ]
}
```

Rules:

- Top-level keys are **conversation ids**, and a conversation id is the peer's
  **identity key** — the base64 X25519 public key its contact entry is pinned
  by (44 characters, decoding to 32 bytes). Never the peer's address: DHCP hands
  the same LAN addresses to different machines, so a thread filed by address is
  eventually filed under somebody else. See **Conversation Identity** below.
- The one other form is `ip:<address>`: history written by an older client
  under an address that migration could not attribute to exactly one contact.
  It is readable and deletable, never writable — there is no key to encrypt a
  reply to, and choosing one by address is the mistake the key exists to avoid.
- Each peer list is capped to 200 entries.
- File messages are represented as `text` values prefixed with `__FILE__:`, and
  screen-sharing records with `__REMOTE__:`. See **Reserved Text Prefixes**.
- `timestamp` and `edited_at` must be dates the validation rules accept. A stored
  value that is not (older clients saved whatever a peer sent) reads as `0`, or
  as absent for `edited_at`, so that one entry can neither stop the thread being
  shown nor stop the file being saved.
- Reply fields are optional and must decode cleanly if absent.
- Status strings are UI lifecycle values: `Sending`, `Queued`, `Sent`,
  `Delivered`, `Read`, `Failed`, or empty for incoming/no-status.
- `deleted` is optional and defaults to `false` when absent (back-compat with
  older history files). When `true`, `text` and reply preview fields are
  cleared and the UI renders a "this message was deleted" placeholder.
- `file_error` is an optional string on attachment entries whose file was not
  sent or did not arrive: the reason, as the bubble shows it. `status` is then
  `Failed`. Older clients ignore it.
- `edited` is optional and defaults to `false`; `edited_at` is optional and is
  the Unix timestamp of the most recent edit. Both must decode cleanly when
  absent. `timestamp` continues to hold the original send time, so an edited
  message keeps its position in the thread. When `edited` is `true` the UI
  appends an "(edited)" marker; only the latest text is retained — history
  keeps no revision list.
- `read_receipt_owed` is optional and defaults to `false`. It is set on an
  incoming message that was read here while its sender could not be told, and
  cleared when the `read_receipt` is written. `read_receipt_sent` keeps its
  meaning of "read here".

### Reserved Text Prefixes

`__FILE__:`, `__REMOTE__:` and, in relay plaintext, `__CTRL__:` mark records the
app wrote itself. They are compared by exact code units, never by culture or by
grapheme.

- Text from a peer that begins with one gets a single leading space before it is
  stored or shown. This applies to `text`, `edit_message`, relayed messages,
  relayed edits, `reply_to_preview` and `reply_to_sender`. The relay's own
  `__CTRL__:` record is recognised first.
- Text the user types or edits gets the same space before it is stored and sent,
  so an older peer is protected too. The space is a plain U+0020 because released
  Windows builds compare prefixes in a way that skips zero-width characters.
- Received text is cut after 262,144 UTF-16 code units, with a line saying so,
  and the reply preview and sender after 512.
- On load, a stored record this app cannot have written is given the space as
  well: `__REMOTE__:` on an entry that is incoming or has a `message_id`, and
  `__FILE__:` on an entry that was edited, or is incoming and was relayed or sent
  as a reply. A forged attachment saved from a plain LAN message cannot be told
  from a real one, so Windows also ignores an incoming attachment's path unless
  it is on a drive letter or inside the inbox folder.

### Conversation Identity

Every per-conversation structure is keyed by conversation id: the history map
above, `archived_conversations` and `hidden_conversations` in config, and each
client's in-memory selection, drafts, typing indicators and transfer banners.
An address is looked up only at the moment something is sent, from the live
discovery record for that key, and a peer that is not online has no address:
its message is queued (and relayed when the relay is configured) rather than
dialled at an address remembered from earlier, which may since have been given
to another device. That other device would accept the TCP write, fail to
decrypt, and send no receipt — the message would read "Sent" and be lost.

Filing follows from what proves a sender:

- `text`, `edit_message`, `file_chunk` and relay messages are encrypted, so
  opening them under `sender_public_key_b64` proves the key; they are filed
  under it from any address. A fresh `text` that opens also tells the receiver
  where that device is now, so a peer whose beacons never arrive can still be
  answered.
- `typing`, `sent_receipt`, `read_receipt` and `delete_message` are not
  encrypted: their `sender_public_key_b64` is a claim. They are accepted only
  from an address that key is known at — its discovered address or one it has
  advertised in `ips`, or, for a peer not seen this session, its contact's
  `last_ip`. That keeps them exactly as hard to forge as when history was keyed
  by source address.
- An incoming file whose chunks do not all decrypt is discarded, not
  finalized; a file with no chunks at all proves nothing and is accepted only
  from an address the key is known at.

A duplicate `text` (a retry whose receipt was lost) is detected after
decryption, so a forged packet naming a real `message_id` is never answered
with a receipt.

**Migration.** History, `archived_conversations` and `hidden_conversations`
written by older clients are re-filed once, when history loads, and saved back
only if anything moved. The rule for each name, in order:

1. A key is already an id; an `ip:` id is already migrated.
2. An address that **exactly one** saved contact has as its `last_ip` becomes
   that contact's key.
3. `relay-<8 chars>` — the placeholder older clients used for a relay message
   from a peer never met on the LAN — becomes the one saved contact whose key
   starts with those characters. If none does, it is kept as
   `ip:relay-<8 chars>` and re-filed under the key when a peer with that prefix
   is next discovered; the relay copies were authenticated by decryption, so
   the prefix match is not a guess.
4. Anything else becomes `ip:<address>`. Ambiguity is never resolved by
   guessing: two contacts recorded at one address is the very collision this
   exists to end.

Buckets that land on the same id are merged: de-duplicated by `message_id`
(first copy wins; entries without one are all kept), sorted by `timestamp`
(stable), capped to 200. A bucket that is the only source for its id is kept
exactly as it was. The migration is idempotent and changes no field inside an
entry, so the file shape is unchanged. Both platforms must produce identical
ids; `peer_id_vector.json` (in both test directories) pins the rules.

## Local File Safety

The same rules hold for `config.json` and `history.enc` on both platforms
(`SafeFile.swift` / `SafeFile.cs`). The file formats are unchanged, and older
versions ignore the extra files.

- **Missing is not unreadable.** Only a file that is not there, with no backup
  beside it, means a first run.
- A file that is there but cannot be opened is tried again for about 1.5 seconds.
  If it still cannot be opened, the app does not start and changes nothing.
  Nothing is ever saved over data that was not loaded.
- A file that opens but does not decode is copied to
  `<name>.unreadable-yyyyMMdd-HHmmss`, and `<name>.bak` is loaded instead. Five
  such copies are kept per file, always including the oldest and the newest.
- Every save writes `<name>.tmp`, flushes it to disk and renames it over the
  file, then does the same for `<name>.bak`. A failed write leaves the previous
  file in place and is logged.
- Damage inside a readable file costs only the damaged field, contact, queued
  item or history entry. The original is kept as above.

## Config Format

Config is plain JSON, but private keys are not stored there.

macOS path:

```text
~/Library/Application Support/LanMessenger/config.json
```

Windows path:

```text
%APPDATA%\LanMessenger\config.json
```

Fields used by one or both platforms:

| Field | Type | Notes |
|---|---|---|
| `username` | string | Local display name |
| `contacts` | array | Saved contacts by public key |
| `hidden_conversations` | array of strings | Peer IPs hidden after delete |
| `archived_conversations` | array of strings | Peer IPs in archive |
| `pending_messages` | array | Every text not yet confirmed sent |
| `pending_controls` | array | Edits and deletes the peer has not been given |
| `pending_files` | array | Outgoing files not sent yet, whether or not the peer is online |
| `update_server_url` | string | Legacy/custom update source field |
| `update_repo` | string | GitHub repo used by native update checks |
| `last_update_check` | number | Unix seconds |
| `inbox_dir` | string | Empty means platform default |
| `photo_b64` | string | Optional per-contact avatar image |
| `hide_from_dock` | boolean | macOS only |
| `launch_at_login` | boolean | macOS only |
| `start_in_tray` | boolean | Windows only |
| `close_to_tray` | boolean | Windows only |
| `python_import_pending` | boolean | Optional, written only when true: the offer to import the Python app's identity has not been answered yet |

Contacts:

```json
{
  "public_key_b64": "base64-public-key",
  "username": "Alice",
  "last_ip": "192.168.1.42",
  "photo_b64": "optional-base64-image"
}
```

Pending messages:

```json
{
  "message_id": "32-hex-id",
  "peer_public_key_b64": "base64-public-key",
  "peer_username": "Alice",
  "text": "Message to retry",
  "timestamp": 1715000000.123,
  "relay_stored": true,
  "relay_copy": {"at": 1715000001.5, "url": "https://relay.example/", "tracked": true},
  "reply_to_message_id": "optional-32-hex-id",
  "reply_to_preview": "optional",
  "reply_to_sender": "optional"
}
```

`relay_copy` is the last upload: when, to which relay, and whether that Worker
remembers collected messages. All fields from `relay_stored` down are optional.

Pending controls:

```json
{
  "record_id": "32-hex-id of its relay record",
  "peer_public_key_b64": "base64-public-key",
  "op": "edit",
  "target": "32-hex-id of the message it changes",
  "text": "New text (edit only)",
  "at": 1715000123.456,
  "relay_stored": false,
  "relay_copy": null
}
```

Pending files:

```json
{
  "file_path": "/path/to/file",
  "peer_public_key_b64": "base64-public-key",
  "peer_username": "Alice",
  "timestamp": 1715000000.123,
  "transfer_id": "32-hex-id"
}
```

`transfer_id` is optional. It is the id the file will be sent under and the
`message_id` of its bubble. Entries queued by Windows 2.2.5, macOS 2.2.2 and
earlier have none and are given one at startup. An entry is removed when the file
has been sent, can never be sent, or is deleted by the user, not when sending
starts.

## Validation Rules

Drop packets that violate these rules:

| Condition | Action |
|---|---|
| Missing `type` | Drop |
| Unknown `type` | Drop |
| A required field is missing, `null` or of the wrong type | Drop |
| Sender public key equals own key | Drop |
| Sender public key is not base64 of exactly 32 bytes | Drop |
| Sender name longer than 1024 UTF-16 code units | Drop |
| `port` outside `0`–`65535` | Drop |
| `message_id`, `transfer_id` or `session_id` is not 32 lowercase hex characters | Drop |
| `timestamp` below `0`, above `4102444800` (1 January 2100), or not finite | Drop |
| `reply_to_message_id` is not 32 lowercase hex characters | Ignore the field |
| Discovery source IP is one of own local IPs | Drop |
| Base64 nonce does not decode to exactly 12 bytes | Drop |
| TCP frame length is `<= 0` or `> 50 MiB` | Close connection/drop |
| `file_start.size < 0` or `> 2 GiB` | Drop |
| Decryption/authentication fails | Drop content; do not send receipt |
| Malformed JSON | Drop frame/datagram |
| `remote_invite` from a peer that is not a saved contact | Drop without prompting |
| `remote_invite` while a session with that peer is live or pending | Decline with `busy` |
| `media_attach` with no matching open accept window | Drop and close connection |
| Media frame length is `<= 0` or `> 4 MiB` | Close connection; do not allocate |
| Media frame sequence is not strictly greater than the last accepted | Drop and close connection |
| Media frame on the input sub-channel before `control_grant` | Drop |
| Media frame with a reserved `flags` bit set | Ignore the bit; do not reject |
| Key confirmation (`hello`) mismatch | Close connection; do not retry with the same keys |

`inbound_packet_vector.json`, in both test directories, holds a packet for each
of the rules on JSON packets with the answer both platforms must give.

A relay record is not a packet and cannot be refused the same way, because it is
the only copy of the message. One that does not decode or has no valid
`message_id` is skipped, without holding back the others. One whose `timestamp`
is out of range is kept and dated on arrival; the same applies to `at` in a
control record.

Validate the bytes that arrived. Do not parse, re-encode and decode again: JSON
numbers such as `-1e999` parse to an infinity that cannot be written back.

Filename sanitization:

- macOS follows POSIX behavior: split on `/`, trim whitespace, remove null bytes,
  default to `file`.
- Windows follows Windows behavior: treat both `/` and `\` as separators, trim
  whitespace, remove null bytes, default to `file`.
- Windows then makes the name one it can save (`WindowsFileName`): `<>:"/\|?*`
  and control characters become `_`, trailing dots and spaces are dropped, a
  reserved device name such as `CON` or `NUL.txt` gets a leading `_`, and the
  name is cut to 217 characters, keeping its extension. All of these are
  ordinary names on a Mac. macOS does none of this.

Do not write a sender-supplied path directly to disk. The temp file
`{transfer_id}_{filename}.part` is refused if it would not lie directly inside
the inbox folder.

## Operational Flows

### Text Send

```text
UI -> AppModel -> MessagingService
  -> save to pending_messages
  -> append outgoing history status=Sending
  -> one-shot TCP frame, encrypted once the connection is open
  -> success: status Sent, removed from pending_messages
  -> failure: status Queued, kept
```

The message is saved **before** the first attempt, so quitting while it says
"Sending" cannot lose it. A frame is built only after its connection is open: a
message deleted meanwhile is not written, and an edited one goes out as edited.

Each peer has one queue and one connection at a time: messages oldest first, then
edits and deletes, then read receipts owed. It is worked off when something is
added, on every beacon, and whenever a packet proves where the peer is. After a
failure the peer is left alone for 10 seconds. An address is looked up for the
peer's key at every attempt and never remembered.

A write counts as delivered when the peer closes the connection normally or is
merely slow (1 second); a reset means it was dropped unread and is a failure.

At launch, a message still saying "Sending" becomes "Queued" if it is pending and
"Failed" if it is not (clients before this rule did not save it first).

#### Cloud Relay Fallback

If the sender knows the peer's `relay_id_hash` and the peer is not on the LAN, or
its last LAN attempt failed, pending messages and controls are also posted to the
cloud relay Worker, one at a time and in order. A control waits until its message
has been uploaded.

"Via relay" means a copy is waiting there **now**. The message stays pending until
a receipt arrives or a LAN write succeeds:

| Worker's answer | Client |
|---|---|
| `{"ok":true}` | Shows "via relay"; does not upload it again while the copy lasts |
| `… "tracked":true` | The same, and an expired copy may be posted again |
| `… "collected":true` | The recipient has already taken it: status Sent, no longer pending |
| 400, 413 | Not taken in this form; next try in a day |
| 429 | Mailbox full; retried after 30 s, doubling up to 30 min |
| anything else | Retried after 30 s, doubling up to 5 min |

A copy is gone after 72 hours, or when the relay address changes. "Via relay" is
then taken back and the message is posted again under the same id, once per
expired copy and for at most 30 days, but only to a Worker that answered
`tracked`, or to a different relay. An older Worker cannot say whether the first
copy was collected, so posting again could bring back a message its reader has
deleted; there the message simply stays queued for the LAN.

The relay address must be `https://` with a host and no user, query or fragment.
Clients refuse to save anything else and say so; a path is kept.

When any client starts up, it fetches its own pending messages from the Worker:

```
App start -> RelayClient.fetchPending(relay_id)
  -> Worker verifies SHA256(relay_id) == relay_id_hash
  -> returns stored ciphertext blobs
  -> MessagingService decrypts each (same AES-GCM path as LAN delivery)
  -> RelayClient.delete(message_id) to clean up
```

Relay messages are filed under the sender's identity key — the key they
decrypted under — and a delivery receipt is sent only if that key is online on
the LAN right now. A record is decrypted **before** it is compared with anything:
until then its id and sender are only claims. It is then deduplicated globally by
`message_id` across the whole local history and `delivered.json`: the same message
may already have arrived over the LAN, or been deleted since. A duplicate is only
deleted from the mailbox. Re-filing a legacy `relay-{keyPrefix}` bucket under its
key also dedupes by `message_id` when merging, as defense in depth.

Anybody can post to a mailbox, so clients decode `/pending` one record at a time.
A record that is malformed or does not decrypt is deleted with `reject=1` and
costs nothing else. A record is deleted only after the history it changed has been
written to disk, because the mailbox holds the only other copy.

A sender cannot remove a copy it posted: `DELETE` needs the recipient's
`relay_id`. When a message is delivered over the LAN after it was uploaded, the
recipient drops the relay copy as a duplicate.

This allows Bob to receive messages from Alice even if Alice's machine was
off-network at the time Bob came back online.

**relay_id derivation:**

```
relay_id      = SHA256(private_key_bytes || "relay-v1")   [private, never transmitted]
relay_id_hash = SHA256(relay_id)                           [published in discovery]
```

**Cloud Relay REST API** (Cloudflare Worker at `https://lan-messenger-relay.shoparmorex.com`):

| Method | Path | Purpose |
|---|---|---|
| `POST` | `/store` | Store an encrypted message for a peer (body: `relay_id_hash`, `message_id`, `ciphertext_b64`, `nonce_b64`, `sender_username`, `sender_public_key_b64`, `timestamp`, `ttl_s`, and optionally `reply_b64`, `reply_nonce_b64`) |
| `GET` | `/pending?relay_id=<hex>` | Up to 100 pending messages in the order they were stored; the Worker hashes `relay_id` to find the mailbox |
| `DELETE` | `/message/:id?relay_id=<hex>[&record=<hex>][&reject=1]` | Delete a message; same ownership check. `record` names one record, `reject=1` says it was not readable. 404 when nothing matches |

`/store` needs no authentication, so the Worker bounds what it accepts. It
validates every field (400), refuses bodies over 64 KiB (413), and never
overwrites: a second record under one id is kept beside the first, up to three,
and `/pending` names each in `record`. One sender key at one address may have 100
records in a mailbox, one address 300, and a mailbox holds 900 (429 beyond that).
When a recipient deletes a message as delivered, the Worker remembers its id for
30 days and answers a later `/store` of it with `collected`. Records are separate
KV keys, so simultaneous stores cannot overwrite each other; mailboxes written by
the previous Worker are still drained.

`reply_b64` is the quote of a reply: the JSON `{"reply_to_message_id",
"reply_to_preview", "reply_to_sender"}` encrypted like the message, with AAD
`reply:` followed by the `message_id`. A Worker or client that does not know the
fields ignores them, and the message arrives without its quote.

New clients work with the previous Worker, and previous clients with this one. The
new answers and parameters are additions that the other side ignores.

Messages expire automatically after 72 hours (KV TTL). The relay cannot read
message contents — it only stores ciphertext already encrypted to the recipient's
X25519 key. The relay is entirely optional: clients that omit `relay_id_hash` from
discovery packets gracefully degrade to LAN-only delivery.

#### Relay Control Records (offline edit / delete)

`edit_message` and `delete_message` are LAN packets. While the peer isn't
reachable, the same two operations are also carried through the relay
mailbox, as a **control record**: an ordinary relay record whose
decrypted plaintext is a control envelope rather than a chat body.

```text
__CTRL__:{"op":"edit","target":"<original message_id>","text":"<new body>","at":1715000123.456}
__CTRL__:{"op":"delete","target":"<original message_id>","at":1715000123.456}
```

Rules:

- The record is stored under **its own fresh `message_id`**, never the target's.
  A repeated id never replaces what is stored (the previous Worker discards it,
  this one keeps both), and the recipient drops the second as a duplicate, so
  re-posting under the original's id would change nothing while reporting
  success. A fresh id also means this works whether or not the original is still
  in the mailbox. Retries of one control reuse its id.
- The envelope is encrypted exactly like a text message, AAD = the record's own
  fresh id. The Worker still sees only ciphertext: it cannot
  tell a control record from a chat message, and never learns which message was
  edited or deleted.
- `at` is when the edit/delete was made. `target` must be a well-formed
  `message_id` (32 lowercase hex); anything else is dropped before it reaches
  the history store. An `edit` with an empty `text` is rejected — blanking a
  message is what `delete` is for.
- On receipt the envelope is applied through the same history entry points as
  the LAN packets, so the "incoming from that peer only" gate applies
  identically. The record is then `DELETE`d from the mailbox whether it applied
  or not — a spent record would otherwise replay on every poll until its TTL.
- Records are returned by `/pending` in insertion order, so an original and a
  later edit of it arrive in the right order.
- A client older than 1.7 does not recognise the marker and renders the envelope
  as a literal chat message. Both ends need 1.7+ for relayed edits and deletes.

A "delete for everyone" also drops the message from the sender's own pending
queue: delivering a message the sender has since deleted is worse than not
delivering it at all.

### Text Receive

```text
TCP listener -> PacketValidator -> MessagingService
  -> decrypt using message_id AAD
  -> known in history or delivered.json: re-send sent_receipt and stop
  -> append incoming history
  -> notify UI
  -> send sent_receipt
```

### Read Receipts

When the user could be reading a conversation, the client sends `read_receipt`
for every incoming entry whose `read_receipt_sent` flag is false, then persists
the flag. That means the conversation is on screen in a window that is in front:
one left open behind another app, minimised or in the tray is not being read, and
its messages are marked when the window comes back to the front.
If the sender is not on the LAN, or the write fails, the entry is marked
`read_receipt_owed` and the receipt is sent when they are next heard from. The
200-entry history cap bounds how many can be owed.

### File Send

```text
UI -> AppModel: append the file's bubble (Queued)
  -> FileTransferService: add to pending_files
  -> open the file; if that fails: Failed, with the reason, and on to the next
  -> open dedicated TCP connection
  -> file_start
  -> encrypted file_chunk frames
  -> file_end
  -> half-close, wait for the peer to close
  -> remove from pending_files (Sent)
```

A file has one bubble and one queue entry from the moment it is chosen. If the
peer is offline or the connection breaks, both stay and the file is tried again
when the peer is next seen; one that broke the connection goes behind the peer's
other files. The path must still exist then.

### File Receive

```text
TCP listener -> PacketValidator -> FileTransferService
  -> file_start creates temp file
  -> chunks decrypt and append in-order off the UI thread
  -> file_end finalizes temp file if exactly `size` bytes were written
  -> append incoming file bubble, show notification, send sent_receipt
```

A received file un-hides a hidden conversation, as a text does. On macOS it is
marked as quarantined, so Gatekeeper checks it when it is first opened. Temp
files left by a crash or a quit are removed at startup: only files directly
inside the inbox, named `{32 lowercase hex}_{name}.part`, that no history entry
points at.

### Contact Address Changes

Contacts and conversations are both keyed by public key, so a saved contact
broadcasting the same key from a new address moves nothing: the client records
the new `last_ip` (used only for unicast beacon hints and the trust check) and
the conversation stays where it is. Older clients re-filed history from the old
address to the new one at this point; that is what the one-time migration in
**Conversation Identity** replaces.

## Remote Desktop

Remote desktop lets one peer view a contact's screen and, after a separate
grant, drive its keyboard and mouse. It is an extension: a client that does not
implement it drops the new packet types as unknown and is unaffected.

> **Implementation status.** This section is normative and complete, and so is
> the implementation: it shipped on both platforms in v2.0.0. `docs/REMOTE_DESKTOP.md`
> carries the build history and the accumulated gotchas.

Two hard rules frame everything below.

**Remote desktop is LAN-only and peer-to-peer.** It never touches the cloud
relay. The relay is a dumb mailbox for offline text; routing a screen through it
would break the no-server design goal and require NAT traversal that does not
exist here. If the peer is not reachable on the LAN, the feature is unavailable.

**Viewing and control are separate grants.** `remote_accept` grants viewing
only. Control is escalated later over the control sub-channel and approved
separately by the host. A client must never infer control from acceptance.

### Session Overview

```text
Initiator (viewer)                         Responder (host)
------------------                         ----------------
remote_invite  ------- TCP 54232 -------->  consent prompt
                                            (contact check, mode check)
               <------ remote_accept -----  opens 10 s accept window
media_attach   ------- TCP 54232 -------->  matches session_id,
                                            detaches socket from JSON loop
               <====== binary media framing from here on ======>
               <------ ctrl: hello -------  key confirmation
ctrl: hello_ack ------------------------->
               <------ ctrl: video_config
               <------ video frames -------
(user asks for control)
ctrl: control_request ------------------->  second consent prompt
               <------ ctrl: control_grant
input frames   -------------------------->  injected
```

The initiator is always the peer that sent `remote_invite`. This is not a
convention, it is load-bearing: the handshake's directional keys are selected by
role, and two peers that both believe they are the initiator derive swapped keys
and fail to decrypt each other with no useful error.

### Media Channel Attach

The media channel runs on **TCP 54232**, the same port as everything else. There
is no second port, and that is deliberate — a new port means a new Windows
firewall rule, an installer change, and a broken experience on every already
installed client. Multiplexing onto the one port is also what comparable
products do, for the same reason.

The upgrade works like this:

1. The initiator opens a fresh TCP connection to the host on 54232.
2. It writes one ordinary JSON frame: `media_attach`, carrying `session_id`.
3. The host validates it through the normal packet validator.
4. On success the host **detaches the socket from the JSON read loop** and hands
   it to the media subsystem, which owns it for the rest of its life.
5. Both sides then speak only the binary media framing below.

The JSON frame format on 54232 is therefore untouched: the validator never sees
a binary byte, because the socket has already left the loop by the time the
first binary frame arrives. A media socket is exempt from the inbound idle
timeout that ordinary JSON connections use; it has its own keepalive.

The host must reject a `media_attach` that does not match an accept window it
opened, and must allow only one in-flight session per peer.

A host that is already sharing refuses a second channel by closing it, and must do
so before touching anything that belongs to the first. If the channel closes while
capture is still starting, capture must not start.

### Media Framing

The media channel is binary, multiplexed, and shaped like a datagram so a future
UDP transport can reuse the header verbatim.

```text
+--------+---------+-------+------------+---------------+---------------------+
| 4 B    | 1 B     | 1 B   | 8 B        | 8 B           | variable            |
| length | channel | flags | sequence   | capture_us    | encrypted payload   |
+--------+---------+-------+------------+---------------+---------------------+
```

All integers are unsigned big-endian. `length` counts every byte after itself,
header included.

| Sub-channel | Id | Carries |
|---|---|---|
| control | `0` | JSON session control (see below) |
| video | `1` | H.264 access unit, possibly fragmented |
| input | `2` | Keyboard and pointer events |
| cursor | `3` | Cursor position and shape updates |
| stats | `4` | Viewer-to-host quality telemetry |

`flags` bits, from least significant:

| Bit | Meaning |
|---|---|
| 0 | keyframe (video only) |
| 1 | fragmented — this is part of a larger logical frame |
| 2 | final fragment |
| 3-7 | reserved, must be zero, receivers must ignore |

`capture_us` is a monotonic microsecond timestamp taken at capture. It exists so
end-to-end latency is measurable at every stage rather than estimated, and it is
mandatory from the first implementation — retrofitting it means retrofitting
every measurement built on top of it.

There is **no version field in the media header**. Version and capability
negotiation happen once, in the handshake, and are bound into the transcript.
Do not add one; a per-frame version byte is unauthenticated and downgradeable.

Rules:

- Reject a frame whose `length` is `<= 0` or `> 4 MiB`, before allocating.
  The 50 MiB JSON cap does not apply here and would be a memory-exhaustion
  vector at 30 frames per second.
- `sequence` must be strictly increasing per direction. Reject any frame whose
  sequence is not greater than the last accepted one. This closes replay and
  reorder ambiguity, and it is also what keeps the AEAD nonce unique.
- Video is fragmented into segments of at most 16 KiB at the writer, and frames
  on other sub-channels are interleaved between those segments. A 500 KiB
  keyframe must never delay a 20-byte mouse move; on congested Wi-Fi that
  difference is the difference between usable and unusable.
- `TCP_NODELAY` must be set on the media socket. Without it, Nagle plus delayed
  ACK parks small input frames for tens of milliseconds.
- Never buffer more than two video frames anywhere. For remote control, dropping
  a frame is always better than delaying one. "Anywhere" is five independent
  places and each needs its own enforcement, because none of them bounds
  another:

  | place | what bounds it |
  |---|---|
  | capture | the capture source's own pool: SCK's `queueDepth`, and Desktop Duplication's one-frame acquire/release |
  | encoder | an explicit in-flight count. A codec saying it has room is **not** a bound — an asynchronous hardware MFT issues one `METransformNeedInput` per pipeline slot, and will happily hold several frames |
  | socket writer | one frame in progress plus one queued; a third displaces the **queued** one, never the in-progress one |
  | TCP | a capped send buffer. An unbounded `SO_SNDBUF` lets the kernel hold seconds of video that no drop policy can reach |
  | decode / display | drop rather than queue at the presenter, and ask for a keyframe when you do |

### Media Session Key Derivation

The media channel does **not** reuse the message session key. It performs a
fresh authenticated key exchange per session, giving forward secrecy that the
static message key cannot: a long-term key compromised tomorrow must not decrypt
a screen recording captured today.

There is no signing key in this protocol — the only identity is the long-term
X25519 key, already pinned per contact — so authentication comes from mixing
static and ephemeral agreements, in the shape of a Noise `KK` handshake:

```text
es = X25519(eph_initiator_priv,    static_responder_pub)   # authenticates responder
se = X25519(static_initiator_priv, eph_responder_pub)      # authenticates initiator
ee = X25519(eph_initiator_priv,    eph_responder_pub)      # forward secrecy

transcript = SHA256(
    "lan-messenger-remote-v1"        ||
    session_id_bytes(16)             ||
    static_pub_initiator(32)         || static_pub_responder(32) ||
    eph_pub_initiator(32)            || eph_pub_responder(32)    ||
    canonical_params_bytes
)

okm = HKDF-SHA256(
    ikm    = es || se || ee,
    salt   = session_id_bytes,
    info   = transcript,
    length = 72
)

key_i2r   = okm[0..32]     # initiator -> responder
key_r2i   = okm[32..64]    # responder -> initiator
salt_i2r  = okm[64..68]
salt_r2i  = okm[68..72]
```

`session_id_bytes` is the 16 raw bytes the 32-hex-character `session_id`
represents. `canonical_params_bytes` is the agreed parameter object serialized
with sorted keys, no insignificant whitespace, and UTF-8 encoding — both sides
must produce byte-identical output or the transcripts differ and key
confirmation fails.

Binding the transcript into `info` is what makes the negotiated parameters
tamper-evident. Without it, any field added to `params` later would be
unauthenticated, and an attacker could downgrade a future codec or capability
choice without breaking the handshake.

Per-frame encryption:

```text
nonce  = direction_salt(4) || sequence(8)          # 12 bytes, never random
aad    = the 22 plaintext header bytes, length prefix included
sealed = AES-256-GCM(direction_key, nonce, payload, aad)
wire   = ciphertext || 16-byte tag
```

A counter nonce rather than a random one is deliberate: at 30 frames per second
across several sub-channels, a deterministic counter is both cheaper and
strictly safer than relying on the birthday bound of a 96-bit random nonce.

Including the length prefix in the AAD authenticates the framing itself, not
just its contents.

**Key confirmation is mandatory and must precede control.** Immediately after
derivation the responder sends a control-channel `hello` containing the
transcript hash; the initiator verifies it against its own before anything else
happens, and the input sub-channel must not be armed until it has. Skipping this
means the first symptom of a key mismatch is a stream of GCM failures in the
middle of video, which is a miserable thing to debug.

**A dropped media socket ends the crypto session.** Reconnecting reuses nothing:
new `session_id`, new ephemerals, new keys, sequence restarting from zero
against a key that has never been used. Reusing a key with a reset counter is
catastrophic AES-GCM nonce reuse. The user interface may present a reconnect
within the 30 s window as if the session continued; the cryptography must not.

### Video Sub-Channel

Channel `1` carries H.264 access units, one logical frame per sequence number,
fragmented by the writer when larger than the fragment size.

**The on-wire packaging is Annex-B**, with SPS and PPS emitted **in-band
immediately before every IDR**. Start codes may be three or four bytes; a
receiver must accept both, and a sender should emit four uniformly.

This is normative and it is the one thing both implementations must agree on,
because the two platform codecs disagree by default:

- **Media Foundation** produces and consumes Annex-B natively, with parameter
  sets in-band. A Windows host therefore sends what its encoder emits, unchanged.
- **VideoToolbox** produces and consumes AVCC — length-prefixed NAL units, with
  parameter sets held out-of-band in a `CMVideoFormatDescription`. A macOS host
  must convert on send, and a macOS viewer must convert on receive.

Annex-B was chosen over AVCC because it is self-contained: parameter sets travel
with the picture that needs them, so a viewer that joins late, or that has just
flushed its decoder, recovers on the next IDR with no side channel. Under AVCC
the parameter sets live outside the bitstream, which would mean a second
delivery mechanism and a way for the two to disagree.

A NAL length prefix size must never be assumed to be 4 — read it from the
format description. Access unit delimiters are optional and carry no
information a decoder needs; a receiver must tolerate their presence and their
absence. In particular, **an access unit boundary is a slice**, not an AUD and
not a parameter set: VideoToolbox emits no delimiters at all, so splitting on
them silently collapses a stream into a handful of units.

`video_config` on the control channel carries the dimensions, and must arrive
before the first frame on this channel.

### Control Sub-Channel

Channel `0` carries UTF-8 JSON objects, each with a `t` discriminator. These are
encrypted like any other media payload.

| `t` | Direction | Purpose |
|---|---|---|
| `hello` | host → viewer | Key confirmation; carries `transcript_b64` |
| `hello_ack` | viewer → host | Confirms match; session becomes live |
| `video_config` | host → viewer | `width`, `height`, `scale`, `display_id`, `codec` |
| `keyframe_request` | viewer → host | Ask for an IDR now. At most one a second |
| `control_request` | viewer → host | Ask to escalate from viewing to control |
| `control_grant` | host → viewer | Input accepted; input sub-channel armed |
| `control_revoke` | host → viewer | Input withdrawn; viewer must stop sending |
| `display_list` | host → viewer | Available displays, for selection |
| `display_select` | viewer → host | Switch to another display |
| `host_state` | host → viewer | `secure_desktop`, `elevated_focus`, `locked` |
| `ping` / `pong` | either | Round-trip measurement and clock-offset estimation |

#### Clock offset, and why `pong` does not echo

`capture_us` in the media frame header is on the **sender's** media clock, which
on both platforms is monotonic-since-boot with an arbitrary origin. Subtracting
it from the receiver's own clock is therefore not a latency: between two machines
the difference is dominated by the gap between two boot times. A real session
reported an average latency of **32.5 days** while visibly keeping up at 29fps.

`ping` and `pong` measure that gap.

| field | meaning |
|---|---|
| `id` | An opaque token. A `pong` must carry back the `id` of the `ping` it answers. |
| `sent_us` | **The sender's own media clock**, in microseconds, at the moment it sent this message. A `pong` must report the responder's clock — it must not echo the `ping`'s value. |

A peer that echoes the ping's timestamp is not answering the question, and the
receiver cannot tell the difference: the resulting offset is exactly zero, which
looks like two perfectly synchronised machines.

The requester keeps `t1` (its clock when the ping left), reads `t3` from the
pong, notes `t4` on arrival, and computes

```text
rtt    = t4 - t1                    entirely on its own clock
offset = t3 - (t1 + t4) / 2         the peer's clock, minus its own
```

The estimate assumes the two legs took the same time, so its error is bounded by
half the round trip. **Keep the sample with the lowest RTT** rather than the
newest or an average: that sample has the tightest error bound, and averaging
drags it towards the samples that sat in a queue.

A peer timestamp is converted with `local = peer - offset`, so a frame's latency
is `now - capture_us + offset`. Until an offset has been measured a receiver
must **not** report an absolute latency; saying so is required, because a
plausible wrong number is worse than a missing one.

Both sides answer `ping`, and either may send one. Neither is required to: a
peer that never pings simply never learns the offset, and a peer that never
answers costs the requester nothing but the estimate.

`video_config` must arrive before the first video frame and again after any
resolution or display change — the viewer needs dimensions to lay out and to map
input coordinates, and it has no other source for them.

A viewer sends `keyframe_request` when its decoder has lost the picture. It must
limit itself to one a second, and a request that falls inside that second is
delayed rather than dropped: a decoder asks once per stall and does not ask again.
A host that threw away an encoded video frame repairs the picture itself, with a
keyframe under the same limit, because every later frame was predicted from the
missing one and the viewer has no way to know. A host whose screen is still should
encode its last picture again for a keyframe rather than wait for a change.

`control_revoke` ends control and not the session. The host stops acting on input
**before** it lifts what the viewer was holding, so nothing pressed in between is
left down. A `control_request` from a viewer that already has control, or while a
prompt for the same session is open, does not open another prompt. An answer
applies only to the session its prompt was opened for.

Encoding rules, normative because the two platforms hand-roll them:

- Keys are written in **sorted order**, and `/` and non-ASCII characters are
  **not escaped**. Foundation and `System.Text.Json` disagree by default on both
  counts, so each side writes its objects explicitly. The shared
  `media_control_vector.json` pins every message type's exact bytes.
- A whole-valued number is written without a decimal point: `"scale": 2`, never
  `2.0`.
- **An unknown `t` must decode, not fault.** The point of a discriminated channel
  is that it can grow; a receiver that rejects what it has not heard of turns
  every future extension into a flag-day upgrade. Carry the name so a log can
  report it, and ignore the message.
- A known `t` carrying **extra fields must still decode**. A newer peer adding a
  field must not break an older one.
- Control payloads are capped at **64 KiB**, separately from the 4 MiB media
  frame cap. Without the second limit a peer can make a host parse four megabytes
  of JSON per frame on the session's read queue, for free.
- Values are validated where they are used, not trusted where they arrive. A
  `video_config` may name any dimensions; a receiver acts only on plausible ones
  (both axes positive and no greater than 16384, scale in (0, 8]).

`host_state` is what turns an inexplicable frozen image into an explanation. A
Windows host cannot capture or drive the secure desktop, and cannot inject into
a focused elevated window; when either is true it says so, and the viewer shows
a banner instead of a mystery. It is sent when a value changes, not repeatedly,
and sent again with the value false when the condition ends.

### Input Sub-Channel

Channel `2` carries fixed-shape binary records. The input sub-channel is inert
until `control_grant` and must go inert again on `control_revoke`, session end,
or any error.

Pointer positions are **normalized floats in `[0,1]`, relative to the shared
video surface** — not the viewer's window. The host resolves them to pixels
itself. This keeps display scaling, Retina backing scale, and multi-monitor
offsets entirely on the host side, where the authoritative geometry lives, and
it is why a letterboxed viewer must normalize against the video surface rather
than the window it is drawn in.

Keyboard events carry **USB HID usage IDs (usage page `0x07`)**, a modifier
bitmask, and a repeat flag — never characters, never platform virtual key
codes. A HID usage names a physical key position, so the host's own layout
decides the resulting character. That is correct remote-desktop behaviour: dead
keys, AltGr, and IME all work because the events pass through the host's real
text input path. It also means a viewer on AZERTY typing `a` produces `q` on a
QWERTY host, which is expected and matches every other remote desktop.

Because layout-independent position codes cannot express everything, the input
sub-channel also carries a **Unicode text record**. It injects a string
directly, and it is the escape hatch for layout mismatch, emoji, IME
composition, and paste-as-typing.

Key repeat is forwarded by the viewer from its own operating system. Neither
platform auto-repeats synthetic key-down events, so a host that waits for
repeats it will never generate produces a single character where the user held
a key down.

#### Record Layout

Every record is `[1 byte type][payload]`, big-endian like the rest of the
protocol. Records are fixed-shape so a host can reject a malformed one on length
alone, before interpreting anything a viewer sent.

| type | name             | payload                                                     | total |
|------|------------------|-------------------------------------------------------------|-------|
| 0x01 | `pointer_move`   | `f32 x`, `f32 y`                                              | 9     |
| 0x02 | `pointer_button` | `u8 button`, `u8 down`, `f32 x`, `f32 y`                      | 11    |
| 0x03 | `pointer_scroll` | `f32 dx`, `f32 dy`, `f32 x`, `f32 y`                          | 17    |
| 0x04 | `key`            | `u16 usage`, `u8 down`, `u8 repeat`, `u16 modifiers`          | 7     |
| 0x05 | `text`           | `u16 byteCount`, UTF-8 bytes                                  | 3+n   |

- Floats are IEEE-754 binary32. `x` and `y` are normalized to the **video
  surface**, and a host clamps them to `[0,1]` rather than trusting them: they
  arrive from a peer, and a coordinate outside the surface is the cheapest way
  to try to drive something that is not being shared.
- `button` is `0` left, `1` right, `2` middle. Higher values are reserved and a
  host ignores records naming them.
- `usage` is a USB HID usage on page `0x07`. Never a character, never a platform
  virtual key code.
- `modifiers` is a bitmask: `0x01` shift, `0x02` control, `0x04` alt/option,
  `0x08` meta (Command/Windows), `0x10` caps lock. Unknown bits are ignored.
- `text` carries at most 1024 bytes. Longer strings are split by the viewer.
- Scroll deltas are in lines, not pixels or device units, and a host clamps them.
  Their signs are in [Scroll Direction](#scroll-direction).

A record whose length does not match its type exactly is dropped and the rest of
the frame with it — a partial record cannot be safely resynchronized, and the
next frame arrives in milliseconds.

#### Scroll Direction

**`dy > 0` scrolls up, towards the top of the document. `dx > 0` scrolls left.**
These are the signs AppKit reports, and what every released viewer already sends,
so a host converts to its own operating system's signs and a viewer converts from
its own.

| | vertical | horizontal |
|---|---|---|
| macOS viewer | `scrollingDeltaY`, unchanged | `scrollingDeltaX`, unchanged |
| Windows viewer | wheel delta / 120, unchanged (positive is away from the user) | tilt delta / 120, **negated** (positive is right) |
| macOS host | `CGEvent` wheel 1, unchanged | `CGEvent` wheel 2, unchanged |
| Windows host | `MOUSEEVENTF_WHEEL`, unchanged | `MOUSEEVENTF_HWHEEL`, **negated** |

| viewer → host | result |
|---|---|
| macOS → macOS, Windows → macOS | correct in every release |
| macOS → Windows, Windows → Windows | correct in hosts after 2.2.5. 2.2.5 and earlier reverse both axes, whatever the viewer is |

A viewer must not compensate for an old Windows host: it cannot tell which one it
has, and the correction would reverse a new one.

"Natural scrolling" is the viewer's own setting and is already in the delta its
operating system reports. A host adds nothing for it.

Trackpads report fractions of a line. **A host must add up what is left after
rounding and carry it to the next record**, separately for each axis, and drop it
when the direction changes. Rounding each record by itself turns slow scrolling
into no scrolling at all.

#### Held Keys And Buttons

A viewer sends the release of everything it has pressed when its window loses
focus, when the pointer capture is lost, on `control_revoke`, and when it closes.

A press in the letterbox bars is not a press on the remote machine and is not
sent. **A release is always sent**, wherever the pointer is, at the nearest point
of the picture: the button went down on the remote machine and nothing else will
bring it up.

A host lifts every key **and every button** a viewer left down, on
`control_revoke` and on every way a session can end. It must not depend on the
viewer for this, because the viewer may be the thing that crashed.

Some combinations can never be captured by the viewer because its own operating
system consumes them first — Cmd+Tab, Cmd+Space, Ctrl+Alt+Del, Win+L. These are
sent explicitly from a "send special keys" menu rather than forwarded, and the
un-forwardable set is a documented limitation, not a bug to be fixed.

### Stats Sub-Channel

Channel `4` carries viewer-to-host JSON telemetry roughly once per second:
round-trip time, decoded frames per second, dropped frames, decode queue depth,
and end-to-end latency computed from `capture_us`. The host adapts bitrate and
frame rate from this and from its own send-queue depth.

Both capture backends are **change-driven, not fixed-rate**: a completely static
screen legitimately produces no frames at all. The stats channel and the
keepalive are therefore the only way to distinguish "nothing is happening" from
"the stream died", and a viewer must never time out a session purely because no
video arrived.

### Session Lifecycle

A host must end the session and release capture on any of: `remote_end`, socket
close, screen lock, user switch, system sleep, app quit, or a watchdog expiry
when no input, stats, or keepalive has arrived for its timeout. The watchdog is
not optional — without it a viewer that crashes leaves a host's screen being
captured indefinitely, which is the single worst failure this feature can have.

Reconnect within the 30 s window keeps capture warm and preserves the user's
sense of one continuous session, but performs a full fresh handshake as
described above.

### Consent Rules

These are protocol-level requirements, not user-interface suggestions. A client
that does not enforce them is not compatible.

- Remote desktop is **off by default**. It must be switched on deliberately.
- Only **saved contacts** may invite. An invite from an unknown peer is dropped
  without prompting, matching the existing rule that discovered peers do not
  become conversations on their own.
- Consent is **per session**, never remembered, never "always allow". There is
  no unattended access mode.
- The consent prompt must show the peer's name **and identity key fingerprint**,
  and must distinguish a key matching the saved contact from a new or changed
  one. A display name alone is trivially spoofable; the pinned key is not.
- While a session is live the host must show a **persistent indicator** naming
  the viewer and the current grant level, with a stop control.
- The host must reserve a **kill shortcut that is never forwarded to the peer**,
  so a host being actively controlled can always stop the session.
- Session start, stop, and every control grant are recorded in the conversation
  history as an audit trail.

The audit record is a local storage format rather than a wire format — it never
leaves the machine that wrote it — but both platforms write it, so its shape is
fixed here. It is an ordinary history entry whose `text` is `__REMOTE__:` and a
JSON object with exactly these keys:

| key | type | presence |
|---|---|---|
| `event` | string — `session_started`, `control_granted`, `control_revoked`, `session_ended` | always |
| `peerName` | string | always |
| `reason` | string — a `remote_end` stop token | `session_ended` only |
| `duration` | number — seconds | `session_ended` only |
| `viewing` | `true` | only when WE were the viewer |

Keys are written in sorted order (`.sortedKeys` in Swift, `JsonPropertyOrder`
on Windows), so the same record is the same bytes on both platforms, apart from
Swift writing `/` as `\/`.

`viewing` is written only when true, so a host's record is byte-identical to one
written before the field existed, and a reader that does not know the key treats
the record as a host's — which is what every record predating it was. Derived
text (the rendered sentence, the duration phrase) is **never** stored: it is
recomputed on read, so a change of wording does not leave stale sentences in
somebody's history.

## Compatibility Notes

- New packet fields must be optional unless the protocol version is explicitly
  bumped and both platforms are updated together.
- `reply_to_*` fields are intentionally optional and unencrypted.
- History and the archived/hidden lists are keyed by identity key since
  macOS 2.2.0 / Windows 2.2.0, with the one-time migration described under
  **Conversation Identity**. The file format is unchanged, so an older client
  reading a migrated file sees key-named conversations it treats as unknown
  peers; downgrading is not supported and loses nothing, since the entries are
  intact.
- Combined GitHub releases may expose only public installers. In-app updaters
  also inspect per-platform releases for ZIP/EXE assets and SHA256 sidecars.
  The checksum is required: an updater does not install a download it has no
  matching SHA256 for, so every per-platform release must publish the sidecar.
- Legacy Python config migration is offered only when no native config exists at
  launch. It imports the non-key config fields, then asks whether to import the
  raw base64 private key into the platform secure store. The Python history is
  encrypted under that key, so it is imported with it or not at all.
- Remote desktop is negotiated through the optional `caps` discovery field. A
  client without `remote-desktop-v1` in its `caps` must be treated as unable to
  participate, and the feature disabled for that peer in the interface rather
  than attempted and timed out.
- The media channel shares TCP 54232 with JSON packets by detaching the socket
  after `media_attach`. The JSON frame format is unchanged, and no new port or
  firewall rule is required. Do not "simplify" this by adding a second listener
  port — that breaks every installed client and needs an elevated firewall
  change on Windows.
- A media session's keys are per-session and never reused across reconnects.
  Treat any change to the handshake as a protocol version bump: both ends derive
  the same transcript or neither works.
