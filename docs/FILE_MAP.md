# File Map

This is the file-by-file inventory for the current LAN Messenger repo. It is
meant to answer "where does this live?" and "what owns this behavior?" without
requiring a fresh source-code pass.

## Root

| Path | Purpose |
|---|---|
| `README.md` | Human entry point with project overview, quick start, docs map, features, ports, storage paths, and versioning. |
| `CLAUDE.md` | Operating guide for agents/developers: current architecture, commands, invariants, gotchas, and validation checklist. |
| `PROTOCOL.md` | Authoritative wire protocol, crypto, history, config, validation, and compatibility spec. |
| `.gitignore` | Ignores OS clutter, IDE files, Swift build output, generated Xcode project, release artifacts, local config, and logs. |
| `Images/Logo.png` | Master logo used to generate macOS and Windows icons. |
| `spikes/` | Throwaway diagnostics that answer a single question about a platform API. Not part of either app and not referenced by `LanMessenger.sln`. See `spikes/README.md`. |

## Documentation

| Path | Purpose |
|---|---|
| `docs/ARCHITECTURE.md` | End-to-end architecture and data-flow guide. |
| `docs/DEVELOPMENT.md` | Local setup, build/test commands, validation, and change workflow. |
| `docs/RELEASE_AND_OPERATIONS.md` | CI, packaging, releases, updater behavior, diagnostics, and incident triage. |
| `docs/REMOTE_DESKTOP.md` | Remote-desktop status, handoff, and the plan for the remaining workstreams. |
| `docs/FILE_MAP.md` | This file inventory. |

## Repo-Local Memory

These files are documentation for future work sessions. They are not runtime
state for the app.

| Path | Purpose |
|---|---|
| `memory/MEMORY.md` | Index of repo-local memory notes. |
| `memory/project_native_rewrite.md` | Current project status and native rewrite context. |
| `memory/project_file_layout.md` | Current source, docs, scripts, and release layout. |
| `memory/project_protocol_gotchas.md` | Protocol compatibility gotchas that should be rechecked before wire changes. |
| `memory/project_swift_build_notes.md` | Swift/macOS build and compiler notes discovered during native work. |
| `memory/feedback_document_all_work.md` | Reminder that the user wants comprehensive memory/docs maintained after work. |
| `memory/windows-reliability-audit.md` | 2026-07-01 Windows audit: TCP retry, heartbeat-driven pending redelivery, presence fix, timer crash shields, atomic saves. |
| `memory/macos-reliability-fixes.md` | The macOS half of that audit, plus a local Keychain test hang that is a dev-machine quirk rather than a code bug. |
| `memory/relay-system-audit.md` | Relay bugs found and fixed in 2026-05 and 2026-07: delivery-mode tracking, offline-only gating, confirmed-store-before-badge, durable outbox retry. |
| `memory/remote-desktop.md` | Remote-desktop working notes: where the feature stands and the traps that are not obvious from the code. |

## Version Files

| Path | Purpose |
|---|---|
| `version/macos.json` | Canonical macOS release version used by CI and packaging. |
| `version/windows.json` | Canonical Windows release version used by CI and packaging. |
| `src/macos/VERSION` | Legacy marker; not the CI source of truth. |
| `src/windows-native/VERSION` | Legacy marker; not the CI source of truth. |

## GitHub Workflows

| Path | Purpose |
|---|---|
| `.github/workflows/pr-checks.yml` | Runs macOS and Windows tests on PRs and posts an aggregate PR comment. |
| `.github/workflows/build-macos.yml` | Full macOS pipeline: preflight, tests, icons, package, validate, smoke test, platform release. |
| `.github/workflows/build-windows.yml` | Full Windows pipeline: preflight, restore, tests, publish, VC++ runtime, Inno installer, smoke test, platform release. |
| `.github/workflows/release.yml` | Orchestrates combined release from latest platform releases. |
| `.github/workflows/integrity-check.yml` | Weekly/manual release and version health audit. |

## GitHub Actions

| Path | Purpose |
|---|---|
| `.github/actions/report-failure/action.yml` | Composite action that fingerprints CI failures and creates/comments GitHub issues. |
| `.github/actions/validate-version/action.yml` | Composite action that validates semver and checks platform release existence. |

## Scripts

| Path | Purpose |
|---|---|
| `scripts/hooks/pre-commit` | Auto-bumps platform versions based on staged platform source changes. |
| `scripts/macos/package.sh` | Canonical macOS package pipeline for app build, signing, optional notarization, DMG, ZIP, PKG, and SHA256 sidecars. |
| `scripts/macos/create-dev-identity.sh` | Creates the stable self-signed `LAN Messenger Dev` code-signing certificate so local builds keep their TCC grants across rebuilds. |
| `scripts/macos/validate-bundle.sh` | Validates `.app` bundle structure, Info.plist keys, icon resources, and code signing. |
| `scripts/macos/validate-dmg.sh` | Mounts a DMG, validates layout and embedded app, then unmounts. |
| `scripts/macos/smoke-test.sh` | Installs `.dmg`, `.pkg`, or `.zip`, launches the app, verifies it stays alive, and collects diagnostics on failure. |
| `scripts/windows/smoke-test.ps1` | Silently installs Windows EXE, launches the app, verifies stability, and collects diagnostics. |
| `scripts/design/gen_tokens.py` | Generates `GlassTokens.swift`, `GlassTokens.cs` and `Styles/GlassTokens.xaml` from `design/liquid-glass/tokens.json`. `--check` exits 1 with a diff when a generated file is stale; PR checks run it on both jobs. |
| `scripts/shared/close-ci-issues.sh` | Comments on and closes open CI failure issues after a successful platform release. |
| `scripts/relay-worker/src/index.ts` | The cloud relay Worker: `/store`, `/pending`, `/message/:id`, its KV layout, limits, and draining of the previous layout. |
| `scripts/relay-worker/test/` | Worker tests (`relay.test.mjs`) and the in-memory KV they run against (`fake-kv.mjs`). `npm test`. |

## macOS Project Root

| Path | Purpose |
|---|---|
| `src/macos/Package.swift` | SwiftPM executable and test package definition; primary dev build/test entry point. |
| `src/macos/project.yml` | XcodeGen spec for producing `LanMessenger.xcodeproj` for app packaging. |
| `src/macos/scripts/build_app.sh` | Local wrapper around root macOS packaging script, defaults to faster no-PKG build. |
| `src/macos/scripts/build_dmg.sh` | Local wrapper around root macOS packaging script for DMG-focused builds. |
| `src/macos/scripts/generate_icon.py` | Generates AppIcon PNG slots and best-effort `AppIcon.icns` from `Images/Logo.png`. |

## macOS App Metadata And Assets

| Path | Purpose |
|---|---|
| `src/macos/LanMessenger/Info.plist` | macOS app metadata: bundle ID, version keys, local network usage text, Bonjour services, icon/display metadata. |
| `src/macos/LanMessenger/LanMessenger.entitlements` | macOS app entitlements used for signing. |
| `src/macos/LanMessenger/Assets.xcassets/Contents.json` | Asset catalog root metadata. |
| `src/macos/LanMessenger/Assets.xcassets/AppIcon.appiconset/Contents.json` | AppIcon slot metadata consumed by asset catalog. |
| `src/macos/LanMessenger/Assets.xcassets/AppIcon.appiconset/icon_16x16.png` | macOS AppIcon 16px 1x. |
| `src/macos/LanMessenger/Assets.xcassets/AppIcon.appiconset/icon_16x16@2x.png` | macOS AppIcon 16px 2x. |
| `src/macos/LanMessenger/Assets.xcassets/AppIcon.appiconset/icon_32x32.png` | macOS AppIcon 32px 1x. |
| `src/macos/LanMessenger/Assets.xcassets/AppIcon.appiconset/icon_32x32@2x.png` | macOS AppIcon 32px 2x. |
| `src/macos/LanMessenger/Assets.xcassets/AppIcon.appiconset/icon_128x128.png` | macOS AppIcon 128px 1x. |
| `src/macos/LanMessenger/Assets.xcassets/AppIcon.appiconset/icon_128x128@2x.png` | macOS AppIcon 128px 2x. |
| `src/macos/LanMessenger/Assets.xcassets/AppIcon.appiconset/icon_256x256.png` | macOS AppIcon 256px 1x. |
| `src/macos/LanMessenger/Assets.xcassets/AppIcon.appiconset/icon_256x256@2x.png` | macOS AppIcon 256px 2x. |
| `src/macos/LanMessenger/Assets.xcassets/AppIcon.appiconset/icon_512x512.png` | macOS AppIcon 512px 1x. |
| `src/macos/LanMessenger/Assets.xcassets/AppIcon.appiconset/icon_512x512@2x.png` | macOS AppIcon 512px 2x. |

## macOS App Entry

| Path | Purpose |
|---|---|
| `src/macos/LanMessenger/App/StartupCheck.swift` | Makes sure the key, config and history are loaded before anything else runs, offering to try again or quit; also `StartupNotices`, the data problems shown once the window is up. |
| `src/macos/LanMessenger/App/LanMessengerApp.swift` | SwiftUI app entry, AppKit delegate, dock policy, window controller, main split view, menu-bar extra, and migration prompt. |

## macOS Protocol Layer

| Path | Purpose |
|---|---|
| `src/macos/LanMessenger/Core/Protocol/PacketTypes.swift` | Codable packet structs and `ValidatedPacket` enum for discovery, text, typing, receipts, and file transfer. |
| `src/macos/LanMessenger/Core/Protocol/PacketValidator.swift` | Validates packet types, required fields, sender key and name, ids, timestamps, self-suppression, nonce size, file size, discovery packets, and filename sanitization. |
| `src/macos/LanMessenger/Core/Protocol/FrameCodec.swift` | Encodes/decodes TCP length-prefixed JSON frames and enforces frame size limits. |
| `src/macos/LanMessenger/Core/Protocol/MessageBody.swift` | Keeps text from a peer or the keyboard from being read as one of the marked records history stores (`__FILE__:`, `__REMOTE__:`, `__CTRL__:`), and limits its length. |
| `src/macos/LanMessenger/Core/Protocol/WireValues.swift` | Which timestamps and which message, transfer and session ids are usable. |

## macOS Crypto Layer

| Path | Purpose |
|---|---|
| `src/macos/LanMessenger/Core/Crypto/KeyManager.swift` | The X25519 private key in Keychain: created only when none exists, never replaced because it could not be read. Tests get an in-memory store. |
| `src/macos/LanMessenger/Core/Crypto/SessionCrypto.swift` | X25519/HKDF/AES-GCM message and file chunk encryption/decryption. |
| `src/macos/LanMessenger/Core/Crypto/HistoryCrypto.swift` | Local encrypted history key derivation, encryption, and decryption. |
| `src/macos/LanMessenger/Core/Crypto/RemoteSessionCrypto.swift` | Remote-desktop media handshake: Noise-KK-shaped triple DH over the pinned identity keys, transcript binding, role-selected directional keys, counter nonces, and key confirmation. Separate from `SessionCrypto` because media crypto is long-lived, directional and forward-secret where message crypto is one-shot. Carries hand-rolled canonical JSON — Foundation escapes `/`, which would diverge from the C# transcript by a byte. |

## macOS Networking Layer

| Path | Purpose |
|---|---|
| `src/macos/LanMessenger/Core/Networking/NetworkInterfaceMonitor.swift` | Enumerates eligible IPv4 interfaces, computes broadcast addresses, and publishes changes. |
| `src/macos/LanMessenger/Core/Networking/DiscoveryService.swift` | UDP discovery sockets, per-interface multicast/broadcast/unicast beacons, replies, goodbye/probe, receive loop, and self-suppression. |
| `src/macos/LanMessenger/Core/Networking/NetworkCoordinator.swift` | Owns network lifecycle, discovery, TCP listener, inbound frame validation, peer sessions, and callbacks. |
| `src/macos/LanMessenger/Core/Networking/InboundConnectionGate.swift` | Limits on open inbound connections and large frames, and which connection is hung up at a limit. |
| `src/macos/LanMessenger/Core/Networking/SocketOptions.swift` | `suppressSigpipe`, which every TCP socket needs: without it, writing to a peer that has gone away ends the process. |
| `src/macos/LanMessenger/Core/Networking/PeerSession.swift` | Persistent TCP peer connection with reconnect backoff and serial outgoing queue. |
| `src/macos/LanMessenger/Core/Networking/PresenceEvaluator.swift` | Pure LAN presence state machine (Online/Probing/Offline) from `last_seen`; the testable core driving online/offline status. |

