# CLAUDE.md

This file is the working guide for agents and developers changing LAN Messenger.
It reflects the current native app tree, not the older Python/Tkinter codebase.

## Current Project Truth

LAN Messenger is now two native applications:

- macOS: Swift 5.9, SwiftUI, Swift Package Manager under `src/macos/`.
- Windows: C#/.NET 8, WinUI 3, Windows App SDK under `src/windows-native/`.

The apps must remain wire-compatible. Treat [PROTOCOL.md](PROTOCOL.md) as the
source of truth for networking, framing, crypto, validation, persistence formats,
and cross-platform behavior.

The repo does not commit `LanMessenger.xcodeproj`. macOS development uses
`Package.swift` for build/test and `project.yml` plus XcodeGen for app packaging.

## Documentation First Stops

- [README.md](README.md) - project overview and quick start.
- [PROTOCOL.md](PROTOCOL.md) - protocol and persistence spec.
- [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) - system model, flows, services,
  storage, UI, updates, and failure modes.
- [docs/DEVELOPMENT.md](docs/DEVELOPMENT.md) - local workflow and validation.
- [docs/RELEASE_AND_OPERATIONS.md](docs/RELEASE_AND_OPERATIONS.md) - CI,
  packaging, update channels, smoke tests, and diagnostics.
- [docs/FILE_MAP.md](docs/FILE_MAP.md) - detailed file inventory.
- [docs/REMOTE_DESKTOP.md](docs/REMOTE_DESKTOP.md) - remote-desktop status,
  handoff, and the plan for the remaining workstreams. Read this before touching
  anything under `Core/Networking/Media` or `RemoteSessionCrypto`.
- [memory/](memory/) - repo-local project memory for future sessions.
- [design/liquid-glass/](design/liquid-glass/) - the LAN Messenger Glass design
  system: tokens for both themes, component guidelines with reference previews,
  and the WinUI/SwiftUI mapping in `implementation.md`. Read it before changing
  colours, materials, radii or any chat chrome on either platform.
- [docs/LIQUID_GLASS_PLAN.md](docs/LIQUID_GLASS_PLAN.md) - the milestone-by-milestone
  plan for implementing that design system on Windows and macOS, with status.

Update the relevant docs when changing behavior, storage formats, protocol fields,
build commands, CI, packaging, or release behavior.

## Build And Test Commands

### macOS

```bash
cd src/macos
swift build
swift test
swift run     # unbundled: no notifications, no TCC identity of its own
```

`swift run` produces a bare executable with no `.app` around it, and some
frameworks refuse to work there. `UNUserNotificationCenter.current()` is the one
that bites: it raises `NSInternalInconsistencyException` — "bundleProxyForCurrentProcess
is nil" — from inside a `dispatch_once` during `applicationWillFinishLaunching`,
so the app dies before its first window and the backtrace is sixty frames of
SwiftUI with the cause buried in the middle. `NotificationService` guards on
`Bundle.main.bundleIdentifier` for exactly this reason; anything else reaching
for a bundle-scoped API needs the same guard. TCC grants also attach to whatever
app is responsible for the process rather than to the binary, so permissions
behave differently here than in the packaged app.

Generate an Xcode project only when needed:

```bash
cd src/macos
xcodegen generate
open LanMessenger.xcodeproj
```

Package locally through the same pipeline CI uses:

```bash
VERSION=$(jq -r '.version' version/macos.json) scripts/macos/package.sh
```

or from inside `src/macos`:

```bash
./scripts/build_app.sh
./scripts/build_pkg.sh
```

### Windows

Run on Windows with Visual Studio 2022, .NET 8, Windows App SDK support, and x64.
Use VS MSBuild for WinUI packaging tasks.

Restore and build must be **separate MSBuild invocations**. Combined as
`/t:Restore,Build` the Windows App SDK targets are imported before the restore
that supplies them, so the XAML markup compiler never runs — and the build fails
with hundreds of `CS0103: The name 'InitializeComponent' does not exist` plus a
`CS5001: no static 'Main' method`, which reads as a broken source tree rather
than a restore ordering problem. Every generated partial goes missing at once;
that symptom means the markup compiler did not run.

```powershell
cd src\windows-native
msbuild /t:Restore /p:Configuration=Release /p:Platform=x64 LanMessenger.sln
msbuild LanMessenger.Tests\LanMessenger.Tests.csproj /p:Configuration=Release /p:Platform=x64
$testDll = Get-ChildItem LanMessenger.Tests\bin -Filter LanMessenger.Tests.dll -Recurse |
            Sort-Object LastWriteTime -Descending | Select-Object -First 1
"using $($testDll.FullName) built $($testDll.LastWriteTime)"
dotnet vstest $testDll.FullName --logger:"console;verbosity=normal"
```

`Sort-Object LastWriteTime` and the echo are not decoration. When a build fails,
the previous binary is still sitting there, and an unsorted `Select-Object -First 1`
runs it and reports a confident green from stale code — it reported 220/220 from a
three-day-old DLL once. Print the timestamp and check the totals moved.

When syncing this tree from a Mac, strip AppleDouble sidecars:

```bash
COPYFILE_DISABLE=1 tar czf out.tgz --exclude='bin' --exclude='obj' --exclude='._*' src/windows-native
```

macOS `tar` writes a `._Name` file for anything carrying an extended attribute.
Extracted on Windows those are real files, and the WinUI XAML compiler globs
`**/*.xaml`, so it parses `._SettingsPage.xaml` and dies with
`Xaml Internal Error error WMC9999: ... hexadecimal value 0x00 ... Line 1, position 1`.
One transfer scattered 130 of them. Note that `WMC9999` does not match an
`error CS|error MSB` log filter, so a filtered build log looks clean while the app
project has failed.

Build the self-contained app:

```powershell
msbuild LanMessenger\LanMessenger.csproj `
  /t:Publish `
  /p:Configuration=Release `
  /p:Platform=x64 `
  /p:RuntimeIdentifier=win-x64 `
  /p:SelfContained=true
```

## Repo Layout

```text
PROTOCOL.md
docs/
memory/
scripts/
  design/          gen_tokens.py: tokens.json -> GlassTokens.swift/.cs/.xaml
design/            liquid-glass/: the design system, tokens.json is the source
spikes/            throwaway diagnostics; not part of either app
version/
src/
  macos/
    Package.swift
    project.yml
    LanMessenger/
      App/
      Core/
        Protocol/
        Crypto/
        Networking/
          Media/   remote-desktop transport and codec
        Persistence/
        Services/
      UI/
    LanMessengerTests/
  windows-native/
    LanMessenger.sln
    LanMessenger/
      Core/
        Networking/
          Media/
      Styles/      Glass.xaml; GlassTokens.xaml is generated
      UI/
    LanMessenger.Tests/
    LanMessenger.iss