## macOS Media Layer

Remote-desktop transport and codec. Layered so that only `SocketMediaLink` is
untestable; everything above it runs against in-memory doubles. See
[REMOTE_DESKTOP.md](REMOTE_DESKTOP.md).

| Path | Purpose |
|---|---|
| `src/macos/LanMessenger/Core/Networking/Media/MediaFrame.swift` | `MediaChannel`, `MediaFlags`, `MediaFrameHeader`, `MediaProtocolError`. The header keeps **both** `rawFlags` and the masked `flags` view, because the AEAD associated data is the 22 header bytes exactly as received — a normalised re-encode differs by one byte from any peer that sets a reserved bit. |
| `src/macos/LanMessenger/Core/Networking/Media/MediaFrameCodec.swift` | Seal/open for media frames. `encodeFrame` is the only sanctioned constructor, because `length` is `18 + sealedPayloadCount` and lives inside the AAD. 4 MiB cap, deliberately independent of `FrameCodec`'s 50 MiB JSON cap. |
| `src/macos/LanMessenger/Core/Networking/Media/MediaWriteScheduler.swift` | 16 KiB fragmentation and channel priority (control → input → cursor → stats → video) so a large keyframe cannot park a mouse move. Drops the **queued** video frame, never the in-progress one, whose abandonment would desync the peer's reassembler permanently. |
| `src/macos/LanMessenger/Core/Networking/Media/MediaReassembler.swift` | Per-channel fragment reassembly with dual byte and fragment caps, plus `MediaSequenceGate`, which enforces strictly increasing sequence numbers. `lastAccepted` starts nil so sequence 0 is accepted. |
| `src/macos/LanMessenger/Core/Networking/Media/MediaLink.swift` | The `MediaLink` seam — three methods, the entire socket surface — and `SocketMediaLink`, which adopts a detached descriptor, clears the inherited read timeout, sets `TCP_NODELAY`, and caps `SO_SNDBUF` at 128 KiB. Sends through `poll(POLLOUT)` rather than `SO_SNDTIMEO`, which Darwin silently ignores under a zero window. |
| `src/macos/LanMessenger/Core/Networking/Media/MediaFrameReader.swift` | `MediaFrameReader`, the blocking frame read loop over a `MediaLink`, and `MediaFrameWriter`, its single-caller counterpart. Both live here because they are the two halves of one seam. |
| `src/macos/LanMessenger/Core/Networking/Media/MediaSession.swift` | Owns a live media session's three execution contexts — read, write, timers — which **never share**. The read loop never returns, so a timer scheduled onto it would never fire; a starved watchdog would leave a host's screen captured after a viewer crash. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteSessionRegistry.swift` | The ~10 s accept window, one in-flight session per peer, and single-shot `session_id` lookup, with an injected clock so the window is testable without sleeping. |
| `src/macos/LanMessenger/Core/Networking/Media/H264Bitstream.swift` | AVCC ↔ Annex-B conversion, the biggest cross-platform risk in the feature. Pure byte manipulation with no CoreMedia types, so it can be tested against a real Windows encoder artefact instead of its own output. |
| `src/macos/LanMessenger/Core/Networking/Media/H264Encoder.swift` | `VTCompressionSession` wrapper: High profile, no frame reordering, zero frame delay, BT.709 tags, low-latency rate control set as a creation-time *encoder specification* (not a property), parameter sets re-read on every keyframe, and `kVTPropertyNotSupportedErr` tolerated on every property. |
| `src/macos/LanMessenger/Core/Networking/Media/H264Decoder.swift` | The receive half: Annex-B → `CMSampleBuffer`. Splits access units on **slices**, rebuilds the `CMVideoFormatDescription` only when the in-band parameter sets change, strips them from the sample data (a duplicate is a decode error, not a no-op), attaches `DisplayImmediately` and an accurate `NotSync`, and emits nothing until an IDR has arrived. No `VTDecompressionSession` — `AVSampleBufferDisplayLayer` is the decoder. |
| `src/macos/LanMessenger/Core/Networking/Media/VideoPresenter.swift` | The `VideoPresenter` protocol and `SampleBufferVideoPresenter`, its `AVSampleBufferDisplayLayer` implementation. Exists almost entirely for `requiresFlushToResumeDecoding`, which is cleared from two directions — before every enqueue, and on `didBecomeActive`, because a silent stream never reaches the first. Vends a layer; knows nothing about windows. |
| `src/macos/LanMessenger/Core/Networking/Media/ScreenCaptureSource.swift` | Continuous `SCStream` capture for the host path — not the screenshot path, and different from it in nearly every decision. Restarts with backoff on `didStopWithError` and on screen-parameter changes, gates out idle/blank frames, resolves Retina points to even pixel dimensions, and keeps its control queue strictly apart from SCK's delivery queue. |
| `src/macos/LanMessenger/Core/Networking/Media/VideoSendPipeline.swift` | Host video path: owns the encoder, converts AVCC to Annex-B with parameter sets in-band at every IDR, and latches a viewer's keyframe request onto the next captured frame — VideoToolbox has no "send an IDR now" call, and a still screen may not produce a frame for some time. |
| `src/macos/LanMessenger/Core/Networking/Media/VideoReceivePipeline.swift` | Viewer video path: reassembled frame → decoder → sample buffer, handed on rather than presented, because `VideoPresenter` is main-actor work and this runs on the session read queue. `reset(reason:)` is the other half of a presenter flush. |
| `src/macos/LanMessenger/Core/Crypto/PeerKeyTrust.swift` | Classifies the identity key behind an invite as `pinned`, `changedAtKnownAddress` or `unknown` — the distinction PROTOCOL.md's consent rules require the prompt to draw. Contacts are keyed *by* public key, so a changed key looks like a new contact; the signal is positional, a saved contact having last lived at that address under a different key. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteDesktopPolicy.swift` | The consent gate as one pure function, plus `RemoteDesktopMode` (off/on, stored as a string so an unrecognised value fails closed). A stranger is ignored, a contact is declined or prompted; trust is settled before the mode is consulted, so turning the feature on never widens who may reach the host. |
| `src/macos/LanMessenger/Core/Networking/Media/MediaClock.swift` | The one clock that stamps and reads media timestamps — the same one `capture_us` comes from, or nothing built on it means anything. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteClockSync.swift` | Turns `ping`/`pong` round trips into the offset between the two machines' clocks, keeping the lowest-RTT sample. Without it a cross-machine latency is the gap between two boot times: 32.57 days, measured. |
| `src/macos/LanMessenger/Core/Networking/Media/VideoFrameBudget.swift` | The protocol's two-frame rule as an object. Two capacities, because a codec's pipeline is fixed latency rather than a queue and starving it produces no video at all. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteInputRecord.swift` | The input sub-channel's wire records — pointer move/button/scroll, key, text — big-endian, fixed-width, and byte-identical to the C# mirror. Decoding is all-or-nothing: a short record means the stream position is no longer trustworthy, and injecting the prefix of a corrupted burst is worse than injecting nothing. |
| `src/macos/LanMessenger/Core/Networking/Media/HidKeyMap.swift` | USB HID usage → macOS virtual key, by keyboard *position* rather than by counting. The single source of truth for which keys exist; `RemoteHidUsage` inverts it for capture rather than repeating it. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteInputInjector.swift` | Turns decoded records into `CGEvent`s. The most dangerous object in the feature — everything it does was asked for by another computer — so it re-checks the grant at every call, refuses the kill shortcut even though the viewer is required never to send it, clamps every coordinate, and lifts everything it holds at teardown. Needs the **Accessibility** grant, which is separate from Screen Recording and fails silently when absent. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteInviteCoordinator.swift` | The invite exchange: invite, decline, accept, attach, end. Opens the accept window **before** writing `remote_accept`, because a fast peer can attach the instant it reads the answer. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteGrant.swift` | The two-stage grant ladder (`none → viewing → control`, no path to control except from viewing, `end()` terminal) and `RemoteConsentRequest` — everything the prompt displays, including the fingerprint and the trust warning, built once from the invite so what a user agreed to is exactly what the gate decided to ask about. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteDesktopSession.swift` | The object that ties capture, encode, transport, decode, presentation, consent, the indicator, the guard and the audit trail into one session. Owns the teardown ordering — capture released first, always — because smeared across notification handlers it would be subtly different every time. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteHostIndicator.swift` | What the host indicator says, and `IndicatorPlacement` — the pure top-centre placement it re-derives rather than remembers. Immovable by design: a viewer with the mouse could otherwise drag the host's own warning off-screen. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteSessionStop.swift` | `RemoteStopReason` — every way a session ends, which ones can still put a `remote_end` on the wire, and the audit sentence for each — plus `RemoteKillSwitch`, the reserved `⌃⌥⌘⎋` combination and the list WS7 must never forward. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteAuditEntry.swift` | The audit record, stored as a `__REMOTE__:` marker prefix on an ordinary history entry so the history format is unchanged. Decodes tolerantly: a record from a newer build yields nil rather than taking the conversation down. |
| `src/macos/LanMessenger/Core/Networking/Media/MediaControlMessage.swift` | The control sub-channel codec: every `t` in PROTOCOL.md's table, sorted-key canonical JSON, a 64 KiB cap separate from the media frame cap, and an unknown `t` that decodes rather than faults. Also `VideoConfig`, `RemoteHostState` and `RemoteSessionStats`. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteInputGeometry.swift` | Normalized [0,1] pointer positions to `CGEvent`'s global top-left point space, with clamping treated as the trust boundary it is. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteHeldInput.swift` | What the viewer has told the host is down. Decides that a press in the letterbox bars is ignored and its release never is, and what to lift when focus leaves. |
| `src/macos/LanMessenger/Core/Networking/Media/KeyframeRequestLimiter.swift` | At most one keyframe a second, whoever asks. A request inside that second is delayed, never lost. |
| `src/macos/LanMessenger/Core/Networking/Media/RemoteChannelConnector.swift` | Opens the viewer's media connection off the main actor, in six seconds at most. |

## macOS Persistence Layer

| Path | Purpose |
|---|---|
| `src/macos/LanMessenger/Core/Persistence/SafeFile.swift` | Reads and writes one data file without losing it: missing versus unreadable, retries, atomic save, `.bak`, and dated copies of damaged files. Mirror of `SafeFile.cs`. |
| `src/macos/LanMessenger/Core/Persistence/ConfigStore.swift` | App config schema, app-data paths, save/load, inbox/log/update directories, and legacy Python config migration. |
| `src/macos/LanMessenger/Core/Persistence/HistoryStore.swift` | Encrypted message history keyed by conversation id, per-peer cap, read-receipt flags, status updates, deletion, the one-time address→key re-filing at load, and the test-mode temp-file guard. |
| `src/macos/LanMessenger/Core/Persistence/DeliveredLedger.swift` | Ids of received messages that have left history, so a late copy is not shown as new. `delivered.json`, bounded per peer. Mirror of `DeliveredLedger.cs`. |
| `src/macos/LanMessenger/Core/Persistence/TestIsolation.swift` | Whether this process is an XCTest run, and the per-process temp paths that `HistoryStore`, `ConfigStore` and `NetLogger` use instead of Application Support when it is. `KeyManager` uses it to stay out of the Keychain. Mirror of `TestIsolation.cs`. |
| `src/macos/LanMessenger/Core/Persistence/PeerID.swift` | Conversation ids: what a peer identity key is, the `ip:<address>` legacy form, and the pure migration (`resolve`, `rekey`, `merge`) that re-files address-named history. Mirror of `PeerId.cs`. |
| `src/macos/LanMessenger/Core/Persistence/MessageStatus.swift` | Central monotonic message-status ranking. |
| `src/macos/LanMessenger/Core/Persistence/FileTransferStore.swift` | Incoming temp file state, the persisted outgoing queue, active transfer tracking, final filename deduplication, quarantine, and removal of leftover `.part` files. |
| `src/macos/LanMessenger/Core/Persistence/FileBubbles.swift` | What a transfer may do to its bubble, as pure functions over one thread, and the sentences that say why a file failed. |

## macOS Services

| Path | Purpose |
|---|---|
| `src/macos/LanMessenger/Core/Services/MessagingService.swift` | Text send/receive, typing, receipts, pending message retry, reply metadata, and status updates. |
| `src/macos/LanMessenger/Core/Services/FileTransferService.swift` | File send/receive, encrypted chunks, ordered background writes, queued retry, and progress callbacks. |
| `src/macos/LanMessenger/Core/Services/OutgoingFile.swift` | Opens a file for sending, or says why it cannot be sent: missing, a folder, not a file, over 2 GiB, unreadable. |
| `src/macos/LanMessenger/Core/Services/NotificationService.swift` | UserNotifications wrapper for message and file notifications. Each carries its conversation id, and a click on one opens that thread; a click that arrives before the model is listening is held. |
| `src/macos/LanMessenger/Core/Services/UpdateService.swift` | GitHub release checks, ZIP download, required SHA256 verification, extraction and checks beside the installed app, the helper script that swaps the apps or puts the old one back, and the report after a failed update. Also builds the in-app changelog (`stripReleasePageSections` + `mergedReleaseNotes`), which merges every release between the installed build and the offered one. |
| `src/macos/LanMessenger/Core/Services/LoginItemService.swift` | macOS 13+ launch-at-login management through `SMAppService.mainApp`. |
| `src/macos/LanMessenger/Core/Services/NetLogger.swift` | Structured network logger to app-data log file and `os_log`. Owns the `LogChannel` enum, from which the bug-report export bundle is derived. |
| `src/macos/LanMessenger/Core/Services/CrashReporter.swift` | Uncaught-exception and fatal-signal handlers; abnormal-termination marker. |
| `src/macos/LanMessenger/Core/Services/RelayClient.swift` | The relay address check (`RelayEndpoint`), the `/store`, `/pending` and `/message` calls, the meaning of each Worker answer, and record-by-record decoding. |
| `src/macos/LanMessenger/Core/Services/RemoteDesktopService.swift` | App-facing surface for remote desktop: inbound `media_attach` adoption and control-packet handling. Deliberately not main-thread affine — `attachInbound` runs synchronously on the inbound socket's own thread, because the descriptor must leave the JSON read loop before that loop reads again. |
| `src/macos/LanMessenger/Core/Services/DockPolicyGuard.swift` | Keeps Dock presence in sync with `hide_from_dock`. AppKit promotes an `.accessory` process back to `.regular` on its own and emits no notification for it, so the guard re-asserts the preference on activation/window-key notifications plus a 3 s tick. Single owner of the activation policy; reads/writes `NSApp` through injected closures so the correction logic is testable. |
| `src/macos/LanMessenger/Core/Services/RelayControl.swift` | Control envelope that carries an edit or delete through the relay mailbox when the peer is off-LAN: `__CTRL__:` marker, encode/decode, target validation, and fresh-record-id generation. Also `RelayReply`, the encrypted quote of a relayed reply. |
| `src/macos/LanMessenger/Core/Services/AttachmentStore.swift` | Durable on-disk home for attachments the app generates itself (screen captures, pasted bitmaps): directory resolution honouring `screenshot_dir`, filename timestamps, and collision-free naming. Not the system temp directory — history stores absolute paths. |
| `src/macos/LanMessenger/Core/Services/AttachmentPasteboard.swift` | Reads attachments off `NSPasteboard` (⌘V) and off drag-and-drop item providers; writes pasted bitmaps to disk; builds the `NSItemProvider` used when dragging an attachment out of a bubble. `decide` holds the files-beat-bitmap, bitmap-only-without-text paste precedence. |
| `src/macos/LanMessenger/Core/Services/ScreenshotService.swift` | Screenshot capture: `captureInteractive()` launches `/usr/sbin/screencapture -i` for a native drag-to-select-region/click-a-window overlay (primary flow); `capturePrimaryDisplay`/`getShareableWindows`/`captureWindow` are ScreenCaptureKit-based alternatives retained but no longer wired into the composer. All paths write a PNG to a temp dir and return the path for the existing file-transfer pipeline. |

## macOS UI

| Path | Purpose |
|---|---|
| `src/macos/LanMessenger/UI/AppModel.swift` | Root observable state, service wiring, peers and presence, conversations keyed by identity key, live-address resolution for sends, claimed-sender binding, pending queues, updates, and actions. |
| `src/macos/LanMessenger/UI/Theme.swift` | The app's colours, all sourced from `GlassTokens` (bubble fills with their Reduce Transparency fallbacks, ink, meta, accent, presence), plus avatar and timestamp helpers. |
| `src/macos/LanMessenger/UI/Glass.swift` | `glassSurface(_:in:tint:)`, the one call site for glass (Liquid Glass on macOS 26, materials before, the opaque fallback with Reduce Transparency); `LiquidGlass.isAvailable`; `BubbleShape` and `bubbleSurface` for every message bubble; `glassShadow`. |
| `src/macos/LanMessenger/UI/AvatarView.swift` | Avatar view supporting initials and base64 contact photos. |
| `src/macos/LanMessenger/UI/GlassTokens.swift` | **Generated** by `scripts/design/gen_tokens.py`. Every design token: appearance-following `Color`s, `Raw` ARGB pairs, `Radius`, `Space`, `Size`, `Blur`, `Acrylic`, `Shadow`, `Typography`. Do not edit. |
| `src/macos/LanMessenger/UI/AvatarPalette.swift` | The eight `avatar-*` colours and which one a name gets: FNV-1a over UTF-16 code units, reduced exactly as Windows `AvatarPalette.cs` does it, so a contact looks the same on both platforms and every launch. |
| `src/macos/LanMessenger/UI/RemoteDesktop/RemoteConsentView.swift` | The consent prompt. Names the peer in the headline, always shows the fingerprint monospaced, shows no badge on the safe path, and makes Decline the default button. |
| `src/macos/LanMessenger/UI/RemoteDesktop/RemoteInputCapture.swift` | The viewer's mouse and keyboard, turned into wire records. Normalizes against the **video rectangle**, not the view, and returns nothing for a point in a letterbox bar rather than clamping it to an edge. Never forwards the kill shortcut. |
| `src/macos/LanMessenger/UI/RemoteDesktop/RemoteConsentPresenter.swift` | `NSPanel` + `NSHostingView` presentation (not `openWindow`, which cannot carry a session payload and needs a materialised window scene), with the countdown and the `timeout` auto-decline. The ticker runs in `.common` run-loop mode so it does not pause during menu tracking. |
| `src/macos/LanMessenger/UI/RemoteDesktop/RemoteHostIndicatorView.swift` | The always-on-top strip: amber for viewing, red for control, a slowly pulsing dot, elapsed time, and Stop Control / Stop Sharing. |
| `src/macos/LanMessenger/UI/RemoteDesktop/RemoteHostIndicatorPresenter.swift` | Borderless non-activating `NSPanel` at `.statusBar` level, on all spaces, stationary, full-screen auxiliary, not movable, repositioned on every screen change. Every flag is load-bearing — the comment says which failure each one prevents. |
| `src/macos/LanMessenger/UI/RemoteDesktop/RemoteViewerWindow.swift` | The viewer's window: an `NSPanel` hosting the presenter's `AVSampleBufferDisplayLayer` directly, with no SwiftUI layer in between — a layout pass per frame is not worth paying on the one path where per-frame cost matters. Closing it ends the session. |
| `src/macos/LanMessenger/UI/RemoteDesktop/RemoteSessionGuard.swift` | The exits that are not a race: the Carbon global hotkey, and the system events (sleep, user switch, `com.apple.screenIsLocked`, app quit, network loss) that mean nobody is present to press Stop. Disarms as it fires, so a closing lid stops the session once rather than twice. |
| `src/macos/LanMessenger/UI/RemoteDesktop/RemoteAuditRowView.swift` | An audit record in the thread: centred, small, grey, no bubble — a fact about the conversation rather than part of it. |
| `src/macos/LanMessenger/UI/TypingIndicatorView.swift` | `TypingDotsView` (three dots pulsing in a staggered wave, Reduce Motion aware) and `TypingBubbleView`, the incoming-style bubble that carries them at the end of the thread. Shared by the chat header, the thread, and the sidebar row. |
| `src/macos/LanMessenger/UI/MenuBarGlyph.swift` | The menu bar icon's two images: the template `message.fill` for the quiet state, and a self-drawing non-template one that adds the red unread dot, tinting the glyph from `NSColor.labelColor` at paint time so it follows the menu bar's appearance. |
| `src/macos/LanMessenger/UI/ReadingState.swift` | Whether the user could be reading a conversation right now. Decides whether to notify. Mirrors `ReadingState.cs`. |
| `src/macos/LanMessenger/UI/Sidebar/SidebarView.swift` | Conversation list, toolbar buttons, empty state, new-message picker, archive sheet. |
| `src/macos/LanMessenger/UI/Sidebar/ConversationRowView.swift` | Sidebar row rendering: avatar, preview, timestamp, unread count, online state, and the accent capsule of typing dots that covers the preview while the peer types. |
| `src/macos/LanMessenger/UI/Sidebar/ContactsView.swift` | Contacts sheet, search, add-from-LAN scanner, contact editor, contact photos, naming flow, and the confirmation before a contact and its messages are removed. |
| `src/macos/LanMessenger/UI/Chat/ChatView.swift` | Chat detail view, header, message list, reply banner, transfer banner, read marking, the thread-wide file drop target (`onDrop` + dashed-border overlay) that sends dropped files as attachments, and the measured scroll geometry (`ScrollGeometryKey` top/bottom sentinels + viewport height) behind the jump-to-latest button, the latched `pinnedToBottom` rule, and `pinToBottom`'s repeated settle scroll, and the typing indicator (dots under the peer's name, plus the `threadEndID` wrapper at the end of the message list that holds the typing bubble and doubles as the scroll-to-bottom anchor). |
| `src/macos/LanMessenger/UI/Chat/ComposerView.swift` | `PastingTextView` (NSTextView subclass) composer, Return-to-send, Shift+Return newline, ⌘Z undo, ⌘V paste-to-attach, file picker, per-conversation draft restore, and screenshot capture button (`screencapture -i` interactive overlay). `WindowPickerView`/`ScreenshotPreviewView` remain defined here; the window-picker sheet is no longer shown. |
| `src/macos/LanMessenger/UI/Chat/MessageBubbleView.swift` | Text/file bubble rendering, status icons, reply chips, copy/show/delete context menus, drag-out of the attached file, and "This message was deleted" placeholder; delegates to `MediaBubbleView` for image and video attachments. |
| `src/macos/LanMessenger/UI/Chat/MediaBubbleView.swift` | Inline image and video bubbles with async thumbnail decode (`BoundedImage` / AVAssetImageGenerator), an in-memory `ThumbnailCache` keyed by path plus the file's modification date and size (so an overwritten file re-decodes), drag-out of the attached file, and a modal preview sheet hosting `NSImageView` or, for films, `MoviePlayerView` (an `AVPlayerView`; SwiftUI's `VideoPlayer` crashes in an app that does not itself link AVKit). `MediaPreviewPanel` stops the film when it closes. |
| `src/macos/LanMessenger/UI/Chat/BoundedImage.swift` | Every decode of a received picture: header first, a source pixel limit, then an ImageIO thumbnail no larger than needed. Mirrors `ImageDecodeLimit.cs`. |
| `src/macos/LanMessenger/UI/Chat/EditDraft.swift` | The unsent draft that editing a message displaces: taken once on the way in, handed back once on the way out. Mirrors `EditDraft.cs`. |
| `src/macos/LanMessenger/UI/Chat/MediaTypes.swift` | Extension-based image/video classification (`MediaKind`) and `FinderReveal` helper that opens Finder with the file selected off the main thread. |
| `src/macos/LanMessenger/UI/Chat/FileTransferBannerView.swift` | In-chat transfer progress banner. |
| `src/macos/LanMessenger/UI/Settings/SettingsView.swift` | Identity, dock/menu-bar behavior, login item, inbox, update source/check/install, about section. |