```

## Architecture In One Page

Startup:

1. Platform app entry creates `AppModel`.
2. `AppModel` starts `NetworkCoordinator`.
3. `NetworkCoordinator` starts `NetworkInterfaceMonitor`, `DiscoveryService`,
   and the TCP listener.
4. `AppModel` wires `MessagingService`, `FileTransferService`,
   `NotificationService`, update checks, migration checks, and timers.

Discovery:

1. Every 1.5 seconds, discovery emits raw JSON over UDP 54231 to subnet broadcast,
   multicast `239.255.42.99`, limited broadcast, and extra unicast targets.
2. Receivers self-suppress by local IP and public key.
3. A `discovery` datagram gets a `discovery_reply` sent back to source IP on UDP
   54231.
4. `AppModel` upserts peers by public key. A new address moves nothing —
   conversations are filed by key — it only updates the contact's `last_ip`
   hint and marks any other peer recorded at that address offline.

Messaging:

1. The sender creates a 32-character lowercase hex `message_id`.
2. Plaintext is encrypted with X25519/HKDF/AES-GCM using `message_id` as AAD.
3. A one-shot TCP connection writes one framed JSON packet.
4. Receiver validates, decrypts, appends history, updates UI, and emits
   `sent_receipt`.
5. Opening a conversation sends `read_receipt` for unread incoming messages.
6. Status updates are rank-aware so late `Sent` callbacks cannot downgrade
   `Delivered` or `Read`.

File transfer:

1. Files use a separate TCP connection per transfer.
2. Sender writes `file_start`, many encrypted `file_chunk` packets, then
   `file_end`.
3. Each chunk uses `transfer_id` as AAD.
4. Receiver writes to `{transfer_id}_{filename}.part`, finalizes on `file_end`,
   and deduplicates final filenames.

Persistence:

- Config is JSON in the platform app-data directory.
- Private keys are not stored in config. macOS uses Keychain. Windows uses DPAPI.
- History is encrypted JSON, keyed by the peer's identity key (see
  PROTOCOL.md → Conversation Identity), capped at 200 messages per peer.
- Pending offline text and file queues live in config.

## Protocol Rules That Must Not Drift

Transport:

- UDP discovery port: `54231`.
- TCP message/file port: `54232`.
- UDP discovery is raw UTF-8 JSON with no frame prefix.
- TCP frames are 4-byte unsigned big-endian length plus UTF-8 JSON body.
- Reject frame sizes `<= 0` or `> 50 MiB`.
- Discovery replies go to `{source_ip}:54231`, not the TCP port.
- Discovery validators accept exactly three types: `discovery`,
  `discovery_reply`, and `goodbye`. A `goodbye` is a departure announcement —
  never reply to it, never let it refresh `last_seen`; it marks the peer offline.

Crypto:

- X25519 key agreement.
- HKDF-SHA256 with empty salt.
- Session info string: `lan-messenger`.
- History info string: `lan-messenger-history`.
- AES-256-GCM nonce is 12 bytes.
- Transmitted ciphertext is `ciphertext || 16-byte tag`, then base64.
- Text AAD is raw UTF-8 `message_id`.
- File chunk AAD is raw UTF-8 `transfer_id`.
- History AAD is raw UTF-8 `history-v1`.

IDs:

- `message_id` and `transfer_id` are `uuid4().hex` style values:
  32 lowercase hex characters, no dashes.

History:

- Keyed by conversation id: the peer's base64 X25519 identity key, or
  `ip:<address>` for legacy history no single contact owned at migration
  (read-only). `PeerID.swift` / `PeerId.cs`; `peer_id_vector.json` in both test
  directories pins the migration rules.
- The archived/hidden lists and every in-memory per-conversation map
  (selection, drafts, typing, transfers) use the same id.
- Capped to 200 entries per peer.
- Optional reply fields must decode cleanly when missing.

Files:

- Maximum advertised file size is 2 GiB.
- Chunk plaintext size is 64 KiB.
- Temp file format is `{transfer_id}_{filename}.part`.
- Dedup final names with `_1` through `_999`, then an 8-hex fallback.

Remote desktop (shipped in v2.0.0):

- The media channel shares TCP `54232` by connection upgrade. A validated
  `media_attach` detaches the socket from the JSON read loop; the JSON frame
  format is untouched because the descriptor has left the loop before the first
  binary byte arrives. No new port.
- Media frame header is 22 bytes: `[4B length][1B channel][1B flags]
  [8B sequence][8B capture_us]`, and `length == 18 + sealedPayloadCount`.
- Media frames cap at 4 MiB, independent of the 50 MiB JSON cap.
- Media nonces are counters — `direction_salt(4) || sequence(8)` — never random.
- **The on-wire H.264 packaging is Annex-B with in-band SPS/PPS before every
  IDR.** Media Foundation speaks this natively; VideoToolbox does not, so the
  macOS side converts in both directions. See PROTOCOL.md → Video Sub-Channel.

Reply extension:

- Native clients may include `reply_to_message_id`, `reply_to_preview`, and
  `reply_to_sender` on `text` packets and history entries.
- These fields are optional and unencrypted metadata. Older clients ignore them.

Edit extension:

- Native clients may send `edit_message`, an encrypted replacement body for a
  message already sent. It is shaped like `text`, but `message_id` names the
  ORIGINAL message and the AAD is that same original id.
- History entries gain `edited` (bool, default false) and `edited_at` (optional
  float). `timestamp` keeps the original send time so an edit never moves a
  message in the thread.
- A receiver applies an edit only to a message that is *incoming from that
  peer*. The peer knows the `message_id` of everything we sent them, so an edit
  naming one of our own outgoing messages must be refused.
- Attachments (`__FILE__:` text) and deleted messages are never editable.
- Older clients reject `edit_message` as an unknown type and keep showing the
  original text.
- An edit or delete is saved in `pending_controls` until a LAN write succeeds.
  While the peer is away it also goes out as a relay **control record** — an
  ordinary relay record whose plaintext is `__CTRL__:{json}`. It MUST use a
  fresh `message_id`, never the target's: a repeated id never replaces what the
  Worker stores, so a re-post under the original's id changes nothing while
  reporting success. The Worker cannot tell it from a message.

## Platform-Specific Gotchas

### macOS

- Use `Darwin.bind(...)` inside classes that may collide with NSObject `bind`.
- `InputStream.read` with offsets must use `withUnsafeMutableBytes` and
  `advanced(by:)`.
- Delegate callbacks from background queues must hop to `Task { @MainActor ... }`
  or `DispatchQueue.main.async`.
- `ConfigStore.config` is mutable because services mutate nested value-type
  fields directly.
- POSIX filename sanitization splits on `/` only. Backslashes are not path
  separators on macOS and are intentionally preserved.
- SPM resources must live inside `src/macos`; test vectors are copied into
  `LanMessengerTests/`.
- `project.yml` is the XcodeGen source. Do not edit generated Xcode project files
  as durable source.
- `scripts/macos/package.sh` is the canonical packaging path.
- Local builds prefer a stable self-signed certificate (`LAN Messenger Dev`,
  created by `scripts/macos/create-dev-identity.sh`) over ad-hoc signing. This is
  a **TCC measure, not a distribution one**: an ad-hoc signature's designated
  requirement is the binary's own cdhash, so every rebuild is a different app to
  TCC and both the Screen Recording and the Accessibility grant silently stop
  applying — the System Settings toggle still reads as on while the API returns
  false. Re-granting needs the user's password, and the app never calls
  `CGRequestScreenCaptureAccess`, so nothing re-prompts. Signing with a
  certificate moves the requirement onto the certificate
  (`identifier "com.dave.lanmessenger" and certificate leaf = H"…"`), which is
  identical for every build. CI is untouched: it passes `SIGNING_IDENTITY`
  explicitly, and the dev branch is skipped when `CI`/`GITHUB_ACTIONS` is set.
  Detect the identity with `security find-identity -p codesigning` and **no
  `-v`** — an untrusted self-signed root is absent from the "valid identities"
  list but signs perfectly well, and trust has no bearing on the designated
  requirement.

### Windows

- Use Visual Studio MSBuild for WinUI projects. Plain `dotnet build` can miss
  Windows SDK/PRI packaging behavior.
- `LanMessenger.csproj` includes an `IncludePriFileInPublishOutput` target;
  removing it can break unpackaged WinUI startup with missing XAML resources.
- `NSec.Cryptography` depends on libsodium and the VC++ runtime. CI copies CRT
  DLLs app-local and the Inno installer also chain-installs `vc_redist.x64.exe`.
- `DiscoveryService` disables `SIO_UDP_CONNRESET` so ICMP port unreachable does
  not poison UDP sockets.
- `new TcpClient()` makes a dual-stack socket, and on the test PC a read on one
  returned end-of-stream the moment we half-closed it, with the peer still
  connected. Waiting for the peer after `Shutdown(Send)` then waits for nothing
  and a reset passes for a delivery. Pass `AddressFamily.InterNetwork`. Covered
  by `FrameWriteTests`.
- Windows filename sanitization treats both `/` and `\` as path separators.
- Windows keeps peer records when offline so public keys remain available for
  offline queueing.

## Version Management

Canonical version files:

- `version/macos.json`
- `version/windows.json`

The pre-commit hook bumps platform versions when staged files are under the
corresponding platform tree:

```bash
cp scripts/hooks/pre-commit .git/hooks/pre-commit
chmod +x .git/hooks/pre-commit
```

Set `BUMP=minor` or `BUMP=major` for non-patch changes. The hook syncs:

- macOS: `version/macos.json` and `src/macos/project.yml`.
- Windows: `version/windows.json` and `src/windows-native/LanMessenger/LanMessenger.csproj`.

`src/macos/VERSION` and `src/windows-native/VERSION` are legacy markers and are
not CI sources of truth.

## CI And Release

- PR checks run macOS Swift tests and Windows MSTest.
- `Build macOS` runs tests, generates icons, builds/signs/packages PKG and ZIP,
  validates SHA256 sidecars, validates bundles/PKGs, smoke-tests install and
  launch, then publishes a `macos-vX.Y.Z` pre-release.
- `Build Windows` restores, tests, publishes self-contained WinUI output, bundles
  VC++ runtime DLLs, downloads the VC++ redistributable, builds an Inno installer,
  smoke-tests startup, then publishes a `windows-vX.Y.Z` pre-release.
- `Release Orchestration` combines latest platform releases into
  `release-winX.Y.Z-macA.B.C`.
- `Integrity Check` audits releases weekly.

## Validation Checklist Before Finishing Work

Use the smallest sufficient set for the change:

- Docs-only: `git diff --check` and grep for stale paths/claims.
- Protocol/crypto/framing: macOS `swift test`, Windows test suite when on Windows
  or CI, and check both `known_good_exchange.json` copies.
- Remote desktop: both platform suites, plus **both** copies of
  `remote_handshake_vector.json` and `media_frame_vector.json`. Update
  `docs/REMOTE_DESKTOP.md` if the status of a workstream changed.
- macOS source: `cd src/macos && swift build && swift test`.
- Windows source: restore/build/tests through MSBuild on Windows.
- Packaging: platform workflow scripts or the relevant smoke test.
- UI behavior: launch the app on the target OS and exercise the changed flow.

## Do Not Accidentally Regress These Behaviors

- Do not show random discovered peers as conversations unless there is saved
  contact or message history.
- Do not delete contacts when hiding a conversation. Hidden conversations can be
  reopened from New Message.
- Do not downgrade message status from `Read` or `Delivered` to `Sent`.
- Do not store private keys in config JSON.
- Do not treat "could not read it" as "there is none" for the identity key,
  `config.json` or `history.enc`. All three did, on both platforms: a locked
  Keychain or a DPAPI error made a new identity over the old one, and one bad
  field emptied the config or the history, which the next save made permanent.
  A key is created only when the store says none exists; the files go through
  `SafeFile`, and `loadFailure`/`LoadFailure` blocks saving. `StartupCheck`
  stops the launch for what cannot be read, so it must run before anything
  touches the network or saves. Covered by `DataSafetyTests` on both platforms.
- Do not let `LanLogger` use `ConfigStore`, `HistoryStore` or `KeyManager`. They
  log while their `Shared` is still being made, and a logger that asks one of
  them for its folder then gets null and throws from a type initializer, so the
  app cannot start: the first `SafeFile` build did this at every launch with a
  damaged `config.json`, with a green suite, because in a test run the logger has
  a folder of its own. The folder comes from `AppDataFolder`, which uses no other
  class. Covered by `TheLoggerNeedsNoneOfTheStoresThatLogWhileLoading`.
- Do not save the config before the Python-import check in
  `AppModel.start()`/`Start()`. The import is offered only while no config
  exists, and the username fallback used to create one a few lines earlier, so
  the offer never appeared.
- Do not switch discovery to TCP or frame UDP packets.
- Do not rely on internet reachability for LAN availability.
- Do not regress presence to a single `now - last_seen` comparison, and do not
  delete peers the moment they go offline. Presence is an explicit per-peer
  state set by the evaluator, goodbye, and liveness probes; both platforms keep
  offline peers (their key is needed for queue/relay). See PROTOCOL.md → Presence
  and `PresenceEvaluator` on each platform.
- Do not put the blocking discovery receive loop on the same queue as the beacon
  timer or the interface-change socket rebuild. The loop never returns, so a
  shared serial queue starves both for the process lifetime: the host stops
  beaconing (peers can never discover it) and never rebuilds sockets after a
  DHCP change (every send fails `EADDRNOTAVAIL`). macOS uses a dedicated
  `recvQueue`; Windows uses a separate async `Task`. See
  `DiscoveryServiceQueueTests`.
- Do not read a macOS inbound connection on a `DispatchQueue`, the global one
  included. The read blocks until the peer speaks, and the global pool stops at
  about 64 blocked threads: seventy silent connections from one machine stopped
  every send, because sends run there too. Each connection has its own `Thread`,
  and `InboundConnectionGate` limits how many there are. Release its slot before
  handing a `media_attach` socket on, or a quiet screen share is the first thing
  it hangs up. Covered by `InboundConnectionTests`.
- Do not pass anything a peer sent to `JSONSerialization.data(withJSONObject:)`
  without `isValidJSONObject`. It answers an infinity or a NaN with an
  Objective-C exception, which `try?` does not catch, and `-1e999` parses to one:
  the validator re-encoded each packet to decode it, so one packet from anybody
  on the LAN ended the Mac app. `PacketValidator.validate(data:)` decodes the
  bytes that arrived. `Int(someDouble)` on peer or stored data is the same kind
  of trap. Covered by `InboundPacketTests`.
- Do not reintroduce a verbose/debug logging toggle. All levels always write;
  a diagnostic level that is off by default is off exactly when a user hits the
  bug you needed it for. Volume is bounded by rotation.
- Do not remove the per-minute discovery health summary, or drop a log channel
  from the `LogChannel` enum — `archivedLogURLs`/`ArchivedLogPaths` derive the
  export bundle from that enum, so an unlisted channel silently never reaches a
  bug report. Adding a channel without a writer is caught by the channel-coverage
  tests on both platforms, which enumerate the enum rather than a hardcoded list.
- Do not schedule the discovery health timer on `recvQueue`. It was created there
  for years and therefore never fired once — `recvQueue` is serial and the
  receive loop's block never returns, so the handler was never dequeued.
  Production logs showed 39,304 Discovery lines and zero health lines: the
  diagnostic built to catch queue starvation was itself dead from queue
  starvation. It must not go on `queue` either, since it has to survive a wedged
  beacon queue in order to report `tx_beacons=0`. It owns `healthQueue` for
  exactly that reason. Covered by `DiscoveryServiceQueueTests`.
- Do not give a media session's timers the same queue or thread as its read
  loop. `MediaSession` owns three contexts — read, write, timers — and the read
  loop never returns while running, so a keepalive or watchdog scheduled onto it
  is never dequeued. That is the same failure the discovery receive loop caused
  twice. A starved watchdog is the worst case here: a crashed viewer would leave
  the host's screen captured indefinitely with nothing saying so. Covered by
  `RemoteDesktopQueueTests` on both platforms, which count seams reachable only
  from the timer path.
- Do not rebuild a media frame header to use as AEAD associated data. The AAD is
  the 22 header bytes exactly as received; reserved flag bits 3-7 must be ignored
  for interpretation but preserved byte-for-byte, so a normalised re-encode
  differs by one byte against any peer that sets one and fails every tag check.
  Both `MediaFrameHeader` types keep `rawFlags` beside the masked view for this.
- Do not compute a media frame's `length` from the plaintext. It is
  `18 + sealedPayloadCount`, tag included, and the length lives inside the AAD —
  getting it wrong is off by exactly 16 and every frame fails on the peer with no
  other symptom. `encodeFrame`/`EncodeFrame` is the only sanctioned constructor.
- Do not advance a single byte after matching an H.264 start code. A 4-byte
  start code *contains* a 3-byte one at offset+1, so a scanner that does not
  consume the whole code finds a phantom unit inside every 4-byte code and
  reports exactly twice as many NAL units as exist. The tell is suspiciously
  equal 3-byte and 4-byte counts in the same stream. Both `H264Bitstream`
  scanners consume the full code; `H264BitstreamTests` asserts the count against
  a real encoder artefact.
- Do not split an H.264 stream into access units on access unit delimiters or
  parameter sets. VideoToolbox emits no AUDs at all and parameter sets only at
  IDRs, so an AUD/SPS split collapsed a 60-frame stream into 2 units and the
  Windows decoder emitted almost nothing. **A slice (NAL type 1 or 5) is the
  access unit boundary**; any SPS/PPS/SEI ahead of it belongs to it.
- Do not add a `remote_decline` reason on one platform only. The token set is
  fixed by PROTOCOL.md — `declined`, `busy`, `unsupported`, `disabled`,
  `no_encoder`, `timeout` — and the Windows enum carried only two of the six for
  a while, which meant that side had no way to say `declined` or `timeout`: the
  two a consent prompt actually produces. The tokens are spelled out in
  `ToToken`/`Parse` rather than derived from the enum names, because
  `no_encoder` is not `NoEncoder` lowercased and the two platforms have to agree
  byte for byte. Covered by `EveryDeclineReasonRoundTripsThroughItsWireToken`.
- Do not end a remote-desktop session by dropping the `MediaSession` reference.
  Forgetting it leaves the socket open, so the peer never learns: their
  indicator stays up, their capture keeps running, and the registry keeps the
  session id in flight so the next invite is refused as `busy` — which presents
  as "it worked once and now it will not start again". Call `stop()`/`Stop()`,
  which closes the socket (the one signal that always arrives, because a
  crashing peer sends nothing else), and send `remote_end` alongside it for the
  reason. Both platforms route every exit through one place — `announceEnd` on
  macOS, `AnnounceEnd` on Windows — because a session can end from six
  directions and doing it per call site is how five of them forget.
- Do not replace a `MediaSession`'s `OnClosed`/`onClosed` handler. `AttachInbound`
  already installs one that frees the registry entry, so overwriting it strands
  the peer as in-flight forever. Compose: call the previous handler, then your
  own. Covered by `AClosedSessionFreesThePeerForANewInvite`.
- Do not leave `hidesOnDeactivate` at its default on a remote-desktop viewer
  panel. `NSPanel` hides itself when its app deactivates, which is right for a
  utility palette and wrong for a window showing another machine's screen —
  clicking any other app makes the thing you are watching vanish, and somebody
  driving a remote machine is by definition not activating this app.
- Do not open a remote-desktop accept window after sending `remote_accept`. The
  peer may attach the instant it reads the answer, and a `media_attach` with no
  matching window is dropped and the connection closed — so the wrong order
  fails only when the network is fast enough to win the race, which is the worst
  kind of intermittent. `RemoteInviteCoordinator` opens the window first on both
  platforms, and both suites assert it by snapshotting the registry at the
  moment the accept frame is written.
- Do not start capturing when an invite is accepted. Capture begins when the
  viewer's `media_attach` actually arrives, so a peer that changes its mind
  never causes the host's screen to be read at all — the accept window simply
  expires. Agreeing is not sharing, and the gap between the two is a real
  network round trip.
- Do not let a malformed optional discovery field drop the datagram. A peer
  with a broken `caps` is still a peer, and rejecting its beacon removes it from
  the network entirely over a field that is optional by definition. Swift's
  decoder is tolerant by construction; `System.Text.Json` throws, which
  `ValidateDiscovery` catches as "drop it" — hence `TolerantStringListConverter`.
  The two must agree, because the peer that vanishes is always the one on the
  *other* platform. Covered by `ProtocolCapabilityTests` on both sides.
- Do not add a message-text marker prefix without updating every call site that
  inspects `text`. On macOS there are three — the sidebar's last-message preview,
  the editability guard in `AppModel`, and the chat row builder in `ChatView`.
  On Windows there are four — `AppModel.LastMessagePreview`, `AppModel.IsEditable`
  (which the bubble's context menu also reads, through the row),
  `MessageRowViewModel.From`, and `MessagingService.ReplyPreviewText`. One that
  forgets renders the raw JSON body at the user. `__FILE__:` marks an
  attachment and `__REMOTE__:` marks a remote-desktop audit record; both keep
  the stored history format unchanged, which is the whole reason for the trick.
  A marked text that will not decode is still an audit record and still must not
  show its JSON (`RemoteAuditRecord.SummaryOf`). Covered by `RemoteAuditTests`
  on both platforms.
- Do not store or show text from a peer, or from the keyboard, without
  `MessageBody.received`/`plain`. Until 2026-12-30 it was stored as it came, so a
  message reading `__FILE__:\\host\share\a.png` was an attachment (Windows signs
  in to that host just by looking at the path) and one starting `__REMOTE__:` was
  a "you stopped sharing your screen" record the peer had written. Check the new
  text of an edit too, not only the text it replaces. Compare markers with
  `StringComparison.Ordinal` or `MessageBody.HasMarker`: `StartsWith(string)`
  follows culture rules and skips zero-width characters. On Windows take an
  attachment's path from `AttachmentPath.Of`, never from the text, because forged
  ones may already be saved. Covered by `InboundTextTests` on both platforms.
- Do not leave `RemoteDesktopController.AppendAudit` unassigned. It is invoked
  with `?.`, so an unassigned sink fails silently: for all of v2.0.0 every
  Windows session raised its audit records into nothing, and no Windows thread
  ever said that a screen had been shared. `AppModel` assigns it beside
  `AnnounceEnd` and hops to the dispatcher, because records are raised on the
  socket and guard threads as well as the UI thread. No test can see the
  assignment, because `AppModel` cannot be constructed in MSTest.
- Do not hand an empty control frame to the JSON decoder. The keepalive **is**
  an empty frame on the control sub-channel — `MediaSession` sends one every 5
  seconds, and it exists precisely because a still screen sends no video to prove
  the link with. Decoding it produced one "undecodable control message" every
  five seconds for the life of every session, on both sides. Check for an empty
  payload before decoding.
- Do not forget to arm `MediaFrameReader.inputArmed`/`InputArmed` when control is
  granted. It is a second, transport-level gate on the receiving side, deliberately
  independent of the grant the session tracks — and it defaults to closed. Left
  unconnected, both apps agree control has been granted while every input frame is
  dropped at the socket with `input before control_grant`, which is exactly what
  the first real control session did. Arm it in `grantControl`/`GrantControl`,
  disarm it in the revoke path and at teardown.
- Do not decide whether to wire a `MediaSession`'s inbound callback from the
  session's role. `onFrame`/`OnFrame` lived inside macOS `start()`'s
  `presentsLocally` block, so a **host never set it at all** and silently
  ignored everything its viewer ever said: `control_request`, every input
  record, every keyframe request. Nothing logged it, because a host has nothing
  to say about frames it was never handed; video is one-way and `MediaSession`
  consumes the keepalives itself, so both ends looked healthy at 29fps for the
  whole session. It presented as "Request Control does nothing, anywhere". The
  transport and its routing are adopted together — macOS `adopt(_:)`, called by
  both entry points before `start` — so there is no role that can miss it.
  Covered by `testAHostWiresRoutingEvenWhenItsCaptureNeverStarts`.
- Do not subtract a peer's `capture_us` from your own clock and call it latency.
  The stamp is on the HOST's `Stopwatch`/mach timebase, so across two machines
  the difference is dominated by the gap between their two origins: the first
  real cross-machine session reported `latency_ms_avg=2813817527` — about 32.5
  days — in a window visibly keeping up at 29fps. A figure that wrong is worse
  than none, because it is still a number and somebody will act on it.
  `RemoteLatencyClock` keeps the session's smallest difference as the zero and
  reports delay above it, and `viewer_stats` prints `clock=shared` or
  `clock=rel` so the reading always says which it is. Self-view keeps its true
  capture-to-glass figure because there the clocks really are the same one.
- Do not write the remote-desktop audit trail from the host's chair regardless
  of role. A Mac that had spent ten minutes *watching* the Dell ended the
  session and recorded "You stopped sharing your screen." in its own history —
  not a wording slip but a false entry, in the one record a user consults to
  find out whether their screen was ever shared. `RemoteAuditRecord` carries an
  optional `viewing` flag (absent means host, so stored history needed no
  migration) and every sentence has both forms. Derived text is `[JsonIgnore]`
  on Windows and computed on read on both platforms: System.Text.Json serializes
  get-only properties, so the record used to store its own rendered `Summary`,
  which both diverged from the Swift bytes and froze wording into storage.
- Do not let a macOS control grant be given without saying whether this Mac can
  act on it. Input injection needs the **Accessibility** grant, a different TCC
  permission from the Screen Recording one the session already has — being given
  one says nothing about the other — and `CGEvent.post` fails silently without
  it. The user grants control, the peer's pointer does nothing, and neither end
  can tell that from a dead network. The control consent prompt reads
  `RemoteInputInjector.hasAccessibilityGrant` and says so, in plain chrome
  rather than the orange trust treatment, because a permissions note dressed as
  a security warning teaches people to dismiss security warnings. Note also that
  every rebuild of an ad-hoc-signed bundle is a new code identity, so both TCC
  grants drop and have to be given again.
- Do not route every inbound media frame to the video pipeline. Frames carry a
  channel — video, control, input, cursor, stats — and sending them all to the
  decoder worked only while nothing else was being sent: a control message handed
  to a decoder is not an error anywhere, it simply produces no picture. Both
  platforms dispatch on `frame.channel`/`frame.Channel` now, and input is gated
  twice over — a viewer has no injector at all, and the injector re-checks the
  grant at every call rather than trusting its caller.
- Do not scale `MOUSEEVENTF_ABSOLUTE` coordinates against the shared display.
  With `MOUSEEVENTF_VIRTUALDESK` the 0..65535 range spans the **whole virtual
  desktop**, so scaling against a 1920-wide shared display on a 3840-wide desktop
  puts a centre click at the left edge of the *second* monitor — exactly a factor
  of two, and completely invisible on any single-monitor machine. Resolve the
  normalized coordinate to a virtual-desktop pixel using the shared display's
  real origin (`DesktopDuplicator.OriginX/OriginY`, never an assumed zero), then
  scale that against `SM_XVIRTUALSCREEN`/`SM_CXVIRTUALSCREEN`. Covered by
  `AbsoluteCoordinatesSpanTheVirtualDesktopNotTheSharedDisplay`.
- Do not map remote input on a Mac with the capture's size. Capture is in pixels,
  possibly scaled down, and `CGEvent` takes points in the global space, so on a
  Retina display every click landed at twice its distance from the corner. Use
  `CGDisplayBounds` of the display being captured, read at each event because it
  moves, with its origin because it need not be the main one.
- Do not carry a `RemoteGrantState` from one session into the next. It is
  deliberately one-way — "a session that has ended stays ended" — and the macOS
  `RemoteDesktopSession` is a long-lived singleton, so reusing the value left
  `ended` true and made `accept()` refuse. The first session after launch worked
  and every one after it silently had no grant at all: the host granted control,
  the viewer logged that it had, and the capture view stayed switched off because
  the ladder had quietly refused to climb. `start(mode:)` builds a fresh one.
  Covered by `testASecondSessionGetsAFreshGrantLadder`.
- Do not discard the Bool from `grantControl()`. Logging "control_granted"
  unconditionally is how the viewer came to insist in its own log that it had
  control while the ladder had refused it — the one record that could have
  explained the silence said the opposite.
- Do not normalize remote-desktop input against the viewer's window. The picture
  is aspect-fitted, so there are letterbox bars whenever the window's shape does
  not match the remote screen's, and a click in a bar is not a click on the
  remote machine. Normalize against the video rectangle, and return nothing for
  a point in the bars rather than clamping it to an edge — clamping puts the
  pointer where the user did not aim. Both capture paths compute the fitted
  rectangle the same way their presenter does.
- Do not write a second key table for the reverse direction. `HidKeyMap` is the
  single source of truth on each platform and the capture side inverts it:
  macOS's `RemoteHidUsage` and Windows's `HidKeyMap.UsageForScanCode` are both
  built from the forward table at startup, because a second hand-written table
  is a second place for the same typo. On Windows the extended flag is part of
  the inverse key — keypad 7 and Home share scan code 0x47, and inverting on the
  code alone makes the arrow keys type digits. Covered by the round-trip tests
  in both suites.
- Do not leave a remote-desktop session holding keys. A session that ends
  mid-chord leaves the host with whatever was down, and a machine with Alt or
  Command stuck behaves as if possessed — the user's first instinct is to blame
  their keyboard. Both injectors expose `releaseEverything`/`ReleaseEverything`
  and every teardown path calls it first, before capture stops. The viewer side
  lifts held keys too, when focus leaves and when capture stops: releasing a key
  outside the window means the key-up is never seen and so never sent.
- Do not drop a mouse-button release because the pointer has left the picture.
  Only a *press* in the letterbox bars means nothing. The release belongs to a
  button that is already down on the host, and ignoring it left every drag that
  ended outside the video still dragging. `RemoteHeldInput` on both platforms
  knows which presses were sent. And do not count on `resignFirstResponder` for
  Cmd+Tab: the window stops being key but the view stays its first responder, so
  the macOS viewer also watches `didResignKey` and `didResignActive`. Covered by
  `RemoteHeldInputTests` and `RemoteInputCaptureTests`.
- Do not change a scroll sign on one side to fix a direction. The wire says
  `dy > 0` is up and `dx > 0` is left, which is what every released viewer sends;
  a host converts to its own system. Windows agrees vertically and is opposite
  horizontally. PROTOCOL.md → Scroll Direction has all four pairs.
- Do not register the remote-desktop kill shortcut through an `NSEvent` global
  monitor. That route needs the Accessibility grant, and the shortcut exists to
  work when things have gone wrong — including a grant that was never given or
  has been revoked. Carbon's `RegisterEventHotKey` needs no permission and fires
  whatever app is frontmost, which is the requirement: a host being actively
  controlled is by definition not looking at our window. The combination is
  `⌃⌥⌘⎋`, it lives in `RemoteKillSwitch`, and WS7's viewer-side capture must
  consult `RemoteKillSwitch.reserved` and never put it on the wire.
- Do not subtract a peer's `capture_us` from your own clock and call it latency,
  and do not stop at calling the result useless. Both clocks are
  monotonic-since-boot with unrelated origins, so the difference is mostly the
  gap between two boot times — measured, on the two machines here, at **32.57
  days**. `ping`/`pong` have been in PROTOCOL.md since WS1 for exactly this and
  went unimplemented for eleven workstreams; they now carry each side's own
  clock (**a `pong` must never echo the ping's timestamp** — that yields an
  offset of zero, which looks like two perfectly synchronised machines).
  `RemoteClockSync` keeps the lowest-RTT sample, because a sample's error is
  bounded by half its round trip and averaging drags the best one back towards
  the queued ones. With it, the same link reads 26–31ms glass to glass.
- Do not enforce the protocol's two-frame rule inside a codec. "Never buffer
  more than two video frames anywhere" is about queues, and **a hardware
  encoder's pipeline is not a queue** — it is fixed latency. An async MFT issues
  one `METransformNeedInput` per slot and holds several frames by design; the
  Quick Sync encoder here measures a steady-state depth of 2 and refuses nothing
  at 8, so a cap of 2 would sit exactly on the limit and refuse on any jitter.
  The encoder gets a *runaway* guard (`VideoFrameBudget.pipelineCapacity`) and
  reports `peak=`, which is the only view anything has of the codec's own
  contribution to latency; the places that genuinely queue keep
  `protocolCapacity`. The five places and what bounds each are tabulated in
  PROTOCOL.md.
- Do not wait for a broadcast in a message-only window. `HWND_MESSAGE` windows
  receive none, so `RemoteSessionGuard`'s `WM_POWERBROADCAST` case had never run
  and a sleeping host did not end its session. `RegisterSuspendResumeNotification`
  delivers it to the window by handle.
- Do not root a Win32 window procedure for a shorter lifetime than the window
  class. A class registered by a process stays registered until the process
  exits, so the second session's `RegisterClassExW` answers
  `ERROR_CLASS_ALREADY_EXISTS` and its window runs on the class the **first**
  guard registered — still pointing at that guard's delegate, long since
  collected. `RemoteSessionGuard`'s `WndProcDelegate` was an instance field for
  exactly one session too few, and the CLR ends the process with "a callback was
  made on a garbage collected delegate" through `Environment.FailFast`: no
  exception, no handler, nothing in the crash log. It fired inside
  `CreateWindowExW`, because the procedure runs for `WM_NCCREATE` before that
  call returns, so it presented as "the second remote-desktop session of a run
  kills the app about a second after it starts" — and, because the process died
  before the two-second stats timer, as a host that produced no video and no
  `encoder_stats` line to explain it. **That second symptom is a trap: it reads
  exactly like an encoder that is not producing frames, and was misdiagnosed as
  one.** A silent death with no log line is a dead process until proven
  otherwise — check `Get-WinEvent -ProviderName ".NET Runtime"` before blaming
  the pipeline. The delegate is now `static readonly` and the per-session state
  is found from the HWND.
- Do not enumerate `ThreadLocal<T>.Values`. It threw
  `ArrayTypeMismatchException` out of `List<T>.AddWithResize` the moment a user
  pressed Stop Sharing on a second session: slots belonging to the previous
  session's capture thread, which has since exited, are recycled between
  `ThreadLocal` instances of different `T`, and enumerating walks into one typed
  as something else. It is a crash in the runtime's bookkeeping, not in ours, and
  there is no way to ask it to be careful. `H264Encoder` keeps its own
  lock-protected list of the `ICodecAPI` RCWs it handed out and releases from
  that, which also removes the race against a thread still creating a value while
  teardown enumerates.
- Do not identify or address a peer by an IP address. DHCP recycles LAN
  addresses between machines — over four days the Dell used three addresses and
  Ari used eight, one of them the Dell's current one. The **identity key** is the
  only stable name a device has, and every conversation, history bucket,
  archived/hidden entry, draft, typing state and transfer queue is keyed by it.
  On 2026-09-24 the remote-desktop button on both platforms sent its invite to
  Ari: macOS posted to the conversation's remembered IP, and Windows asked
  "which peer is at this conversation's IP?", so the header's name, online dot
  and availability were Ari's too. The same lookup chose the key `sendMessage`
  encrypted to — a thread whose address had been handed on could encrypt to the
  wrong person. The address comes from the live discovery record for the key at
  the moment of sending (`liveAddress(forPeer:)` / `LiveAddress`), and an
  offline peer has none: its message is queued and relayed, never dialled at a
  remembered address, where another device would take the write and silently
  drop it. The media attach dials the authenticated source of the accept.
  Covered by `PeerIDTests`/`PeerIdTests`, `peer_id_vector.json` and
  `testTheMediaChannelDialsWhereTheAuthenticatedAcceptCameFrom`.
- Do not file an unencrypted packet under the key it claims without checking
  where it came from. `typing`, receipts and `delete_message` carry
  `sender_public_key_b64` as plain text, and public keys are public; filed by
  claim alone, any host could type into, tick, or blank messages in anybody's
  thread. They are accepted only from an address that key is known at
  (`isBoundAddress`/`IsBoundAddress`). Encrypted packets prove the key by
  decrypting and need no such check — which is also why `handleText` decrypts
  *before* its duplicate check: answering a forged duplicate with a receipt
  told a stranger which message ids exist. Covered by `ClaimedSenderBindingTests`.
- Do not let the test suites reach the real history file. Both suites exercise
  `HistoryStore.shared`/`HistoryStore.Shared` directly, the test process can
  open the real key, and a save during a test wrote a 1970-dated thread under
  `192.168.99.77` into a user's actual history. `HistoryStore` points itself at a
  temp file when XCTest/MSTest is loaded; keep new persistence singletons behind
  the same guard — `TestIsolation` on both platforms, which `ConfigStore`,
  `KeyManager` and the logger use too.
- Do not let the test suites write the real logs. Only the logger's own tests
  set `_testLogDirectoryOverride`/`TestLogDirectoryOverride`; every
  `MessagingService` and remote-desktop test logs through the default, so
  `swift test` and `dotnet vstest` appended their own `# Session` headers and
  `typing from 192.168.1.31 dropped` lines to the running app's `client.log` and
  `remote.log` — the files a user exports into a bug report. Under tests
  `NetLogger`/`LanLogger` default to a per-process
  `lanmessenger-tests-<pid>-logs` in the temp directory, so a tearDown that
  resets the override to nil lands there, not in the real directory. Windows
  `ConfigStore.LogsDirectory` defers to the logger, as macOS's always did, so
  nothing resolves a log path the guard misses. Covered by `TestIsolationTests`
  on both platforms.
- Do not refuse a new remote-desktop invite because another is pending. A
  single app-wide pending slot turned one misdirected invite into a dead button
  for every contact for sixty seconds. A new request supersedes the pending one
  (withdrawn with `remote_end`, so a prompt that did land closes) unless it is
  the same key at the same address, which is said again rather than ignored.
- Do not compute a status and bind it to nothing. `remoteInviteStatus` /
  `RemoteInviteStatus` — waiting, declined, unreachable, timed out — existed
  from the day the invite exchange was written and no view ever read it, so
  every outcome, including a working invite waiting for an answer, looked like a
  button that did nothing. It replaces the header's Online caption in the
  target's conversation only, matched by key.
- Do not record a clean channel close as a fault. A peer pressing Stop closes the
  socket with no error; a network that went away closes it with one. Passing the
  same reason for both wrote "the session ended because the network connection
  was lost" into the history of every session the *other side* ended
  deliberately — one line below a log entry that already said `peer ended`.
  `RemoteStopReason.forChannelClose`/`ForChannelClose` takes the fault and the
  caller's fallback, on both platforms.
- Do not hand a session a new channel before checking that it is free, and do
  not let a consent prompt's answer apply to "the current session". A second
  viewer used to replace the live transport and only then be refused, which left
  the first viewer's socket open, still able to send input, with nothing
  referring to it. An old control prompt gave the keyboard to whoever was
  connected by then. Both platforms refuse first, close what they refuse, ignore
  frames from any channel but the current one, and match a prompt's session id.
  Covered by `RemoteDesktopSessionTests` and `RemoteDesktopControllerTests`.