## macOS Tests

| Path | Purpose |
|---|---|
| `src/macos/LanMessengerTests/AttachmentPasteboardTests.swift` | Paste precedence (files vs bitmap vs text), pasted-bitmap flavour/extension choice, drag item-provider decoding, and `AttachmentStore` naming/placement. |
| `src/macos/LanMessengerTests/BoundedImageTests.swift` | Picture limits: a small file claiming a huge size is refused, thumbnails and previews are bounded, orientation and animation survive. Mirrors `ImageDecodeLimitTests.cs`. |
| `src/macos/LanMessengerTests/ComposerTests.swift` | The draft across edits, undo in the message box, and the contact-removal warning. Mirrors `EditDraftTests.cs`. |
| `src/macos/LanMessengerTests/MediaPreviewTests.swift` | AVKit is linked into the app itself, and closing a preview stops its film. |
| `src/macos/LanMessengerTests/NotificationClickTests.swift` | A notification names its conversation, a click reports it, and an early click is held. |
| `src/macos/LanMessengerTests/ReadingStateTests.swift` | When a conversation counts as being read. Mirrors `ReadingStateTests.cs`. |
| `src/macos/LanMessengerTests/FileTransferServiceTests.swift` | Files sent to and received from a real loopback socket: whole or reported as failed, one bad file not affecting the next, retries, leftovers, quarantine. |
| `src/macos/LanMessengerTests/FileBubblesTests.swift` | Which status changes a file bubble accepts, retries and adoption keeping one bubble, and the optional stored fields. |
| `src/macos/LanMessengerTests/SocketOptionsTests.swift` | Writing to a closed peer returns an error instead of killing the process, for every place that opens or accepts a socket. |
| `src/macos/LanMessengerTests/TestTCPPeer.swift` | A loopback listener that reads to the end or disconnects mid-send. Not tests. |
| `src/macos/LanMessengerTests/GlassTokensTests.swift` | Spot values from the generated tokens, the WCAG contrast floors (each glass composited over the wallpaper and its glow, the worse taken), and `AvatarPalette` equal to the `avatar-*` tokens. Mirrors `GlassTokensTests.cs`. |
| `src/macos/LanMessengerTests/AvatarPaletteTests.swift` | The avatar palette, and each name's hash and slot, against `avatar_palette_vector.json`. Mirrors `AvatarPaletteTests.cs`. |
| `src/macos/LanMessengerTests/TestIsolationTests.swift` | A test run's logs, config and history paths resolve to scratch, never to Application Support, including the logger with no override set. Mirrors `TestIsolationTests.cs`. |
| `src/macos/LanMessengerTests/PeerIDTests.swift` | Conversation-id migration (what it refuses to guess, merging, idempotence, the shared vector) and the claimed-sender binding for unencrypted packets. Mirrors `PeerIdTests.cs`. |
| `src/macos/LanMessengerTests/DataSafetyTests.swift` | Failed reads and writes of the key, config and history lose nothing: backups, dated copies, partial damage, flush order, startup order, and the Python import. Mirrors `DataSafetyTests.cs`. |
| `src/macos/LanMessengerTests/UpdateSafetyTests.swift` | Checksum lookup and refusal, and the real helper script run against stand-in apps, including every rollback. |
| `src/macos/LanMessengerTests/ConfigStoreTests.swift` | Config and filename sanitization tests. |
| `src/macos/LanMessengerTests/DockPolicyGuardTests.swift` | Guards the Dock-presence invariant: an AppKit promotion back to `.regular` must be corrected, and a policy that already matches must be left alone. |
| `src/macos/LanMessengerTests/CryptoTests.swift` | Session/history crypto round trips and known vector tests. |
| `src/macos/LanMessengerTests/DiscoveryServiceQueueTests.swift` | Guards the discovery threading invariant: the blocking receive loop must not starve the beacon timer or socket rebuild. |
| `src/macos/LanMessengerTests/FrameCodecTests.swift` | Frame codec and known frame tests. |
| `src/macos/LanMessengerTests/RelayControlTests.swift` | Relay control envelope round-trip and rejection rules, plus the inbound-delete security gate. |
| `src/macos/LanMessengerTests/MessageDeliveryTests.swift` | The outbox: saved before sending, order, retries, relay copies and their expiry, duplicates, edit order, typing expiry, relay answers and the TCP write. Mirrors `MessageDeliveryTests.cs`. |
| `src/macos/LanMessengerTests/MessageEditTests.swift` | Message-edit rules: the requireIncoming security gate, attachments/deleted messages being uneditable, history back-compat, and `edit_message` packet validation. |
| `src/macos/LanMessengerTests/UpdateNotesTests.swift` | In-app changelog: release-page stripping, and merging every version between the installed build and the offered one (ordering, de-duplication, upper bound). |
| `src/macos/LanMessengerTests/HistoryStoreTests.swift` | History encryption, cap, wrong-key, and known history vector tests. |
| `src/macos/LanMessengerTests/MessageStatusTests.swift` | Monotonic status behavior tests. |
| `src/macos/LanMessengerTests/NetworkInterfaceMonitorTests.swift` | Adapter filtering, broadcast, lifecycle, and observer tests. |
| `src/macos/LanMessengerTests/PacketValidatorTests.swift` | Packet validation and sanitization tests, including discovery/goodbye types. |
| `src/macos/LanMessengerTests/InboundPacketTests.swift` | Hostile packets: the shared vector, numbers that raise Objective-C exceptions, the temp file staying in the inbox, and relay records that do not decode. Mirrors `InboundPacketTests.cs`. |
| `src/macos/LanMessengerTests/InboundTextTests.swift` | Text that imitates an attachment or a screen-sharing record, on arrival, in edits and already saved, plus bad dates and durations in saved history. Mirrors `InboundTextTests.cs`. |
| `src/macos/LanMessengerTests/InboundConnectionTests.swift` | The connection gate, frame reading, silent connections not starving sends, and the listener retry, over loopback sockets. |
| `src/macos/LanMessengerTests/PresenceEvaluatorTests.swift` | LAN presence state-machine transitions (online/probing/offline). |
| `src/macos/LanMessengerTests/RemoteSessionCryptoTests.swift` | Remote-desktop handshake: triple DH, transcript binding, role assignment, directional keys, counter nonces, key confirmation, and the shared handshake vector. Every test maps to a failure that is silent, catastrophic, or both. |
| `src/macos/LanMessengerTests/MediaFrameTests.swift` | Media framing, mux and demux: header/AAD byte fidelity, sealed-payload length, fragmentation and drop policy, reassembly caps, sequence enforcement, and the shared frame vector. |
| `src/macos/LanMessengerTests/RemoteDesktopQueueTests.swift` | Guards the media threading invariant: a session's timers must never share a context with its blocking read loop. Direct descendant of `DiscoveryServiceQueueTests`; counts seams reachable only from the timer path. |
| `src/macos/LanMessengerTests/H264BitstreamTests.swift` | AVCC ↔ Annex-B conversion, asserted against `windows_h264_sample.h264` — real Microsoft encoder output, not our own. |
| `src/macos/LanMessengerTests/H264EncoderTests.swift` | Drives a real `VTCompressionSession` and asserts on the bitstream it emits, not on a mock: parameter-set shape, reported NAL length size, keyframe flag agreeing with the actual IDR, forced keyframes, and Annex-B convertibility. Includes the skipped fixture generator (`LANMSG_EMIT_H264_FIXTURE`). |
| `src/macos/LanMessengerTests/H264DecoderTests.swift` | The Windows → macOS conformance direction, plus the presenter. Decodes `windows_h264_sample.h264` to **60 pictures at 1280×720** through a real `VTDecompressionSession` used as an oracle — nothing of ours is on its answering side. Also covers access-unit splitting, mid-GOP join, flush recovery and keyframe-request debouncing. |
| `src/macos/LanMessengerTests/ScreenCaptureSourceTests.swift` | Everything about capture that is assertable without a Screen Recording grant: geometry, the `SCStreamConfiguration` mapping, frame-status gating, the capture clock, restart backoff, and that `start()` refuses rather than prompting. That `SCStream` delivers a frame is **not** covered and cannot be. |
| `src/macos/LanMessengerTests/VideoPipelineEndToEndTests.swift` | The whole video path in one process: encoder → Annex-B → scheduler → framing → AES-GCM → paired link → unseal → sequence gate → reassembly → decoder → a real `VTDecompressionSession`. Two `MediaSession`s with independently derived directional keys, so a swapped role fails here rather than on a live call. |
| `src/macos/LanMessengerTests/ProtocolCapabilityTests.swift` | The optional discovery `caps` field, mostly from the compatibility direction: an older client that omits it, a newer one advertising unknown tokens, and a malformed field that must be tolerated rather than drop the peer. Asserts the wire key and token string literally, because a rename on one platform is invisible to the other. |
| `src/macos/LanMessengerTests/PeerKeyTrustTests.swift` | Key-trust classification, leaning on the direction that matters: a stranger's key must never read as pinned. |
| `src/macos/LanMessengerTests/RemoteDesktopPolicyTests.swift` | The consent rules, tested like protocol rules rather than interface behaviour — exhaustively, and from the direction of the mistake that would be worst to ship. Includes the invariant that no prompt is ever raised for an unpinned key. |
| `src/macos/LanMessengerTests/RemoteInviteCoordinatorTests.swift` | The invite exchange, including the accept-window-before-accept ordering asserted by snapshotting the registry at the moment the frame is written. |
| `src/macos/LanMessengerTests/RemoteInputRecordTests.swift` | The input records, against byte expectations hand-computed from PROTOCOL.md rather than captured from this implementation. |
| `src/macos/LanMessengerTests/RemoteClockSyncTests.swift` | Mirror of the Windows clock-sync suite. |
| `src/macos/LanMessengerTests/VideoFrameBudgetTests.swift` | Mirror of the Windows frame-budget suite. |
| `src/macos/LanMessengerTests/HidKeyMapTests.swift` | The HID table and its inverse — a wrong entry is one key typing the wrong character on somebody else's machine, which cannot be found by using it. |
| `src/macos/LanMessengerTests/ScreenCaptureLiveTests.swift` | Hardware-gated: skipped without `LANMSG_LIVE_CAPTURE=1` and the Screen Recording grant. |
| `src/macos/LanMessengerTests/MediaControlVectorGen.swift` | Generator, skipped by default. Emits the shared control-message vector both suites assert against. |
| `src/macos/LanMessengerTests/RemoteConsentTests.swift` | The grant ladder, the decline wire tokens, and what the prompt says. Includes `RemoteConsentRenderTests`, a skipped generator that renders the dialog to PNGs for visual review. |
| `src/macos/LanMessengerTests/RemoteDesktopSessionTests.swift` | Session shape, teardown, and that a host wires inbound routing before its capture even starts. Grant-gated like the capture tests. |
| `src/macos/LanMessengerTests/RemoteHostIndicatorTests.swift` | What the indicator says, elapsed-time formatting including a clock that went backwards, and placement across the visible frame, a second display and a screen narrower than the strip. Includes the skipped render generator. |
| `src/macos/LanMessengerTests/RemoteSessionStopTests.swift` | The kill shortcut's identity and its separation from Force Quit, which stop reasons can still notify the peer, and that the guard disarms as it fires. |
| `src/macos/LanMessengerTests/RemoteAuditTests.swift` | Audit storage round-trips, tolerance of malformed and future records, the prose each event produces, and that the marker prefixes cannot collide. Includes a skipped render generator. |
| `src/macos/LanMessengerTests/MediaControlMessageTests.swift` | The control codec against `media_control_vector.json`, plus forward compatibility and hostile input. |
| `src/macos/LanMessengerTests/RemoteInputGeometryTests.swift` | Coordinate mapping and the clamping that stops a peer putting the cursor on a display it was never shown. |
| `src/macos/LanMessengerTests/RemoteHeldInputTests.swift` | Presses, releases outside the picture, modifiers and lifting everything. The Windows suite uses the same cases. |
| `src/macos/LanMessengerTests/RemoteInputCaptureTests.swift` | The capture view with real `NSEvent`s: a drag that ends in the bars, and focus leaving by either notification. |
| `src/macos/LanMessengerTests/RemoteInputInjectorTests.swift` | Events the injector posts, into a list instead of the system: display origin and scale, scroll signs and fractions, buttons lifted at the end. |
| `src/macos/LanMessengerTests/KeyframeRequestLimiterTests.swift` | The one-a-second limit and that a late request is not lost. |
| `src/macos/LanMessengerTests/RemoteChannelConnectorTests.swift` | Connecting is bounded, off the main thread, and closes what it opened when it fails. |
| `src/macos/LanMessengerTests/media_control_vector.json` | Shared control-channel vector: thirteen messages, the exact bytes both platforms must produce. Present in both test directories. |
| `src/macos/LanMessengerTests/TestMediaLinks.swift` | In-memory `MediaLink` doubles. Not tests — the seam that makes everything above the socket exercisable without binding a port. |
| `src/macos/LanMessengerTests/known_good_exchange.json` | Cross-platform crypto/framing/history test vectors. |
| `src/macos/LanMessengerTests/remote_handshake_vector.json` | Shared remote-desktop handshake vector. Must stay byte-identical to the Windows copy. |
| `src/macos/LanMessengerTests/media_frame_vector.json` | Shared media-frame vector. Must stay byte-identical to the Windows copy. |
| `src/macos/LanMessengerTests/avatar_palette_vector.json` | Shared avatar vector: the eight palette colours, and ten names with their FNV-1a hash and slot, computed from the FNV definition rather than from either implementation. Must stay byte-identical to the Windows copy. |
| `src/macos/LanMessengerTests/peer_id_vector.json` | Shared conversation-id vector: contacts, key recognition, name resolution, a merge and a list re-file, from the rules in PROTOCOL.md → Conversation Identity. Must stay byte-identical to the Windows copy. |
| `src/macos/LanMessengerTests/inbound_packet_vector.json` | Shared packet vector: raw TCP and UDP packets and whether PROTOCOL.md → Validation Rules accepts each. Must stay byte-identical to the Windows copy. |
| `src/macos/LanMessengerTests/windows_h264_sample.h264` | 60 frames / 126 NAL units of real Microsoft H264 Encoder MFT output (129,547 bytes). **Cannot be regenerated without the Dell** — do not delete. |