- Do not discard a captured frame because its slot has not come. Capture is
  change-driven, so the last change before the screen goes still is the one that
  is never repeated: drop it and the viewer looks at the picture before it for
  as long as nothing moves. `FramePacer` keeps it and sends it when it is due. An
  encoder that has no room must say so for the same reason (`Encode` returns
  false).
- Do not treat every lost `IDXGIOutputDuplication` alike, or retry one in a
  tight loop. It is lost at every UAC prompt, lock and mode change, and cannot be
  made again until that is over; one failed attempt used to leave the loop
  spinning on null, taking a core and writing the log. `CaptureRecovery` spaces
  the attempts and gives up after a limit, and the size is read again afterwards,
  because a mode change is one of the causes.
- Do not treat an absence of captured frames as a fault. `SCStream` and DXGI
  Desktop Duplication are both change-driven: a screen with nothing moving on it
  delivers no frames at all, indefinitely, and that is correct. A watchdog,
  viewer or reconnect timer that reads silence as failure tears down a perfectly
  healthy session the moment the user stops typing. The keepalive and stats
  sub-channels exist precisely so liveness is never inferred from video.
- Do not let a capture source's restart path share a queue with its frame
  delivery. `ScreenCaptureSource` keeps `frameQueue` for SCK and `controlQueue`
  for start/stop/restart, and blocks on stream teardown on the latter — the
  restart has to run while delivery is wedged, which is exactly when it is
  needed, and teardown must never block the queue SCK is delivering to. Same
  family as the `DiscoveryService` and `MediaSession` rules above.
- Do not drive an asynchronous MFT synchronously. `MF_TRANSFORM_ASYNC_UNLOCK`
  grants permission to drive a hardware encoder the async way; it does not make
  it behave like a synchronous one. An async MFT tells you when to act:
  `METransformNeedInput` means you may call `ProcessInput` exactly once,
  `METransformHaveOutput` means you may call `ProcessOutput` exactly once, and
  both arrive on the MFT's `IMFMediaEventGenerator`. Calling either at any other
  moment returns `E_UNEXPECTED` (0x8000FFFF) forever. On the test machine's
  `IntelAr Quick Sync Video H.264 Encoder MFT` that produced 34,731 identical
  error lines in fifty seconds and not one frame, while the viewer sat on
  "waiting for first frame". `EncoderKind` already distinguishes `HardwareAsync`
  from `HardwareSync`/`SoftwareSync`, and `H264Encoder` keeps both drive loops —
  the synchronous one is still what a machine with no Quick Sync uses.
- Do not log a repeating unrecoverable error and carry on. A fault that recurs
  every frame without recovering is not a log line; it is the end of the
  session. Left to spin it pegs a core, evicts everything else from the log, and
  presents to the user as a window that never does anything. `H264Encoder`
  counts consecutive failures, logs the first, and raises `OnFatalError` at
  `MaxConsecutiveFailures` so the session stops with a reason attached.