## Windows Project Root

| Path | Purpose |
|---|---|
| `src/windows-native/LanMessenger.sln` | Visual Studio solution for app and tests. |
| `src/windows-native/LanMessenger.iss` | Inno Setup installer script. |
| `src/windows-native/LanMessenger/LanMessenger.csproj` | WinUI app project, dependencies, publish settings, version, asset copy, and PRI publish fix. |
| `src/windows-native/LanMessenger.Tests/LanMessenger.Tests.csproj` | MSTest project and test-vector copy settings. |
| `src/windows-native/LanMessenger/app.manifest` | Windows app manifest. |
| `src/windows-native/LanMessenger/App.xaml` | WinUI application resource root: merges `XamlControlsResources` then `Styles/Glass.xaml`. |
| `src/windows-native/LanMessenger/Styles/Glass.xaml` | Hand-written glass recipes: `GlassSurfaceStyle`, the icon, primary, send, glass, danger, plain, pill and row button templates, `GlassDialogStyle` (a full `ContentDialog` template) and `GlassScrollingDialogStyle` (the same on an opaque ground), `GlassTextFieldStyle` and `GlassSearchFieldStyle` (`TextBox` templates), `GlassRowToggleStyle`, `GlassListItemStyle` (a `ListViewItem` template), `GlassSettingsGroupStyle`. Merges the generated `GlassTokens.xaml` itself. |
| `src/windows-native/LanMessenger/StartupCheck.cs` | Makes sure the key, config and history are loaded before the main window exists, offering to try again or quit. Mirror of `StartupCheck.swift`. |
| `src/windows-native/LanMessenger/App.xaml.cs` | WinUI app startup, the history flush on every way out, binding/resource diagnostics, unhandled exception capture, crash log and message box. |
| `src/windows-native/LanMessenger/MainWindow.xaml` | Main shell layout: the app-drawn title bar row, sidebar/content columns, toolbar buttons, and tray icon. |
| `src/windows-native/LanMessenger/MainWindow.xaml.cs` | Window shell behavior, dialog orchestration, chat/archive page reuse, migration dialog, tray lifecycle, the taskbar unread-count overlay icon (`ITaskbarList3.SetOverlayIcon`), and the tray icon's red-dot badge swap (`TrayIcon.IconSource`) — both driven by `AppModel.TotalUnreadCount`. |

## Windows Assets

| Path | Purpose |
|---|---|
| `src/windows-native/LanMessenger/Assets/icon.ico` | Windows application icon. |
| `src/windows-native/LanMessenger/Assets/icon_32.png` | 32px PNG icon asset. |
| `src/windows-native/LanMessenger/Assets/icon_64.png` | 64px PNG icon asset. |
| `src/windows-native/LanMessenger/Assets/icon_256.png` | 256px PNG icon asset. |
| `src/windows-native/LanMessenger/Assets/BadgeDot.ico` | Small red-dot overlay icon shown on the taskbar button (via `ITaskbarList3.SetOverlayIcon`) when there are unread messages in any active conversation. |
| `src/windows-native/LanMessenger/Assets/icon_unread.ico` | `icon.ico` with a red-dot badge pre-composited into the corner; swapped in for the system tray icon (`TrayIcon.IconSource`) when there are unread messages. |

## Windows Protocol Layer

| Path | Purpose |
|---|---|
| `src/windows-native/LanMessenger/Core/Protocol/PacketTypes.cs` | System.Text.Json packet classes and validated packet union. |
| `src/windows-native/LanMessenger/Core/Protocol/PacketValidator.cs` | TCP/UDP validation, required fields, sender key and name, ids, timestamps, nonce checks, file size checks, self suppression, and Windows filename sanitization. |
| `src/windows-native/LanMessenger/Core/Protocol/FrameCodec.cs` | Sync/async TCP frame encoder/decoder and max-size enforcement. |
| `src/windows-native/LanMessenger/Core/Protocol/MessageBody.cs` | Mirror of `MessageBody.swift`. |
| `src/windows-native/LanMessenger/Core/Protocol/WireValues.cs` | Mirror of `WireValues.swift`. |

## Windows Crypto Layer

| Path | Purpose |
|---|---|
| `src/windows-native/LanMessenger/Core/Crypto/KeyManager.cs` | The X25519 private key, protected by DPAPI: created only when no file exists, never replaced because it could not be read. Tests get an in-memory store. |
| `src/windows-native/LanMessenger/Core/Crypto/SessionCrypto.cs` | NSec X25519/HKDF/AES-GCM message and file chunk encryption/decryption. |
| `src/windows-native/LanMessenger/Core/Crypto/HistoryCrypto.cs` | Local encrypted history key derivation, encryption, and decryption. |
| `src/windows-native/LanMessenger/Core/Crypto/RemoteSessionCrypto.cs` | Mirror of the macOS remote-desktop handshake. NSec for X25519 only; BCL `HKDF.DeriveKey` for derivation. Hand-rolled canonical JSON — `System.Text.Json` escapes `/` and non-ASCII, which would diverge from the Swift transcript. |

## Windows Networking Layer

| Path | Purpose |
|---|---|
| `src/windows-native/LanMessenger/Core/Networking/NetworkInterfaceMonitor.cs` | Enumerates eligible IPv4 adapters, computes broadcast addresses, and publishes changes. |
| `src/windows-native/LanMessenger/Core/Networking/DiscoveryService.cs` | UDP discovery sockets, per-interface multicast/broadcast/unicast beacons, replies, goodbye/probe, receive loop, and Windows UDP reset handling. |
| `src/windows-native/LanMessenger/Core/Networking/NetworkCoordinator.cs` | Network lifecycle, TCP listener, inbound validation, session management, and UI-dispatched callbacks. |
| `src/windows-native/LanMessenger/Core/Networking/InboundConnectionGate.cs` | Mirror of `InboundConnectionGate.swift`. |
| `src/windows-native/LanMessenger/Core/Networking/PeerSession.cs` | Persistent TCP peer connection with reconnect backoff and concurrent send/receive loops. |
| `src/windows-native/LanMessenger/Core/Networking/PresenceEvaluator.cs` | Pure LAN presence state machine (Online/Probing/Offline) from `LastSeen`; mirror of the macOS evaluator. |

## Windows Media Layer

Byte-for-byte mirror of the macOS media layer; the shared vectors are what keep
them honest. See [REMOTE_DESKTOP.md](REMOTE_DESKTOP.md).