- Do not call Media Foundation's `ProcessOutput` before setting an output media
  type on the decoder. Without one it answers every call with
  `MF_E_TRANSFORM_TYPE_NOT_SET` (0xC00D6D60) and emits nothing, forever —
  including the `MF_E_TRANSFORM_STREAM_CHANGE` you were hoping to discover the
  real format from. Set a placeholder NV12 type up front and let the stream
  change correct it. In the same path, `MF_E_NOTACCEPTING` (0xC00D36B5) is
  normal flow control, not an error, and input samples without timestamps are
  buffered forever. All four are recorded in `spikes/README.md`.
- Do not compute an NV12 chroma offset from the height you are displaying. The
  planes are laid out with the *surface* height, and H.264 codes in 16-pixel
  macroblocks, so a 1080-line picture lives in a 1088-line surface and chroma
  begins after all 1088 rows. `MF_MT_FRAME_SIZE` reports the surface;
  `MF_MT_MINIMUM_DISPLAY_APERTURE` reports the rectangle worth showing, and
  cropping to it without carrying the surface height along moves the chroma read
  eight rows out of place. The picture stays perfectly sharp — luma is untouched
  — and every colour in it is wrong, which reads as a broken decoder rather than
  as arithmetic in the presenter. `DecodedVideoFrame` carries `SurfaceHeight`
  beside `Height` for this, and `Nv12Converter.ToBgra` takes both. Covered by
  `ChromaIsReadFromTheSurfaceHeightNotTheDisplayHeight`.
- Do not pass `MFCreateMemoryBuffer` straight into `AddBuffer`. The create
  returns a reference **the caller owns**, and `AddBuffer` takes its own rather
  than adopting yours, so `sample.AddBuffer(MFCreateMemoryBuffer(size))` leaks
  one native buffer every time it runs. Per frame at 1080p that was 208MB a
  second and 15GB in ninety seconds, in the decoder and the encoder alike. It is
  invisible from the C#: the code reads correctly, the managed heap stays flat,
  and only the process total moves — which is why `viewer_stats` reports `gc_mb`
  beside `ws_mb`. A flat managed heap under a climbing process means the leak is
  native and reading the C# will not find it.
- Do not allocate a frame-sized buffer per frame. At 1080p that is a few
  megabytes, which lands on the Large Object Heap — not compacted, and swept
  only on a gen2 collection. The capture converter and the decoder were each
  allocating one per frame, about 80MB a second between them; ten minutes of
  self-view took the process to **32GB of private commit** and the machine to
  668MB free. The visible symptom was not the app at all: `csc.exe` began
  exiting with code -1 during the WinUI build, and MSBuild reported the inline
  task it had failed to compile as `MSB4036: task not found`, which names
  neither memory nor LAN Messenger. Both paths now grow one buffer on demand and
  reuse it, which is safe because `CapturedFrame.Nv12` is consumed inside the
  capture-loop iteration that produced it and `DecodedVideoFrame` is documented
  as valid only until the next decode.
- Do not pace a capture loop with `Thread.Sleep`. It rounds up to the system
  timer granularity, 15.6ms by default, so a requested 21ms becomes about 31ms
  and a loop with 12ms of work in it settles at 21fps while believing it is
  asking for 30. `AcquireNextFrame` is already the correct wait: it blocks until
  the desktop actually changes, costs nothing while waiting, and does not round.
  Duplication has to be drained regardless — an unreleased frame blocks the next
  acquire — so pace by declining the colour conversion, not by declining to
  acquire. Frames then arrive as fresh as the compositor can make them, which
  the `age_ms` figure in `capture_stats` reports.
- Do not hard-code an H.264 NAL length prefix size. Read it from the format
  description. VideoToolbox emits 4 in practice, which is exactly why
  hard-coding it survives testing and fails later against another encoder. The
  sole exception is `H264Decoder.nalLengthSize`, where the same value is written
  into the format description and the length prefixes we author ourselves.
- Do not put H.264 parameter sets in the `CMVideoFormatDescription` *and* the
  sample data. VideoToolbox treats the duplicate as a decode error rather than
  as redundancy, and the error surfaces as a picture that never appears.
  `H264Bitstream.annexBToAVCC` drops SPS/PPS/AUD by default for this reason;
  passing a narrower `dropping:` set re-introduces the bug.
- Do not enqueue to an `AVSampleBufferDisplayLayer` without clearing
  `requiresFlushToResumeDecoding`, and do not clear it from only one place. The
  layer silently discards everything enqueued while the flag is set, and it is
  set by occlusion and focus loss — this is the "video froze after I switched
  apps" bug. `SampleBufferVideoPresenter` checks it before every enqueue *and*
  hooks `NSApplication.didBecomeActiveNotification`, because screen capture is
  change-driven on both platforms and a still screen sends no frames for the
  enqueue check to run on. Every flush must be followed by a keyframe request.
- Do not delete `windows_h264_sample.h264` from either test directory. It is
  real Microsoft H264 Encoder MFT output and cannot be regenerated without the
  Windows machine; it is the only thing that tests the Annex-B converter against
  something other than our own output.
- Do not drop the in-progress video frame when the two-frame budget is full. Once
  its first fragment is on the wire the peer is reassembling it, and abandoning it
  leaves a dangling `fragmented`-without-`final` that desyncs their reassembler
  permanently. Drop the queued frame, which is also the staler one.
- Do not remove SHA256 sidecar support from updaters; combined releases may only
  expose installer assets while sidecars live on per-platform releases. The
  checksum is required: without a match nothing is installed, so a per-platform
  release must never be published without its `.sha256`.
- Do not let the updater give up the running version before the new one is
  known to be good. macOS prepares and checks the new app beside the old one and
  its helper script puts the old one back on any failure; Windows exits only
  once the installer is really running, and a script reopens the app if the
  installer fails. The app that did the update is gone by then, so the *next*
  launch reports the failure. Covered by `UpdateSafetyTests` on both platforms.
- Do not make the only capture of SwiftUI's `openWindow` action live in
  `ContentView`. If the app relaunches with its window scene unmaterialised —
  a login-item start, or a restore of a session whose window was closed with the
  red X — `ContentView` never appears, the action stays nil, and the Dock icon
  becomes inert: every click runs `showMainWindow()`, finds no window to raise
  and no action to create one, and returns. The `MenuBarExtra` label always
  renders, so it must keep capturing it too.
- Do not treat the Dock activation policy as set-once. AppKit promotes an
  `.accessory` process back to `.regular` by itself (window-scene creation,
  modal panels, updater relaunch) and posts no notification for it, so a stray
  Dock icon reappears for a user who switched it off. `DockPolicyGuard` owns the
  policy and re-asserts it; route changes through it rather than calling
  `NSApp.setActivationPolicy` directly.
- Do not draw the menu bar's unread dot as a SwiftUI overlay on the symbol, and
  do not attach it to the status item's button. `MenuBarExtra` gives its label's
  `NSImage` to the button as-is (the button has no subviews). The old
  `ZStack { Image(systemName:); Circle().fill(.red) }` label reached the button
  as a *template* image the same 17x15 size as the bare symbol with zero red
  pixels in it, so the dot was never visible — it is gone or flattened to the
  glyph's ink, which a template is. Colour reaches the menu bar only through a
  non-template image, so `MenuBarGlyph.unread` draws itself and is handed to
  `Image(nsImage:)`. Two things follow. Tint the glyph from `NSColor.labelColor`
  inside the drawing handler, never from `NSApp.effectiveAppearance`: the handler runs under the
  *button's* appearance, and the two disagree (a dark wallpaper gives a
  vibrant-dark bar while the app is still Aqua). And bake the dot into the image
  rather than adding a subview, because a status item is replicated onto every
  display's menu bar and the replicas draw the image, not the button's children.
  The unread canvas is one point wider than the glyph on purpose: AppKit lays a
  non-template image out a point narrower than a template of the same size
  (33pt vs 34pt), which would shift every item to the left on each new message.
  Covered by `MenuBarGlyphTests`, which render the image under all four menu bar
  appearances and sample pixels. Not covered: how it looks on a real bar.
- Do not let two copies of the Windows app run, and do not call
  `AppNotificationManager.Default.Register()` before subscribing
  `NotificationInvoked`. With no subscriber at that moment Windows answers every
  toast click by starting a new process, and nothing stopped that process from
  being a second whole app. The TCP listener sets `ReuseAddress`, which on
  Windows lets both bind 54232 and gives each connection to only one of them, so
  the user saw "it doesn't show up on the one that's open, I have to click the
  popup": the clicked-open copy had only read the message from disk. Both copies
  also save whole history and config files over each other. Quitting has to free
  the port before the name (`MainWindow.BeginQuit`), and has to end the process:
  WinUI keeps it alive while any window, such as an image preview, is still open,
  and that leftover would go on taking messages. `SingleInstance`
  (a named mutex and event) is taken first thing in `App.OnLaunched`; a second
  launch asks the first to show its window and exits. A start that fails must
  release it and exit, or an invisible process turns away every later launch.
  `smoke-test.ps1` stops the copy the silent installer starts for the same
  reason. Covered by `SingleInstanceTests`; the toast click itself is not.
- Do not call a WinRT picker (`FileOpenPicker`, `FileSavePicker`,
  `FolderPicker`) from the Windows app. They route through a shell-broker COM
  surrogate that throws `COMException 0x80004005` in this unpackaged process,
  and every call site is an `async void` click handler, so the throw is
  unhandled and kills the app. Export Logs did exactly that — the crash landed
  precisely when a user was trying to collect a bug report. Use
  `Win32FileDialog` (`GetOpenFileNameW` / `GetSaveFileNameW` /
  `SHBrowseForFolderW`), from the UI thread, never inside `Task.Run`.
- Do not cache a decoded image by file path alone. A bubble stores only an
  absolute path, so when a file is overwritten in place — re-exporting an image
  under the same name and sending it again is the ordinary case — a path-keyed
  cache keeps showing the version decoded first while the peer receives the new
  bytes, and the sent bubble silently disagrees with what was transmitted. On
  Windows that cache is XAML's own, keyed by URI for the life of the process:
  every `BitmapImage` for a mutable path needs
  `CreateOptions = BitmapCreateOptions.IgnoreImageCache` assigned *before*
  `UriSource` (setting `UriSource` starts the decode, and the options are read
  at that moment); fixed app assets such as the tray `.ico` may keep the cache.
  On macOS the cache is ours — `ThumbnailCache` keys on path plus the file's
  modification date and size, and must keep doing so.
- Do not decode a received picture with `NSImage(contentsOf:)`, or with a
  `BitmapImage` that sets only `DecodePixelWidth`. Its size is whatever the
  sender wrote in the header: a 50 KB PNG can claim 20,000 × 20,000 and cost
  gigabytes. Go through `BoundedImage` / `ImageDecodeLimit`, which refuse an
  absurd claim before decoding. Downsampling alone is not enough: ImageIO
  unpacks a GIF or an interlaced PNG whole before it scales it down. On Windows a
  bad picture is reported by `ImageFailed`, never by an exception, so a `try`
  around the load catches nothing and leaves an empty bubble.
- Do not use SwiftUI's `VideoPlayer`. It lives in `_AVKit_SwiftUI`, which needs
  AVKit loaded but does not load it, and the linker drops an AVKit that no code
  refers to, whatever the build settings say, so clicking a film ended the app.
  `MoviePlayerView` names `AVPlayerView` itself, which is what keeps the link.
  Check with `otool -L`, not by reading `Package.swift`.
- Do not take "the window is open" to mean "the user is reading". It must be in
  front too, or a message is reported read to its sender while the user is in
  another app. `ReadingState` holds the rule: on Windows for toasts and read
  receipts alike (`MarkShownConversationRead` applies it when the window comes
  forward), on macOS for notifications, where `ChatView` gates read receipts on
  `controlActiveState` to the same effect.
- Do not ask which conversation is selected after an `await`. The user may have
  opened another one: a pasted or dropped file went to whichever chat was open
  by the time the clipboard had been read. Note the target first.
- Do not choose an avatar colour with a per-process hash. Swift's
  `String.hashValue` and .NET's `string.GetHashCode()` are both reseeded on
  every launch, so each contact changes colour at every restart and the two
  platforms never agree. Windows had this and moved to FNV-1a; macOS kept
  `abs(name.hashValue)`, which can also trap on `Int.min`, over a different
  seven-colour palette. Both now go through `AvatarPalette`: 32-bit FNV-1a over
  UTF-16 code units, `% 2147483647`, then `% 8` into the eight `avatar-*`
  tokens. macOS must walk `name.utf16`, because that is what C#'s
  `foreach (char c in name)` walks: `utf8` disagrees on every non-ASCII name and
  `unicodeScalars` on most emoji. Both suites assert the shared
  `avatar_palette_vector.json`.
- Do not add a `DllImport` whose managed method name isn't the real exported
  entry point (or set `EntryPoint` explicitly). The failure is
  `EntryPointNotFoundException` at the first call, not at load, so it looks fine
  until the feature runs — `SetForegroundWindowInternal` in the screenshot
  region overlay crashed the app the moment the overlay opened. Nothing that
  runs inside a WinUI event handler may throw.