| Path | Purpose |
|---|---|
| `src/windows-native/LanMessenger/Core/Networking/Media/MediaFrame.cs` | `MediaChannel`, `MediaFlags`, `MediaFrameHeader` (keeps `RawFlags` beside the masked view for AAD fidelity), and the frame codec. |
| `src/windows-native/LanMessenger/Core/Networking/Media/MediaWriteScheduler.cs` | 16 KiB fragmentation, channel priority, and the queued-frame drop policy. |
| `src/windows-native/LanMessenger/Core/Networking/Media/MediaReassembler.cs` | Per-channel reassembly with dual caps, plus the sequence gate. |
| `src/windows-native/LanMessenger/Core/Networking/Media/MediaLink.cs` | The `IMediaLink` seam and the socket implementation. |
| `src/windows-native/LanMessenger/Core/Networking/Media/MediaFrameReader.cs` | `MediaFrameReader` and `MediaFrameWriter`; mirror of the Swift file. |
| `src/windows-native/LanMessenger/Core/Networking/Media/MediaSession.cs` | Read, write and timer contexts that never share. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteSessionRegistry.cs` | Accept window, one in-flight session per peer, injected clock. |
| `src/windows-native/LanMessenger/Core/Networking/Media/H264Bitstream.cs` | AVCC ↔ Annex-B conversion; mirror of the Swift implementation. |
| `src/windows-native/LanMessenger/Core/Crypto/PeerKeyTrust.cs` | Mirror of the Swift key-trust classifier. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteDesktopPolicy.cs` | Mirror of the Swift consent gate, including `RemoteDesktopMode`. `AppConfig` serializes the raw string rather than the enum: `System.Text.Json` throws on an unknown enum value, which would take the rest of the config with it. |
| `src/windows-native/LanMessenger/Core/Networking/Media/MediaControlMessage.cs` | Mirror of the Swift control codec. Every object is written by hand with `Utf8JsonWriter` in sorted key order and `UnsafeRelaxedJsonEscaping`, because `System.Text.Json` sorts nothing and escapes `/` and non-ASCII where Foundation does not. |
| `src/windows-native/LanMessenger/Core/Networking/Media/CaptureTargetSelector.cs` | Which GPU to capture from and which encoder to use, as pure functions of enumerated topology — so the decisions are tested against Optimus laptops, AMD boxes, Windows N SKUs and headless machines nobody here owns. Real hardware only proves the plumbing. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteInputGeometry.cs` | Mirror of the Swift geometry, plus the SendInput absolute conversion: divisor is `width - 1`, and the virtual screen origin is subtracted. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteHeldInput.cs` | Mirror of the Swift file, plus `SyncButtons`, because WinUI raises one press and one release however many buttons are used. |
| `src/windows-native/LanMessenger/Core/Networking/Media/KeyframeRequestLimiter.cs` | Mirror of the Swift limiter. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteChannelConnector.cs` | Mirror of the Swift connector. |
| `src/windows-native/LanMessenger/Core/Networking/Media/CapturePacing.cs` | `FramePacer`, when to convert a picture and when to send one that was kept, and `CaptureRecovery`, how to retry a lost desktop and when to give up. No DXGI and no clock, so both are tested. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteVideoParts.cs` | The interfaces a session sees its screen, encoder and decoder through, and `Nv12Layout`, which removes row padding. |
| `src/windows-native/LanMessenger/Core/Networking/Media/DesktopDuplicator.cs` | DXGI Desktop Duplication. Paces by declining the colour conversion rather than by declining to acquire — `AcquireNextFrame` is already the correct wait, and `Thread.Sleep` rounds up to the 15.6ms timer granularity. Carries the shared display's origin, which the absolute-coordinate conversion needs. |
| `src/windows-native/LanMessenger/Core/Networking/Media/ColorConverter.cs` | BGRA → NV12 and back, reusing one grown-on-demand buffer: a frame-sized allocation per frame lands on the Large Object Heap and took the process to 32GB of private commit in ten minutes. |
| `src/windows-native/LanMessenger/Core/Networking/Media/H264Encoder.cs` | The Media Foundation encoder, with **both** drive loops. A hardware MFT is asynchronous and must be driven from its `IMFMediaEventGenerator`; calling `ProcessInput`/`ProcessOutput` at any other moment returns `E_UNEXPECTED` forever. Counts consecutive failures and raises `OnFatalError` rather than logging the same line 34,731 times. |
| `src/windows-native/LanMessenger/Core/Networking/Media/H264Decoder.cs` | The decoder half. Sets a placeholder NV12 output type up front, because without one `ProcessOutput` answers `MF_E_TRANSFORM_TYPE_NOT_SET` forever — including the stream change you were hoping to learn the real format from. Reports `SurfaceHeight` beside `Height`, so chroma is read from the surface. |
| `src/windows-native/LanMessenger/Core/Networking/Media/MediaFoundationTuning.cs` | `MF_LOW_LATENCY` and the codec properties, applied to both halves. Without it the encoder buffers and the session ran two seconds behind. |
| `src/windows-native/LanMessenger/Core/Networking/Media/CodecApi.cs` | The `ICodecAPI` interop Vortice does not cover. Acquired per thread: the RCW has no proxy/stub, so a cross-thread call answers `E_NOINTERFACE` and forced keyframes silently stop working. |
| `src/windows-native/LanMessenger/Core/Networking/Media/VideoPresenter.cs` | The `IVideoPresenter` seam the viewer window implements, so the session has no reference to XAML. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteLatencyClock.cs` | Makes `now - capture_us` mean milliseconds whichever clock stamped the frame. Across two machines the raw subtraction is the gap between their Stopwatch origins — it once reported 32.5 days — so the session's best frame becomes the zero and `viewer_stats` says `clock=rel`. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteDesktopSession.cs` | Mirror of the Swift session: the one object that owns capture, encode, decode, presentation, the grant ladder, the guard, the indicator and the audit trail. Disposes what the capture loop reads only **after** the thread has joined. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteGrant.cs` | Mirror of the Swift grant ladder and consent request. One-way: a session that has ended stays ended. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteSessionStop.cs` | Stop reasons, their wire tokens, and the audit sentence for each — in both the host's and the viewer's voice. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteSessionGuard.cs` | Lock, sleep, session-switch and the kill shortcut, as the reasons a session ends without anyone clicking Stop. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteAuditEntry.cs` | Mirror of the Swift audit record. Derived members are `[JsonIgnore]`: `System.Text.Json` serializes get-only properties, so the record used to store its own rendered sentence. Keys are written in sorted order with relaxed escaping so the bytes match the Swift encoder. `HistoryEntry` builds the stored entry (outgoing, already read, no message id), and `SummaryOf` gives the sentence for any marked text, including one that will not decode. |
| `src/windows-native/LanMessenger/Core/Networking/Media/MediaClock.cs` | QPC in microseconds — the same counter Desktop Duplication's `LastPresentTime` uses, which is what makes a frame's stamp comparable with a reading taken here. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteClockSync.cs` | Mirror of the Swift clock-offset estimator. |
| `src/windows-native/LanMessenger/Core/Networking/Media/VideoFrameBudget.cs` | Mirror of the Swift frame budget, including the pipeline capacity the Quick Sync encoder needs. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteInputRecord.cs` | Mirror of the Swift input records, byte for byte. |
| `src/windows-native/LanMessenger/Core/Networking/Media/HidKeyMap.cs` | USB HID usage → PS/2 Set 1 scan code, and the inverse for capture. F1–F10 are contiguous and **F11/F12 are not**; the extended flag is part of the inverse key, because keypad 7 and Home share scan code 0x47. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteInputInjector.cs` | `SendInput`, with the grant re-checked per injection, the kill shortcut refused, and everything held released at teardown. Absolute coordinates span the **virtual desktop**, not the shared display. |
| `src/windows-native/LanMessenger/Core/Networking/Media/RemoteInviteCoordinator.cs` | Mirror of the Swift invite exchange, including the accept-window-before-accept ordering. |

| Path | Purpose |
|---|---|
| `src/windows-native/LanMessenger/UI/RemoteDesktop/RemoteDesktopController.cs` | The one place a session is started, routed and stopped. Composes `OnClosed` rather than replacing it, and skips empty control frames — the keepalive is one. |
| `src/windows-native/LanMessenger/UI/RemoteDesktop/RemoteDesktopShell.cs` | The windows, the dispatcher and the session guard behind one interface, so the controller's rules are tested without WinUI. |
| `src/windows-native/LanMessenger/UI/RemoteDesktop/RemoteViewerWindow.xaml` | Viewer window XAML: the `Image` surface and the input-capture `Grid` over it. |
| `src/windows-native/LanMessenger/UI/RemoteDesktop/RemoteViewerWindow.xaml.cs` | The viewer window and its `WriteableBitmap` presenter. Input is captured on a `Grid` over the `Image`, because an `Image` is not focusable and reports pointer coordinates in its own space. |
| `src/windows-native/LanMessenger/UI/RemoteDesktop/RemoteConsentWindow.xaml` | Consent prompt XAML: peer name, fingerprint, countdown, Decline as the default button. |
| `src/windows-native/LanMessenger/UI/RemoteDesktop/RemoteConsentWindow.xaml.cs` | The consent prompt: peer name, fingerprint, countdown, Decline as the default. |
| `src/windows-native/LanMessenger/UI/RemoteDesktop/RemoteHostIndicatorWindow.xaml` | Host indicator XAML: the always-on-top strip. |
| `src/windows-native/LanMessenger/UI/RemoteDesktop/RemoteHostIndicatorWindow.xaml.cs` | The persistent host indicator, naming the viewer and the grant level, with a stop control. |

## Windows Persistence Layer

| Path | Purpose |
|---|---|
| `src/windows-native/LanMessenger/Core/Persistence/AppDataFolder.cs` | Where the app-data folder is. Uses no other class, because the logger needs it while the stores are still loading. |
| `src/windows-native/LanMessenger/Core/Persistence/SafeFile.cs` | Reads and writes one data file without losing it: missing versus unreadable, retries, atomic save, `.bak`, and dated copies of damaged files. Mirror of `SafeFile.swift`. |
| `src/windows-native/LanMessenger/Core/Persistence/ConfigStore.cs` | App config schema, app-data paths (the log directory defers to `LanLogger`), save/load, and legacy Python config migration. |
| `src/windows-native/LanMessenger/Core/Persistence/HistoryStore.cs` | Encrypted history keyed by conversation id, cap, read flags, status updates, deletion, the one-time address→key re-filing at load, and the test-mode temp-file guard. |
| `src/windows-native/LanMessenger/Core/Persistence/DeliveredLedger.cs` | Ids of received messages that have left history, so a late copy is not shown as new. `delivered.json`, bounded per peer. Mirror of `DeliveredLedger.swift`. |
| `src/windows-native/LanMessenger/Core/Persistence/TestIsolation.cs` | Whether this process is an MSTest run, and the per-process temp paths that `HistoryStore`, `ConfigStore` and `LanLogger` use instead of `%APPDATA%` when it is. `KeyManager` uses it to stay away from the real key file. Mirror of `TestIsolation.swift`. |
| `src/windows-native/LanMessenger/Core/Persistence/PeerId.cs` | Conversation ids and the pure address→key migration. Mirror of `PeerID.swift`. |
| `src/windows-native/LanMessenger/Core/Persistence/MessageStatus.cs` | Central monotonic message-status ranking. |
| `src/windows-native/LanMessenger/Core/Persistence/FileTransferStore.cs` | Incoming temp files, the persisted outgoing queue, active transfer state, final filename dedupe, and removal of leftover `.part` files. |
| `src/windows-native/LanMessenger/Core/Persistence/AttachmentPath.cs` | Which file a stored attachment may name: never a network or device path for an incoming one, unless the inbox is there. |
| `src/windows-native/LanMessenger/Core/Persistence/FileBubbles.cs` | What a transfer may do to its bubble, and why a file failed. Mirror of the Swift file. |
| `src/windows-native/LanMessenger/Core/Persistence/WindowsFileName.cs` | Turns a name that is legal on a Mac into one Windows can save. |

## Windows Services

| Path | Purpose |
|---|---|
| `src/windows-native/LanMessenger/Core/Services/MessagingService.cs` | Text send/receive, typing, receipts, pending retry, reply metadata, logs, and status updates. |
| `src/windows-native/LanMessenger/Core/Services/FileTransferService.cs` | File send/receive, encrypted chunks, per-transfer channels, queued retry, and progress callbacks. |
| `src/windows-native/LanMessenger/Core/Services/OutgoingFile.cs` | Opens a file for sending, sharing it with a program that has it open, or says why it cannot be sent. |
| `src/windows-native/LanMessenger/Core/Services/NotificationService.cs` | Windows toast notification wrapper. Each toast names its conversation, and `Activated` reports a click inside the running process. |
| `src/windows-native/LanMessenger/Core/Services/SingleInstance.cs` | Keeps the app to one copy per Windows session, using a named mutex and event; a second launch shows the first one's window. |
| `src/windows-native/LanMessenger/Core/Services/StartupNotices.cs` | Data problems found while starting, shown in a message box once the window is up. |
| `src/windows-native/LanMessenger/Core/Services/UpdateService.cs` | GitHub release checks, EXE download with a stall limit, required SHA256 verification, elevated silent installer handoff, the script that reopens the app after a failed install, and the report after it. Also builds the in-app changelog (`StripReleasePageSections` + `MergedReleaseNotes`), which merges every release between the installed build and the offered one. |
| `src/windows-native/LanMessenger/Core/Services/LanLogger.cs` | Structured log writer under `%APPDATA%\LanMessenger\Logs`. Owns the `LogChannel` enum, from which the bug-report export bundle is derived. |
| `src/windows-native/LanMessenger/Core/Services/RelayClient.cs` | The relay address check (`RelayEndpoint`), the `/store`, `/pending` and `/message` calls, the meaning of each Worker answer, and record-by-record decoding. |
| `src/windows-native/LanMessenger/Core/Services/RemoteDesktopService.cs` | App-facing surface for remote desktop: inbound `media_attach` adoption and control-packet handling. Mirror of the macOS service. |
| `src/windows-native/LanMessenger/Core/Services/CryptoRuntimeDiagnostics.cs` | One-time diagnostics for libsodium and VC++ runtime DLL availability. |
| `src/windows-native/LanMessenger/Core/Services/RelayControl.cs` | Control envelope that carries an edit or delete through the relay mailbox when the peer is off-LAN: `__CTRL__:` marker, encode/decode, target validation, and fresh-record-id generation. Also `RelayReply`, the encrypted quote of a relayed reply. |
| `src/windows-native/LanMessenger/Core/Services/ClipboardAttachments.cs` | Decides what Ctrl+V in the composer means (files beat a bitmap; a bitmap only wins with no text alongside) and names pasted-image files. WinRT-free so the precedence rules compile and test off Windows. |
| `src/windows-native/LanMessenger/Core/Services/Win32FileDialog.cs` | Win32 open/save/folder dialogs (`GetOpenFileNameW`, `GetSaveFileNameW`, `SHBrowseForFolderW`) used instead of the WinRT pickers, whose shell broker throws `COMException 0x80004005` in this unpackaged process. STA/UI-thread only. |
| `src/windows-native/LanMessenger/Core/Services/PastedImageWriter.cs` | Decodes a clipboard bitmap and re-encodes it as PNG into the configured screenshot folder, returning the path for the existing file-transfer pipeline. |
| `src/windows-native/LanMessenger/Core/Services/ScreenshotService.cs` | Primary-display and per-window capture via GDI `CopyFromScreen`/`PrintWindow`; `CropToRegionAsync` crops a captured PNG to a pixel rectangle for the drag-to-select-region flow. Writes PNG to the configured screenshot folder (default `%USERPROFILE%\Downloads\LAN Messenger Screenshots`, never `%TEMP%` — history stores absolute paths) and returns the path for the existing file-transfer pipeline. |

## Windows UI

| Path | Purpose |
|---|---|
| `src/windows-native/LanMessenger/UI/AppModel.cs` | Root observable state, service wiring, peers, conversations, pending queues, contacts, read receipts, updates, and actions. |
| `src/windows-native/LanMessenger/UI/ReadingState.cs` | Whether the window is in front, and whether the user could be reading a conversation right now. Decides toasts and read receipts. Mirrors `ReadingState.swift`. |
| `src/windows-native/LanMessenger/UI/Theme.cs` | Shared brushes for code-behind, all sourced from `GlassTokens`; rebuilt by `Initialize(isDark, transparencyEnabled)`, which raises `Theme.Changed` so on-screen bubbles and rows repaint. |
| `src/windows-native/LanMessenger/UI/GlassDialog.cs` | `GlassDialog.Apply`: every `ContentDialog` as a thick-glass sheet (`GlassDialogStyle`) with its buttons in their roles: primary brand, danger for a destructive confirmation, glass for a side trip. `scrollingBody` puts a sheet whose whole body scrolls on an opaque ground (`GlassScrollingDialogStyle`). |
| `src/windows-native/LanMessenger/UI/SheetScrollEdges.cs` | Soft scroll edges for such a sheet (Settings): rows dissolve into it under the title and above the buttons instead of being cut by the viewport. Gradients in the sheet's exact colour, read from its ground and sheen at that height; shown only while content lies beyond an edge; bring-into-view kept clear of them. `SheetEdgeColors` holds the XAML-free colour arithmetic. |
| `src/windows-native/LanMessenger/UI/GlassControls.cs` | Glass recipes for controls built in code: keyed style lookup, `ApplyList` (glass list rows), `ApplyBrandCheck` (a brand check box). |
| `src/windows-native/LanMessenger/UI/AvatarControl.xaml` | Avatar control XAML. |
| `src/windows-native/LanMessenger/UI/AvatarControl.xaml.cs` | Avatar image/initial rendering logic. |
| `src/windows-native/LanMessenger/UI/GlassTokens.cs` | **Generated** by `scripts/design/gen_tokens.py`. Every colour token as `<Name>Light`/`<Name>Dark`, `Pick`, `All`, and `Radius`/`Space`/`Size`/`Acrylic` constants for code-behind. Do not edit. |
| `src/windows-native/LanMessenger/Styles/GlassTokens.xaml` | **Generated.** Light, Dark and HighContrast theme dictionaries: `Token<Name>Brush`/`Token<Name>Color` per colour token, the three `Glass*AcrylicBrush`es, `GlassSheenBrush`, `GlassRimBrush`; radius, size and space resources; the type ramp as `TokenType<Name>Style`. Do not edit. |
| `src/windows-native/LanMessenger/UI/AvatarPalette.cs` | The eight `avatar-*` colours and which one a name gets (FNV-1a over UTF-16 code units, identical to macOS). WinRT-free so it compiles and tests off a UI host; `Theme` turns it into brushes. |
| `src/windows-native/LanMessenger/UI/TypingIndicatorControl.xaml` | Three dots plus the `Border` that becomes an incoming bubble for the thread copy. |
| `src/windows-native/LanMessenger/UI/TypingIndicatorControl.xaml.cs` | Staggered pulse storyboard built in code (targets the dot objects directly, so it works inside a `ListView` footer and a `DataTemplate`), `IsActive` start/stop, and the dot size/spacing/brush knobs the header and sidebar use. |
| `src/windows-native/LanMessenger/UI/Sidebar/SidebarControl.xaml` | Sidebar list UI. |
| `src/windows-native/LanMessenger/UI/Sidebar/SidebarControl.xaml.cs` | Sidebar row collection updates, selection, settings/contacts/archive events. |
| `src/windows-native/LanMessenger/UI/Sidebar/ConversationRowControl.xaml` | Conversation row XAML. |
| `src/windows-native/LanMessenger/UI/Sidebar/ConversationRowControl.xaml.cs` | Conversation row binding and visual updates, including swapping the message preview for the typing dots. |
| `src/windows-native/LanMessenger/UI/Sidebar/ContactsPage.xaml` | Contacts page XAML. |
| `src/windows-native/LanMessenger/UI/Sidebar/ContactsPage.xaml.cs` | Contact list view models, add/search/edit/delete events. |
| `src/windows-native/LanMessenger/UI/Sidebar/ArchivedPage.xaml` | Archived conversation page XAML. |
| `src/windows-native/LanMessenger/UI/Sidebar/ArchivedPage.xaml.cs` | Archived list binding and open/back events. |
| `src/windows-native/LanMessenger/UI/Sidebar/ContactEditorDialog.cs` | Contact editor, peer picker, naming dialog, and new-message dialog implementations. |
| `src/windows-native/LanMessenger/UI/Chat/ChatPage.xaml` | Chat page XAML. The thread's `ItemTemplateSelector` gives each row a bubble or, for a remote-desktop audit record, a `RemoteAuditRowControl`. |
| `src/windows-native/LanMessenger/UI/Chat/ChatPage.xaml.cs` | `MessageRowViewModel`, including `From`, which builds a row from a history entry and decides the context menu's permissions (`IsEditable`, `CanReply`, `CanDeleteForEveryone`), and `MessageRowTemplateSelector`. Then the page itself: chat binding, selected peer handling, read receipts, messages, reply behavior, transfers, per-conversation draft save/restore (`AppModel.Drafts`), message deletion (`RequestDeleteMessage`), the thread-wide file drop target (`WireDropTargets` + `AcceptFileDrag`/`Page_Drop` + `DropOverlay`; handlers registered on `MessagesList`/`Composer` with `handledEventsToo` as well as on the page root, and strictly synchronous in `DragEnter`/`DragOver`), the jump-to-latest button, the latched `_pinnedToBottom` scroll rule with its settle timer (`ScrollToBottomSettled`) and `OnWindowShown` re-pin, the typing indicator (`UpdateTypingIndicator` drives the header dots and the `ListView` footer bubble), and the screenshot capture flow including drag-to-select-region. |
| `src/windows-native/LanMessenger/UI/Chat/EditDraft.cs` | The unsent draft that editing a message displaces. Mirrors `EditDraft.swift`. |
| `src/windows-native/LanMessenger/UI/Chat/ImageDecodeLimit.cs` | Reads a picture's size from its header, without decoding it, and says how large to decode it, or to refuse. Mirrors `BoundedImage.swift`. |
| `src/windows-native/LanMessenger/UI/Chat/MediaPreviewWindow.xaml` | Full-size image/video preview window XAML. |
| `src/windows-native/LanMessenger/UI/Chat/MediaPreviewWindow.xaml.cs` | The full-size image and video preview an attachment bubble opens. |
| `src/windows-native/LanMessenger/UI/Chat/ComposerControl.xaml` | Composer XAML with text entry, send, attachment, and screenshot UI. File drops belong to `ChatPage`, which covers the whole thread; `InputBox` pins `AllowDrop="False"` so the TextBox can't claim one. |
| `src/windows-native/LanMessenger/UI/Chat/ComposerControl.xaml.cs` | Composer key handling, typing callbacks, the `Send` callback (whose answer decides whether the box is emptied), file picker request, Ctrl+V paste-to-attach (`FilesPasted`, naming the conversation that was open), screenshot-request event, and a `Text` property used to save/restore per-conversation drafts. |
| `src/windows-native/LanMessenger/UI/Chat/TypingNotifier.cs` | Remembers which conversation was told that we are typing, so "stopped" goes to the same one after a switch. |
| `src/windows-native/LanMessenger/UI/Chat/MessageBubbleControl.xaml` | Message/file bubble XAML including the inline image tile, video poster tile, document action row, and the "Delete for Me" / "Delete for Everyone" context-menu items. |
| `src/windows-native/LanMessenger/UI/Chat/MessageBubbleControl.xaml.cs` | Bubble rendering, inline media branching, the file bubble a broken picture falls back to, "Open" / "Show in folder" actions, status visuals, reply interactions, modal preview launch, drag-out of the attached file (`CanDrag` + `DragStarting`), the "deleted message" placeholder, and delete-menu click handlers. |
| `src/windows-native/LanMessenger/UI/Chat/RemoteAuditRowControl.xaml` | The design system's RemoteAuditRow: a centred flat-glass capsule with an icon, the summary at 11px with the peer's name in semibold primary ink, and the time at 9px, all in secondary ink. It has no context menu. |
| `src/windows-native/LanMessenger/UI/Chat/RemoteAuditRowControl.xaml.cs` | Fills the audit row from its `MessageRowViewModel`. The icon is an eye, a hand, a slashed hand or a stop, and the duration is appended once a session has ended. Mirror of `RemoteAuditRowView.swift`. |
| `src/windows-native/LanMessenger/UI/Chat/ScreenshotDialogs.cs` | `ScreenshotWindowPickerDialog` (choose "Select region...", a window, or full screen) and `ScreenshotPreviewDialog` (send/cancel preview). |
| `src/windows-native/LanMessenger/UI/Chat/RegionSelectOverlayWindow.xaml.cs` | Full-screen borderless overlay over the primary display for drag-to-select-region screenshot capture; crops the pre-captured backing bitmap to the dragged rectangle. Code-only window — there is no matching `.xaml`. Primary-display only — multi-monitor and per-window hover highlighting are follow-ups. |
| `src/windows-native/LanMessenger/UI/Chat/MediaTypes.cs` | Extension-based image/video classification (`MediaKind`) and `FileReveal` helper that calls `explorer.exe /select` off the UI thread. |
| `src/windows-native/LanMessenger/UI/Chat/MediaPreviewDialog.xaml` | Modal media viewer XAML (image / `MediaPlayerElement`). |
| `src/windows-native/LanMessenger/UI/Chat/MediaPreviewDialog.xaml.cs` | Modal viewer code-behind: lazy media-source binding, transport-control teardown on close, and "Show in folder" primary-button handling. |
| `src/windows-native/LanMessenger/UI/Chat/FileTransferBannerControl.xaml` | File transfer banner XAML. |
| `src/windows-native/LanMessenger/UI/Chat/FileTransferBannerControl.xaml.cs` | File transfer banner code-behind. |
| `src/windows-native/LanMessenger/UI/Settings/SettingsPage.xaml` | Settings dialog XAML: grouped rows in one scroll area, with the two scroll-edge rectangles laid over its ends. |
| `src/windows-native/LanMessenger/UI/Settings/SettingsPage.xaml.cs` | Settings save logic, inbox/screenshot folder pickers and log-bundle export (all via `Win32FileDialog`), update check/install UI, tray preferences. |

## Windows Tests

| Path | Purpose |
|---|---|
| `src/windows-native/LanMessenger.Tests/GlassTokensTests.cs` | Mirror of the Swift token suite: spot values, contrast floors, avatar agreement. |
| `src/windows-native/LanMessenger.Tests/SheetScrollEdgesTests.cs` | The scroll edges' colour arithmetic: compositing, sampling a gradient at a position, the fade's stops, an opaque scrolling-sheet ground, and the sheen reaching the top edge but not the bottom. |
| `src/windows-native/LanMessenger.Tests/AvatarPaletteTests.cs` | Mirror of the Swift avatar suite, against the shared vector. |
| `src/windows-native/LanMessenger.Tests/SingleInstanceTests.cs` | A second launch is refused and shows the first copy, including one made while that copy is still starting, and quitting frees the name. |
| `src/windows-native/LanMessenger.Tests/EditDraftTests.cs` | The draft across edits, and the contact-removal warning. |
| `src/windows-native/LanMessenger.Tests/ImageDecodeLimitTests.cs` | Picture limits, and measuring a small PNG or GIF that claims a huge size. |
| `src/windows-native/LanMessenger.Tests/ReadingStateTests.cs` | When a conversation counts as being read, and that nothing is read while toasts are shown. |
| `src/windows-native/LanMessenger.Tests/TestIsolationTests.cs` | Mirror of the Swift suite: logs, config and history resolve to scratch under MSTest, never to `%APPDATA%`. |
| `src/windows-native/LanMessenger.Tests/PeerIdTests.cs` | Mirror of the Swift conversation-id and claimed-sender suites, against the shared vector. |
| `src/windows-native/LanMessenger.Tests/ClipboardAttachmentsTests.cs` | Ctrl+V paste precedence and pasted-image filename safety. |
| `src/windows-native/LanMessenger.Tests/DataSafetyTests.cs` | Mirror of the Swift suite, with file locks and DPAPI files in temp. |
| `src/windows-native/LanMessenger.Tests/UpdateSafetyTests.cs` | Checksum lookup and refusal, stalled downloads, the report after an update, and the relaunch script run against a stand-in app. |
| `src/windows-native/LanMessenger.Tests/FileTransferServiceTests.cs` | Mirror of the Swift suite, plus many transfers at once and files open in another program. |
| `src/windows-native/LanMessenger.Tests/FileBubblesTests.cs` | Mirror of the Swift suite. |
| `src/windows-native/LanMessenger.Tests/FileNameTests.cs` | Names from a Mac, checked against the rules and by creating them on the real file system. |
| `src/windows-native/LanMessenger.Tests/ConfigStoreTests.cs` | Config and filename sanitization tests. |
| `src/windows-native/LanMessenger.Tests/CryptoTests.cs` | Session/history crypto round trips and known vector tests. |
| `src/windows-native/LanMessenger.Tests/FrameCodecTests.cs` | Frame codec and known frame tests. |
| `src/windows-native/LanMessenger.Tests/RelayControlTests.cs` | Relay control envelope round-trip, cross-platform decode, and rejection rules. |
| `src/windows-native/LanMessenger.Tests/MessageDeliveryTests.cs` | Mirror of the Swift delivery suite, plus the heartbeat update and the typing notifier. |
| `src/windows-native/LanMessenger.Tests/MessageEditTests.cs` | Message-edit rules: the requireIncoming security gate, attachments/deleted messages being uneditable, history back-compat, and `edit_message` packet validation. |
| `src/windows-native/LanMessenger.Tests/UpdateNotesTests.cs` | In-app changelog: release-page stripping, and merging every version between the installed build and the offered one (ordering, de-duplication, upper bound). Mirrors `UpdateNotesTests.swift`. |
| `src/windows-native/LanMessenger.Tests/HistoryStoreTests.cs` | History encryption, cap, wrong-key, and known history vector tests. |
| `src/windows-native/LanMessenger.Tests/MessageStatusTests.cs` | Monotonic status behavior tests. |
| `src/windows-native/LanMessenger.Tests/NetworkInterfaceMonitorTests.cs` | Adapter filtering and broadcast tests. |
| `src/windows-native/LanMessenger.Tests/PacketValidatorTests.cs` | Packet validation and sanitization tests, including discovery/goodbye types. |
| `src/windows-native/LanMessenger.Tests/InboundPacketTests.cs` | Mirror of the Swift hostile-packet suite, against the shared vector. |
| `src/windows-native/LanMessenger.Tests/InboundTextTests.cs` | Mirror of the Swift suite, plus which paths an incoming attachment may name. |
| `src/windows-native/LanMessenger.Tests/InboundConnectionTests.cs` | The connection gate and frame reading. |
| `src/windows-native/LanMessenger.Tests/PresenceEvaluatorTests.cs` | LAN presence state-machine transitions (online/probing/offline). |
| `src/windows-native/LanMessenger.Tests/RemoteSessionCryptoTests.cs` | Remote-desktop handshake, mirror of the macOS suite plus the shared vector. |
| `src/windows-native/LanMessenger.Tests/MediaFrameTests.cs` | Media framing, mux and demux, plus the shared frame vector. |
| `src/windows-native/LanMessenger.Tests/RemoteDesktopQueueTests.cs` | Media threading invariant; mirror of the macOS queue tests. |
| `src/windows-native/LanMessenger.Tests/H264BitstreamTests.cs` | AVCC ↔ Annex-B conversion against the real encoder artefact. |
| `src/windows-native/LanMessenger.Tests/ProtocolCapabilityTests.cs` | Mirror of the Swift `caps` suite; asserts the same wire key and token string. |
| `src/windows-native/LanMessenger.Tests/RemoteDesktopPolicyTests.cs` | Mirror of the Swift consent-gate suite, with the key-trust cases folded in. |
| `src/windows-native/LanMessenger.Tests/RemoteSessionShapeTests.cs` | The grant ladder, the stop reasons and the audit trail, mirroring three Swift suites — including the stored record's exact key set, because the two platforms write into the same history. |
| `src/windows-native/LanMessenger.Tests/RemoteAuditTests.cs` | The audit trail as it reaches the conversation, mirroring the Swift suite. A record survives the history file's format, the stored bytes match the Swift encoder, the sidebar preview shows the sentence rather than the JSON (including for a record this build cannot read), and the chat row is a system line with no edit, reply or delete-for-everyone. |
| `src/windows-native/LanMessenger.Tests/RemoteInviteCoordinatorTests.cs` | Mirror of the Swift invite-exchange suite, including the registry snapshot at the moment `remote_accept` is written. |
| `src/windows-native/LanMessenger.Tests/RemoteInputRecordTests.cs` | Mirror of the Swift record suite. The byte expectations are hand-computed from PROTOCOL.md, not captured from this implementation. |
| `src/windows-native/LanMessenger.Tests/RemoteInputGeometryTests.cs` | Mirror of the Swift geometry suite, plus the virtual-desktop absolute conversion. |
| `src/windows-native/LanMessenger.Tests/RemoteHeldInputTests.cs` | Mirror of the Swift suite, plus several buttons at once. |
| `src/windows-native/LanMessenger.Tests/RemoteInputInjectorTests.cs` | What would go to `SendInput`: scroll signs and fractions, absolute positions, everything lifted at the end. |
| `src/windows-native/LanMessenger.Tests/KeyframeRequestLimiterTests.cs` | Mirror of the Swift suite. |
| `src/windows-native/LanMessenger.Tests/RemoteChannelConnectorTests.cs` | Mirror of the Swift suite. |
| `src/windows-native/LanMessenger.Tests/CapturePacingTests.cs` | The pacer, the recovery schedule and the NV12 row copy. |
| `src/windows-native/LanMessenger.Tests/RemoteDesktopFakes.cs` | A screen, an encoder, a decoder, windows and an in-memory connection for the two suites below. |
| `src/windows-native/LanMessenger.Tests/RemoteDesktopSessionTests.cs` | The capture loop and the control channel: UAC, resolution changes, faults, the last frame of a burst, keyframes, revoke. |
| `src/windows-native/LanMessenger.Tests/RemoteDesktopControllerTests.cs` | Whole sessions over an in-memory connection: every end tears down everything, a second viewer is refused, a prompt answers only for its session. |
| `src/windows-native/LanMessenger.Tests/RemoteSessionGuardTests.cs` | That Windows accepts the request for sleep notifications. |
| `src/windows-native/LanMessenger.Tests/HidKeyMapTests.cs` | The scan-code table and its inverse: no two usages sharing a code, and the extended flag carried through the round trip. |
| `src/windows-native/LanMessenger.Tests/CaptureTargetSelectorTests.cs` | Nine machine topologies, only one of which we own. |
| `src/windows-native/LanMessenger.Tests/MediaControlMessageTests.cs` | Mirror of the Swift control-codec suite, against the shared vector. |
| `src/windows-native/LanMessenger.Tests/RemoteLatencyClockTests.cs` | The one piece of stats arithmetic whose correctness depends on which machine stamped the frame. |
| `src/windows-native/LanMessenger.Tests/RemoteClockSyncTests.cs` | The clock-offset arithmetic, built from a known ground truth — a wrong offset produces a plausible number, which is how the 32.5-day reading survived a whole evening. |
| `src/windows-native/LanMessenger.Tests/VideoFrameBudgetTests.cs` | The two-frame rule, and why a codec pipeline gets a different number. |
| `src/windows-native/LanMessenger.Tests/known_good_exchange.json` | Cross-platform crypto/framing/history test vectors. |
| `src/windows-native/LanMessenger.Tests/remote_handshake_vector.json` | Shared handshake vector. Must stay byte-identical to the macOS copy. |
| `src/windows-native/LanMessenger.Tests/media_frame_vector.json` | Shared media-frame vector. Must stay byte-identical to the macOS copy. |
| `src/windows-native/LanMessenger.Tests/avatar_palette_vector.json` | Shared avatar vector. Must stay byte-identical to the macOS copy. |
| `src/windows-native/LanMessenger.Tests/peer_id_vector.json` | Shared conversation-id vector. Must stay byte-identical to the macOS copy. |
| `src/windows-native/LanMessenger.Tests/inbound_packet_vector.json` | Shared packet vector. Must stay byte-identical to the macOS copy. |
| `src/windows-native/LanMessenger.Tests/windows_h264_sample.h264` | The same real-encoder artefact the macOS suite uses. |

## Spikes

Throwaway diagnostics. Not part of the shipping app, not referenced by
`LanMessenger.sln`, not built by CI. A spike is deleted once its question is
settled and the answer is written down in `docs/`.

| Path | Purpose |
|---|---|
| `spikes/README.md` | What each spike answers, where it must be run, and the results of every run so far. |
| `spikes/windows-mf-probe/Program.cs` | WS0 of the remote-desktop work: enumerates H.264 encoder MFTs, checks `ICodecAPI` reachability, tries Desktop Duplication, encodes NV12 to Annex-B, and (`--decode=`) feeds an Annex-B file to the Media Foundation decoder. The encode and decode stages are working reference code for the Windows half of WS4b and WS5. |
| `spikes/windows-mf-probe/WindowsMediaProbe.csproj` | Vortice-based project file for the probe. AnyCPU, so it reports the OS's own capability rather than the emulated one. |

## Generated Or Ignored Runtime Areas

These directories may exist locally but are not source:

| Path | Purpose |
|---|---|
| `dist/` | Generated release artifacts from packaging. |
| `builds/` | Historical/generated build artifacts; ignored. |
| `releases/` | Historical/generated release artifacts; ignored. |
| `Logs/` | Local runtime logs; ignored. |
| `.claude/worktrees/` | Claude/Codex worktrees; ignored. |
| `src/macos/.build/` | SwiftPM build output; ignored. |
| `src/macos/build/` | macOS packaging build directory; ignored. |
| `src/macos/LanMessenger.xcodeproj/` | Generated by XcodeGen; ignored. |

## Ownership Cheatsheet

| If you are changing... | Start here |
|---|---|
| Wire format | `PROTOCOL.md`, then both `Core/Protocol` trees |
| Encryption | both `Core/Crypto` trees and both crypto tests |
| Discovery | `DiscoveryService` and `NetworkInterfaceMonitor` on both platforms |
| Text message behavior | `MessagingService`, `HistoryStore`, `MessageStatus`, `AppModel` |
| File transfer behavior | `FileTransferService`, `FileTransferStore`, `FileBubbles`, `OutgoingFile`, packet validation |
| Contacts/conversations | `AppModel`, platform sidebar/contact UI |
| macOS UI shell | `LanMessengerApp.swift`, `UI/*` Swift files |
| Windows UI shell | `MainWindow.xaml(.cs)`, `UI/*` XAML/C# files |
| macOS packaging | `scripts/macos/package.sh`, `src/macos/project.yml`, macOS workflow |
| Windows packaging | `LanMessenger.csproj`, `LanMessenger.iss`, Windows workflow |
| Remote desktop | `docs/REMOTE_DESKTOP.md` first, then `PROTOCOL.md` → Remote Desktop, then both `Core/Networking/Media` trees |
| Media framing or the media handshake | both `Core/Networking/Media` and `RemoteSessionCrypto` trees, **and both copies of `remote_handshake_vector.json` / `media_frame_vector.json`** |
| Updates | platform `UpdateService` files and release workflows |
| CI failure reporting | `.github/actions/report-failure`, platform workflows |