- Do not `await` inside a WinUI `DragEnter`/`DragOver` handler, and do not let
  one throw. Awaiting returns control to the drag source, which reads
  `AcceptedOperation` at that instant and takes the unset value as a refusal —
  the drop is never offered and later drags break too
  (microsoft-ui-xaml#8108). Inspect the payload in `Drop`, under a deferral.
  `DragUIOverride` is null for some sources and throws a bare `COMException` on
  others; an unhandled throw out of a drag handler ends the process. Registering
  drop handlers only on the page root is also not enough — the `ListView`
  covering the thread has its own class handling for these events, so
  `ChatPage.WireDropTargets` re-registers them on the children with
  `handledEventsToo`.
- Do not raise a SwiftUI preference from inside a `.background()` or
  `.overlay()` subtree and expect `onPreferenceChange` to see it. On macOS 13/14
  the value stays at its default forever, silently. `ChatView`'s scroll geometry
  depends on this: the content-edge sentinels are real siblings inside the
  `ScrollView`, and the viewport height is written from `onAppear`/`onChange`
  rather than through a second preference key.
- Do not scroll a thread to the bottom exactly once and assume it landed. The
  new row has not been laid out when the "a message arrived" callback runs, so
  the scroll hits the *old* bottom, and a media bubble grows again hundreds of
  milliseconds later when its thumbnail decodes. Both platforms repeat the
  scroll for ~0.6 s (`ChatView.pinToBottom`, `ChatPage.ScrollToBottomSettled`)
  and separately follow content growth while pinned.
- Do not decide "is the reader at the bottom?" by measuring at the moment of
  the event. Measured mid-settle, or in the same pass as content that just
  grew, the reading is "adrift by exactly what changed" — the thread unpins
  itself and then never follows another message. Keep the latched
  `pinnedToBottom` / `_pinnedToBottom` flag and only let a reading taken at
  rest, with the content the size it already was, clear it. On macOS this is
  why both content edges travel in ONE `ScrollGeometryKey` preference: split
  across two callbacks, the distance can arrive before the height it belongs
  to, and growth becomes indistinguishable from a user scrolling away.
- Do not order the updater's release feed by publish date or tag style. Both
  pickers sort by semantic version descending and use "combined first, then
  newest published" only as a tiebreak *within* one version. A combined release
  exists only once both platforms have published, so a date-ordered,
  combined-first scan prefers an older combined release over a newer
  `windows-v`/`macos-v` pre-release and reports "up to date" with a newer
  installer sitting in the feed. Windows shipped that bug until 2026-09-19.
- Do not let one platform's tag be read as the other's version. The platforms
  version independently, so `extractVersion`/`ExtractVersion` return "" for a
  tag naming only the other side — otherwise `macos-v1.9.0` reads as Windows
  1.9.0 and its changelog appears in the Windows update panel under a version
  Windows never had. Covered by `UpdateNotesTests`.
- Do not show only the newest release's notes when an update skips versions.
  A user several builds behind gets one release's changelog and no sign the
  others existed. `mergedReleaseNotes`/`MergedReleaseNotes` merge every release
  above the installed version and at or below the offered one, de-duplicated
  (each build appears as both a platform pre-release and a combined release).
  The upper bound is not optional: without it the panel advertises changes the
  download does not contain. Covered by `UpdateNotesTests`.
- Do not shrink the attachment drop target back to the composer strip, and keep
  every attachment route (picker, screenshot, drop, paste, drag-out) converging
  on `sendFile`/`SendFile` so queueing, offline persistence, and history stay
  identical. Paste precedence is files → bitmap-without-text → text; treating a
  bitmap that arrives alongside text as an attachment breaks ordinary text
  pasting from browsers, Word, and Outlook.
- Do not open or accept a TCP socket on macOS without
  `SocketOptions.suppressSigpipe`. Writing to a peer that has just gone away
  raises SIGPIPE, whose default action ends the process: no exception, no crash
  report, and the app simply disappears because somebody else closed a laptop.
  Accepted sockets inherit it from the listener. Covered by
  `SocketOptionsTests`.
- Do not send an interrupted file again under the same `transfer_id`. Windows up
  to 2.2.5 keeps the temp file of a dropped transfer open until it restarts,
  cannot create a second one of that name, and drops the retry in silence while
  the sender shows Sent. `FileTransferService` gives it a new id, and its bubble
  follows (`FileBubbles.rename`/`Rename`).
- Do not infer a file's status from anything but its own transfer and its own
  receipt. Both apps used to promote every outgoing file in a thread when a later
  message was delivered, so a file the peer had rejected showed Delivered or
  Read. A receiver sends no receipt for a file it could not save, and that
  missing receipt is the only sign the sender gets.
- Do not write generated attachments (screenshots, pasted images) to the system
  temp directory. History stores absolute paths, and temp is swept between
  reboots, so the bubble becomes "File no longer available" the next day.
- Do not assume re-posting to the relay under an existing `message_id` replaces
  anything. The first copy stays, the answer is still `"ok":true`, and the peer
  receives the superseded text. Supersede a relay copy with a *new* record
  (a control record), never by re-uploading the old id. The same id is right only
  for the same message once its copy has expired, and only when the Worker
  answered `"tracked":true`: an older one cannot say that the first copy was
  collected, so the re-post brings back a message its reader may have deleted.
- Do not queue a message only after its send has failed. Quitting while it said
  "Sending" lost it, with nothing anywhere to show for it. `sendText`/`SendText`
  saves to `pending_messages` first; a LAN write, a receipt or the relay's
  `collected` takes it out. Covered by `testAMessageIsSavedBeforeItsFirstAttempt`
  and its Windows twin.
- Do not write an id to `DeliveredLedger` when a message is received. It is for
  ids that have *left* history. Noted on receipt, a crash before history is saved
  loses the message and has its re-send refused as a duplicate.
- Do not let an inbound `edit_message` or `delete_message` rewrite or blank one
  of our own outgoing messages. The peer knows every `message_id` we ever sent them, so without the
  `requireIncoming` gate in `HistoryStore.applyEdit`/`ApplyEdit` a peer can
  silently rewrite what we said in our own transcript. Covered by
  `MessageEditTests`.
- Do not make release-notes generation fall back silently. The changelog
  boundary must be a ref git can resolve — not an unpublished draft's tag, and
  not the release currently being built — and a failure must warn and fall back
  rather than emit "no user-facing changes", which is indistinguishable from a
  genuinely empty release. That bug shipped empty notes for every pre-release.
- Do not treat generated Xcode project files as source.
- Do not put an `AcrylicBrush` (or a material) on message bubbles. Acrylic is
  only for chrome that has app content moving under it — header, composer,
  transfer banner, jump button. Bubbles and the Windows sidebar panel use
  translucent solid brushes: only the wallpaper is behind a bubble, and dozens
  of blurred surfaces in a virtualised list cost frames nobody can see.
- Do not paint the screen-sharing indicator in its state colour. It is a
  neutral, solid `hud-surface` HUD, identical in both themes. The state shows
  as the status dot (plus a coral outline for control), and the only filled
  colour is the Stop Sharing button. A full amber or red bar reads as an alarm,
  and an alarm that stays up for a whole session stops being seen.
- Do not make the remote-desktop Allow button primary or give it a shortcut.
  Decline stays the default on both platforms, and the warning colour appears
  only for an unexpected key.
- Do not give `MessagesList` a background brush. The wallpaper and its glows
  are painted by `ThreadBackground` behind it, and the list padding, not a
  margin, keeps the first and last messages clear of the floating chrome
  (`ChatPage.UpdateThreadInsets`).
- Do not try to restyle a Fluent brush from App.xaml when the control reads it
  inside a visual-state storyboard. Those `ThemeResource`s resolve from the
  control's own tree and then the style's defining dictionary, never reaching
  the app's — tried in App.xaml's own `ThemeDictionaries` and in a merged
  dictionary, and a focused field kept the user's red Windows accent underline
  both times. Set them per instance (`ToggleSwitch.Resources`), or better,
  replace the template: text fields are `GlassTextFieldStyle` and have no
  Fluent underline at all.
- Do not put a `ContentDialog` back on Fluent's template. `GlassDialogStyle`
  carries its own, because Fluent's swaps whichever button is `DefaultButton`
  to `AccentButtonStyle` from a visual state — over the style we set, and no
  resource override reaches the Style it swaps in. That gave a square, green
  "Cancel" beside a round "Add Contact". Fluent's also lays a separator line
  and a second background above the buttons and stretches a lone "Done" across
  half the sheet. Ours keeps Fluent's part and state names, which
  `ContentDialog`'s code drives, and leaves `DefaultButtonStates` empty. A
  confirmation's destructive button is `GlassDestructiveButtonStyle` (glass,
  `danger-ink` label), not the solid `danger` fill, which is for the HUD's Stop
  Sharing only: a red slab in a confirmation looked like a toy.
- Do not let a sheet's scroll area cut its rows with a hard edge. Settings is
  the one sheet whose whole body scrolls, and at the startup 960×700 window it
  shows about half its content, so the viewport always slices something:
  "Reset" and "Change…" cut in half under the title, a group's panel sheared
  flat above Done. On the Dell that read as a broken sheet. Rows dissolve into
  the sheet over `space-24` at each end instead (`SheetScrollEdges`), and each
  edge shows only while there is content beyond it. WinUI has no opacity mask,
  so an edge is a gradient in the sheet's colour laid over the viewport, and it
  must end in *exactly* that colour or it draws the very line it removes. So:
  the Settings sheet is not acrylic (`GlassScrollingDialogStyle`, an opaque
  `glass-regular-fallback` ground; acrylic's colour depends on what is behind
  the smoke, 243 to 249 across one sheet), not `glass-thick-fallback` either
  (the `glass-thick` groups melt into it and read as outlines), and the edge
  colour is read from the ground and the sheen the sheet is painting at that
  height, never from a token: in dark mode the sheen alone is about 12 levels
  under the title. On any other ground the edges switch themselves off. Focus
  and caret bring-into-view requests are inflated by the same depth, so a
  focused field never lands inside a fade. Never answer this with a divider
  line; a line across the Settings sheet was an earlier complaint.
- Do not round a list row through `ListViewItem.CornerRadius` or the
  `ListViewItemCornerRadius` resource. Fluent's `ListViewItemPresenter` drew
  square hover, selection and focus highlights on the Dell whichever was set,
  per list or app-wide. Lists in glass use `GlassListItemStyle`, whose own
  template draws those states at `radius-row` and puts the focus ring on the
  same corners. `MessagesList` keeps Fluent's template with its highlight
  brushes transparent: a message row is not selectable, and the default laid a
  grey box across the thread behind the bubble under the pointer.
- Do not let a text field be the first focusable element in a scrolling sheet.
  Windows puts focus back on it whenever the window is re-activated, and the
  sheet scrolls back to show it: scroll down Settings, glance at another
  window, come back, and you are at the top. `SettingsPage`'s `ScrollViewer`
  is the first tab stop instead, which also lets Page Down scroll it.
- Do not give a XAML `Border` or `TextBox` `radius-pill` (999). XAML does not
  clamp radii the way CSS does, so 999 on a wide, short shape draws an ellipse.
  A capsule is half its height.
- Do not put anything interactive in `MainWindow`'s `AppTitleBar`. The window
  draws its own title bar (`ExtendsContentIntoTitleBar`), because the system's
  takes the user's accent colour — a magenta band across the top of the app on
  the Dell — and the whole `SetTitleBar` element becomes caption area, which
  swallows clicks. The caption buttons' colours are per-window state, re-set
  on every theme change by `ApplyCaptionButtonColors`.
- Do not set white text or glyphs on the brand green. It is 2:1. Content on
  `brand` is `on-brand` (#0B141A) — the send glyph, the unread count, any
  primary button.
- Do not add a colour, radius or size literal to UI code. Add a token to
  `design/liquid-glass/tokens.json` and run `scripts/design/gen_tokens.py`,
  which writes `GlassTokens.swift`, `GlassTokens.cs` and
  `Styles/GlassTokens.xaml`. Never edit those three by hand: CI's `--check`
  fails on a stale generated file, and `GlassTokensTests` fails a colour tuned
  below its contrast floor.
