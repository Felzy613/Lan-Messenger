import Foundation
import AppKit
import CoreMedia
import CoreVideo

// The object the plan forgot.
//
// Twelve workstreams built capture, encode, transport, decode, presentation,
// consent, the host indicator, the kill switch and the audit trail — and nothing
// that connects any of them. Each piece is tested in isolation and none of them
// had a caller, which is why the feature was ninety per cent complete and zero
// per cent usable.
//
// This is that caller. It owns one session's whole life:
//
//   host    capture → encode → Annex-B → (wire)
//   viewer  (wire) → decode → sample buffers → presenter
//
// and everything around the edges: the grant ladder, the guard that stops the
// session when nobody is there to press Stop, the indicator, and the audit
// entries. The ordering of teardown lives here and only here — release capture,
// take the indicator down, disarm the guard, write the audit line — because
// smeared across notification handlers it would be subtly different every time.

@MainActor
final class RemoteDesktopSession {

    enum Mode: Equatable {
        /// We are sharing our screen with `peerName`.
        case host(peerName: String, peerIP: String)
        /// We are watching `peerName`'s screen.
        case viewer(peerName: String, peerIP: String)

        var peerName: String {
            switch self {
            case .host(let name, _), .viewer(let name, _): return name
            }
        }

        var capturesLocally: Bool {
            switch self {
            case .host: return true
            case .viewer: return false
            }
        }

        var presentsLocally: Bool {
            switch self {
            case .viewer: return true
            case .host: return false
            }
        }
    }

    enum StartFailure: Error, CustomStringConvertible {
        case alreadyRunning
        /// The peer left while this side was still starting.
        case channelClosed
        case capture(ScreenCaptureError)
        case encoder(Error)

        var description: String {
            switch self {
            case .alreadyRunning: return "a remote desktop session is already running"
            case .channelClosed:  return "the other side left before sharing started"
            case .capture(let e):  return e.description
            case .encoder(let e):  return "could not start the encoder: \(e)"
            }
        }
    }

    // MARK: - Observable state

    private(set) var mode: Mode?
    private(set) var grant = RemoteGrantState()
    private(set) var startedAt: Date?
    private(set) var dimensions: H264VideoDimensions?

    /// What the host last said about itself. Viewer side; nil when there is
    /// nothing worth telling the user.
    private(set) var hostState: RemoteHostState?

    var isRunning: Bool { mode != nil }

    /// True from the moment a transport is taken until its session is running or
    /// has failed. Starting capture is a real wait, and this object is every bit
    /// as taken during it as it is afterwards.
    private var isStarting = false

    /// Whether this object already belongs to a channel. A second one must be
    /// refused, never swapped in.
    var isBusy: Bool { isRunning || isStarting }

    /// The live session's id, for tying a prompt or an answer to it.
    var sessionID: String? { isRunning ? media?.sessionID : nil }

    /// Whether `media` is the channel this session runs on. Two can be open at
    /// once — the live one, and one about to be refused — and what happens to
    /// the second is none of the first one's business.
    func isCurrent(_ media: MediaSession) -> Bool { self.media === media }

    /// Fires whenever the session starts, changes grant, or ends, so the UI can
    /// follow without polling.
    var onChange: (() -> Void)?
    /// Fires with the reason a session ended, for anything that wants to say so.
    var onEnded: ((RemoteStopReason) -> Void)?
    /// Fires when the clock estimate improves, so a presenter can start
    /// reporting a latency that means something.
    var onClockSynced: ((RemoteClockSync) -> Void)?

    // MARK: - Machinery

    private var capture: RemoteCaptureSource?
    private var sendPipeline: VideoSendPipeline?
    private var receivePipeline: VideoReceivePipeline?

    /// The transport. Set by `adopt(_:)` before `start` is ever called, so it
    /// is present for the whole life of a running session.
    private var media: MediaSession?

    /// Host side only. A viewer has none, which is the first of the two gates on
    /// injection — the second is the grant check inside the injector itself.
    private var injector: RemoteInputInjector?

    /// How far the peer's media clock is from ours, measured rather than
    /// assumed. Until this is synced a viewer's latency figure is off by the gap
    /// between two boot times — 32.5 days, on the first real session.
    private(set) var clockSync = RemoteClockSync()

    /// Pings sent and not yet answered, by id. Bounded: a peer that never
    /// answers must not grow this forever.
    private var outstandingPings: [UInt64: UInt64] = [:]
    private var nextPingID: UInt64 = 1

    /// Viewer side: how often a damaged picture may ask for repair.
    private var keyframeLimiter = KeyframeRequestLimiter()

    /// Raised when the peer asks for control. The second consent prompt is the
    /// interface's business, so this object only reports the request.
    var onControlRequested: (() -> Void)?
    private var presenter: SampleBufferVideoPresenter?
    private let guardian: RemoteSessionGuarding
    private let indicator: RemoteHostIndicating
    private let makeCapture: (ScreenCaptureConfiguration) -> RemoteCaptureSource
    private let postEvent: (CGEvent) -> Void

    /// Where decoded frames go. Set by the owner before starting, so the window
    /// is the caller's business rather than this object's.
    var onSample: ((CMSampleBuffer) -> Void)?
    /// The layer a viewer window should host. Present only while a session that
    /// presents locally is running.
    var videoLayer: CALayer? { presenter?.layer }

    private let appendAudit: (RemoteAuditEntry) -> Void

    /// Tells the peer why this ended, over TCP 54232 rather than the media
    /// channel — so it still works when the media channel is what broke.
    /// Injected, because the session knows nothing about the invite exchange.
    var announceEnd: ((String, String, RemoteStopReason) -> Void)?

    /// - Parameter appendAudit: writes a record into the conversation. Injected
    ///   rather than reached for, so a session can be exercised without a
    ///   history store. The rest are the things a test must not touch for real:
    ///   the screen, the global hotkey, the indicator and the pointer.
    init(appendAudit: @escaping (RemoteAuditEntry) -> Void = { _ in },
         makeCapture: @escaping (ScreenCaptureConfiguration) -> RemoteCaptureSource = {
             ScreenCaptureSource(configuration: $0)
         },
         guardian: RemoteSessionGuarding? = nil,
         indicator: RemoteHostIndicating? = nil,
         postEvent: @escaping (CGEvent) -> Void = RemoteInputInjector.postToSystem) {
        self.appendAudit = appendAudit
        self.makeCapture = makeCapture
        self.guardian = guardian ?? RemoteSessionGuard()
        self.indicator = indicator ?? RemoteHostIndicatorPresenter.shared
        self.postEvent = postEvent
    }

    // MARK: - Start

    /// Shares this screen with a peer. The media channel is already attached and
    /// reading by the time this is called — the invite exchange owns that, and
    /// hands the running session in.
    func startHosting(peerName: String, peerIP: String, media: MediaSession,
                      configuration: ScreenCaptureConfiguration = ScreenCaptureConfiguration())
    async throws {
        try await begin(.host(peerName: peerName, peerIP: peerIP), on: media,
                        configuration: configuration)
    }

    /// Watches a peer's screen. Captures nothing.
    func startViewing(peerName: String, peerIP: String, media: MediaSession) async throws {
        try await begin(.viewer(peerName: peerName, peerIP: peerIP), on: media,
                        configuration: ScreenCaptureConfiguration())
    }

    /// Refuses before it adopts. In the other order, a second viewer was turned
    /// away only after its transport had replaced the live one: the first
    /// viewer's channel stayed open and could still send input, but nothing here
    /// referred to it any more, so Stop closed the wrong socket.
    private func begin(_ mode: Mode, on media: MediaSession,
                       configuration: ScreenCaptureConfiguration) async throws {
        guard !isBusy else { throw StartFailure.alreadyRunning }
        isStarting = true
        defer { isStarting = false }

        adopt(media)
        do {
            try await start(mode: mode, configuration: configuration)
        } catch {
            // Let go of it, so nothing that arrives on it afterwards is heard.
            // Closing it is the caller's: it is the caller's to explain.
            self.media = nil
            presenter = nil
            receivePipeline = nil
            throw error
        }
    }

    /// Takes the transport and wires inbound routing — for BOTH roles, which is
    /// the entire point of it being here rather than inside `start`.
    ///
    /// This wiring used to live inside `start`'s `presentsLocally` block, so a
    /// **host never set `onFrame` at all** and ignored everything the viewer
    /// ever said: `control_request`, every input record, every keyframe
    /// request. Nothing logged it, because a host has nothing to say about
    /// frames it was never handed. Video is one-way and the keepalives that
    /// keep the watchdog quiet are consumed inside `MediaSession` before this
    /// callback, so the session looked perfect from both ends — it presented
    /// as "Request Control does nothing, anywhere, silently".
    ///
    /// Frames arrive on the media session's read thread, so the hop to the main
    /// actor is not optional. Every one is checked against the current channel
    /// after that hop: a channel that was refused, or that belonged to the
    /// session before this one, must not steer this one.
    func adopt(_ media: MediaSession) {
        self.media = media
        media.onFrame = { [weak self, weak media] frame in
            Task { @MainActor [weak self, weak media] in
                guard let self, let media, self.isCurrent(media) else { return }
                self.route(frame)
            }
        }
        // The clock estimate rides the keepalive rather than owning a timer:
        // that tick already runs on the media session's timer context, which is
        // the one context guaranteed not to be the read loop. A ping scheduled
        // onto the read loop would never be dequeued, which is the failure this
        // project has now had three times.
        media.onKeepaliveTick = { [weak self, weak media] in
            Task { @MainActor [weak self, weak media] in
                guard let self, let media, self.isCurrent(media) else { return }
                self.sendPing()
            }
        }
    }

    // MARK: - Clock sync

    /// Asks the peer what time it is. Both roles ping: the host wants the
    /// estimate too, for the round-trip figure in its own stats.
    private func sendPing() {
        guard media != nil else { return }
        // A peer that answers nothing must not grow this without bound. Sixteen
        // is already far more history than the best-sample rule can use.
        if outstandingPings.count >= 16 {
            outstandingPings.removeAll()
            NetLogger.remote(event: "clock_sync", reason: "peer is not answering pings")
        }
        let id = nextPingID
        nextPingID &+= 1
        outstandingPings[id] = MediaClock.nowUs()
        sendControl(.ping(id: id, sentUs: outstandingPings[id]!))
    }

    private func start(mode: Mode,
                       configuration: ScreenCaptureConfiguration) async throws {
        // The peer can hang up between attaching and this. That close was
        // reported to nobody, so a session started now would never hear of it.
        guard media?.isRunning == true else { throw StartFailure.channelClosed }

        // Presentation first. A viewer that starts capturing before it has
        // anywhere to put the frames spends the first second discarding them.
        if mode.presentsLocally {
            let presenter = SampleBufferVideoPresenter()
            presenter.onNeedsKeyframe = { [weak self] reason in
                self?.requestKeyframe(reason)
            }
            self.presenter = presenter

            let receive = VideoReceivePipeline()
            receive.onSample = { [weak self] sample in
                // The decode runs on whatever thread delivered the frame; the
                // presenter is main-actor work. This is the only hop in the
                // path, and it is here rather than inside the pipeline so the
                // pipeline stays testable without an actor.
                Task { @MainActor in
                    self?.presenter?.present(sample)
                    self?.onSample?(sample)
                }
            }
            receive.onKeyframeNeeded = { [weak self] reason in
                Task { @MainActor in self?.requestKeyframe(reason) }
            }
            // A viewer has no capture to learn the picture size from, so it
            // learns it from the decoder. Without this `dimensions` stays nil
            // for the whole session: the window never gets its aspect, and the
            // capture view normalizes pointer coordinates against the window
            // including its letterbox bars instead of against the picture.
            receive.onDimensionsChanged = { [weak self] size in
                Task { @MainActor [weak self] in
                    guard let self, self.mode?.capturesLocally == false else { return }
                    self.dimensions = size
                    self.onChange?()
                }
            }

            self.receivePipeline = receive
        }


        if mode.capturesLocally {
            let source = makeCapture(configuration)
            do {
                try await source.start()
            } catch let error as ScreenCaptureError {
                throw StartFailure.capture(error)
            }
            // Starting took real time and the viewer may have left during it.
            // Nothing else would notice: the close was reported while there was
            // no session to end, so the screen would go on being read with
            // nobody watching.
            guard media?.isRunning == true else {
                source.stop()
                throw StartFailure.channelClosed
            }
            guard let size = source.currentSize else {
                source.stop()
                throw StartFailure.capture(.streamFailed("capture started without a size"))
            }

            let send: VideoSendPipeline
            do {
                send = try VideoSendPipeline(
                    dimensions: size,
                    submit: { [weak self] frame in
                        // A session torn down mid-frame: report the drop
                        // honestly rather than claiming it was queued.
                        guard let self, let media = self.media else {
                            return .droppedStaleVideo(wasKeyframe: false)
                        }
                        return media.submit(frame)
                    })
            } catch {
                source.stop()
                throw StartFailure.encoder(error)
            }

            source.onFrame = { pixelBuffer, captureUs in
                send.encode(pixelBuffer: pixelBuffer, captureUs: captureUs)
            }
            source.onRestarted = { _ in send.latchKeyframe() }
            source.onSizeChanged = { [weak self] size in
                Task { @MainActor in self?.handleCaptureResize(size) }
            }
            source.onFatalError = { [weak self] error in
                Task { @MainActor in
                    NetLogger.remote(event: "error", reason: error.description)
                    self?.stop(.error)
                }
            }

            self.capture = source
            self.sendPipeline = send
            self.dimensions = size

            // Asks the source which display it is reading, and the system where
            // that display is, every time. Both change under a live session.
            self.injector = RemoteInputInjector(
                grant: { [weak self] in self?.grant.grant ?? .none },
                surface: { [weak source] in
                    source?.capturedDisplayID.map(CGDisplayBounds) ?? .null
                },
                post: postEvent)
        }

        self.mode = mode
        self.startedAt = Date()

        // A FRESH ladder for every session. `RemoteGrantState` is deliberately
        // one-way — "a session that has ended stays ended" — and this object is
        // a long-lived singleton, so carrying the old state forward left
        // `ended` true and made `accept()` refuse. The first session after
        // launch worked and every one after it silently had no grant at all:
        // the host granted control, the viewer logged that it had been granted,
        // and the capture view stayed switched off because the ladder had
        // quietly refused to climb.
        grant = RemoteGrantState()
        _ = grant.accept()

        // Same reasoning as the grant ladder: this object is a long-lived
        // singleton, and the next session may be against a different machine.
        // A carried-over offset would subtract one peer's boot time from
        // another peer's timestamps, which is worse than no estimate at all
        // because it produces a plausible number.
        clockSync = RemoteClockSync()
        outstandingPings.removeAll()
        keyframeLimiter = KeyframeRequestLimiter()
        hostState = nil

        armGuard()
        showIndicator()
        appendAudit(RemoteAuditEntry(event: .sessionStarted, peerName: mode.peerName,
                                     viewing: !mode.capturesLocally))

        NetLogger.remote(event: "session_started",
                         reason: "\(describe(mode)) \(dimensions.map { "\($0.width)x\($0.height)" } ?? "?")")
        onChange?()
    }

    /// Sends every inbound frame to the sub-channel that owns it.
    ///
    /// Everything used to go to the video pipeline regardless of channel, which
    /// worked only because nothing else was being sent yet. A control message
    /// arriving as video is not an error anywhere — the decoder simply makes
    /// nothing of it — so this would have failed silently the moment input
    /// existed.
    private func route(_ frame: MediaInboundFrame) {
        switch frame.channel {
        case .video:
            receivePipeline?.accept(frame)

        case .control:
            // The keepalive is an empty control frame — MediaSession sends one
            // every 5 seconds to prove the link is alive, and a still screen
            // sends no video for anything else to prove it with. Handing it to
            // the JSON decoder produced one "undecodable control message" every
            // five seconds for the life of every session.
            guard !frame.payload.isEmpty else { return }

            guard let message = try? MediaControlCodec.decode(frame.payload) else {
                NetLogger.remote(event: "error", reason: "undecodable control message")
                return
            }
            handleControl(message)

        case .input:
            // Host only, and gated twice: the injector re-checks the grant, and
            // a viewer has no injector at all. A peer that sends input to a
            // machine that is itself viewing has misunderstood the session.
            guard mode?.capturesLocally == true, let injector else { return }
            guard let records = RemoteInputCodec.decode(frame.payload) else {
                NetLogger.remote(event: "error", reason: "malformed input payload")
                return
            }
            injector.inject(records)

        case .cursor, .stats:
            break
        }
    }

    /// The control sub-channel. Only the messages that change what the peer may
    /// do are acted on here; the rest are for the interface.
    private func handleControl(_ message: MediaControlMessage) {
        switch message {
        case .controlRequest:
            // The second consent. Never granted here — this only asks. A
            // viewer that already has control has nothing left to ask for.
            guard mode?.capturesLocally == true, grant.grant == .viewing else { return }
            NetLogger.remote(event: "control_requested", reason: mode?.peerName ?? "")
            onControlRequested?()

        case .controlGrant:
            // We are the viewer and the host said yes.
            guard mode?.capturesLocally == false else { return }

            // The result is reported, not discarded. Logging "control_granted"
            // unconditionally said the grant had been taken when the ladder had
            // actually refused it, so the viewer sat there not capturing while
            // its own log insisted it had control.
            let took = grant.grantControl()
            NetLogger.remote(event: took ? "control_granted" : "error",
                             reason: took
                                ? "by the host"
                                : "the host granted control but the ladder refused it "
                                  + "(grant was \(grant.grant))")
            onChange?()

        case .controlRevoke:
            guard mode?.capturesLocally == false else { return }
            _ = grant.revokeControl()
            injector?.releaseEverything()
            NetLogger.remote(event: "control_revoked", reason: "by the host")
            onChange?()

        case .ping(let id, _):
            // Answered with OUR clock, not by echoing theirs. The whole point
            // of the exchange is to learn the difference between the two, so a
            // pong that parroted the ping's timestamp would measure nothing.
            sendControl(.pong(id: id, sentUs: MediaClock.nowUs()))

        case .pong(let id, let theirSendUs):
            guard let ourSendUs = outstandingPings.removeValue(forKey: id) else {
                // An id we never sent, or one already answered. Not fatal, but
                // it would corrupt the estimate, so it is dropped rather than
                // folded in.
                return
            }
            let improved = clockSync.record(pingSentUs: ourSendUs,
                                            pongSentUs: theirSendUs,
                                            pongReceivedUs: MediaClock.nowUs())
            if improved {
                NetLogger.remote(event: "clock_sync", reason: clockSync.summary)
                presenter?.clockSync = clockSync
                onClockSynced?(clockSync)
            }

        case .keyframeRequest(let reason):
            sendPipeline?.latchKeyframe()
            NetLogger.remote(event: "keyframe_request", reason: reason)

        case .hostState(let state):
            guard mode?.capturesLocally == false else { return }
            hostState = state.isNotable ? state : nil
            NetLogger.remote(event: "host_state",
                             reason: "secure_desktop=\(state.secureDesktop) "
                                   + "elevated_focus=\(state.elevatedFocus) locked=\(state.locked)")
            onChange?()

        default:
            break
        }
    }

    /// Asks the host for an IDR. Viewer side.
    ///
    /// This used to latch a keyframe on the viewer's own send pipeline, which a
    /// viewer does not have, so nothing was ever sent and a damaged picture
    /// stayed damaged until the host's next scheduled keyframe.
    private func requestKeyframe(_ reason: String) {
        guard let media, let wait = keyframeLimiter.request(at: Self.uptime()) else { return }
        if wait == 0 {
            sendDueKeyframeRequest(reason)
            return
        }
        Task { @MainActor [weak self, weak media] in
            try? await Task.sleep(nanoseconds: UInt64(wait * 1_000_000_000))
            guard let self, let media, self.isCurrent(media) else { return }
            self.sendDueKeyframeRequest(reason)
        }
    }

    private func sendDueKeyframeRequest(_ reason: String) {
        guard keyframeLimiter.takeDue(at: Self.uptime()) else { return }
        NetLogger.remote(event: "keyframe_request", reason: reason)
        sendControl(.keyframeRequest(reason: reason))
    }

    private static func uptime() -> TimeInterval { ProcessInfo.processInfo.systemUptime }

    /// Sends one control message to the peer. No-op without a channel.
    func sendControl(_ message: MediaControlMessage) {
        guard let media else { return }
        // A control message we cannot encode is a bug here, not a peer problem,
        // and dropping it silently would hide it.
        guard let payload = try? MediaControlCodec.encode(message) else {
            NetLogger.remote(event: "error", reason: "could not encode \(message.type)")
            return
        }
        _ = media.submit(MediaOutboundFrame(channel: .control, payload: payload,
                                            captureUs: 0, keyframe: false))
    }

    /// Sends a burst of input records. Viewer side; silently does nothing
    /// without a control grant, so a race between revoke and a keystroke that is
    /// already in flight cannot deliver it.
    func sendInput(_ records: [RemoteInputRecord]) {
        guard grant.grant == .control, let media else { return }
        let payload = RemoteInputCodec.encode(records)
        guard !payload.isEmpty else { return }
        _ = media.submit(MediaOutboundFrame(channel: .input, payload: payload,
                                            captureUs: 0, keyframe: false))
    }

    // MARK: - Grant

    /// The second consent prompt's result. Viewing is already granted; this arms
    /// the input channel, and nothing else may.
    @discardableResult
    func grantControl() -> Bool {
        guard grant.grantControl() else { return false }

        // Arm the transport's own gate. `MediaFrameReader` drops every input
        // frame until this is set — a deliberate belt-and-braces check on the
        // receiving side, built in WS3 and left unconnected until now, so input
        // was refused at the socket with "input before control_grant" while
        // both apps agreed control had been granted.
        media?.inputArmed = true

        appendAudit(RemoteAuditEntry(event: .controlGranted,
                                     peerName: mode?.peerName ?? "",
                                     viewing: mode?.capturesLocally == false))
        showIndicator()
        onChange?()
        return true
    }

    /// The second consent prompt's Allow, for the session it was asked about.
    ///
    /// A prompt can outlive its session — they end from six directions — and an
    /// Allow meant for one peer must never hand the keyboard to whoever is
    /// connected by the time it is pressed.
    @discardableResult
    func grantControl(forSession id: String) -> Bool {
        guard sessionID == id else {
            NetLogger.remote(event: "control_refused", sessionID: id,
                             reason: "the session it was asked for has ended")
            return false
        }
        guard grantControl() else { return false }
        sendControl(.controlGrant)
        return true
    }

    @discardableResult
    func revokeControl() -> Bool {
        guard grant.revokeControl() else { return false }
        media?.inputArmed = false
        injector?.releaseEverything()
        // Said, not just done. Without it the viewer went on believing it had
        // control: its window kept taking the keyboard and sending keystrokes
        // that were dropped here, with nothing on its side to explain why.
        if mode?.capturesLocally == true { sendControl(.controlRevoke) }
        appendAudit(RemoteAuditEntry(event: .controlRevoked,
                                     peerName: mode?.peerName ?? "",
                                     viewing: mode?.capturesLocally == false))
        showIndicator()
        onChange?()
        return true
    }

    // MARK: - Stop

    /// The single teardown path. Everything that can end a session — the Stop
    /// button, the kill shortcut, a system event, a capture failure, the peer —
    /// arrives here, so the order is the same every time and nothing is left
    /// running because one caller forgot a step.
    func stop(_ reason: RemoteStopReason) {
        guard let mode else {
            // Still starting. Closing the channel is what makes `start` unwind
            // when its wait is over.
            if isStarting { media?.stop() }
            return
        }
        let duration = startedAt.map { Date().timeIntervalSince($0) } ?? 0

        // Capture first, always. A host whose screen is still being read after
        // they pressed Stop is the worst possible ordering bug, so it goes
        // before anything that could throw or block.
        // Before anything else: a session that ends mid-chord must not leave
        // the host holding keys. A Mac with Command stuck behaves as if
        // possessed, and the user's first instinct is to blame their keyboard.
        injector?.releaseEverything()
        injector = nil
        media?.inputArmed = false

        capture?.stop()
        capture = nil
        sendPipeline?.stop()
        sendPipeline = nil

        // Close the channel, do not merely forget it.
        //
        // Dropping the reference left the socket open, so the peer never
        // learned the session was over: their indicator stayed up, their
        // capture kept running, and the registry kept the session id in flight
        // so the next invite was refused as busy. The socket closing is the
        // signal that always arrives — a crashing peer sends nothing else —
        // and remote_end rides alongside it to supply the reason.
        if let media {
            // This session's prompt only. Another peer's invite may be on screen
            // at the same time, and dismissing that one would decline it.
            RemoteConsentPresenter.shared.dismiss(sessionID: media.sessionID, reason: .declined)
            announceEnd?(media.sessionID, media.peerIP, reason)
            media.onFrame = nil
            media.onKeepaliveTick = nil
            media.stop()
        }
        media = nil

        receivePipeline = nil
        presenter?.clear()
        presenter = nil

        guardian.disarm()
        indicator.hide()

        grant.end()
        self.mode = nil
        startedAt = nil
        dimensions = nil
        hostState = nil

        appendAudit(RemoteAuditEntry(event: .sessionEnded,
                                     peerName: mode.peerName,
                                     reason: reason.rawValue,
                                     duration: duration,
                                     viewing: !mode.capturesLocally))
        NetLogger.remote(event: "session_stopped",
                         reason: "\(reason.rawValue) after \(Int(duration))s")

        onEnded?(reason)
        onChange?()
    }

    // MARK: - Private

    private func armGuard() {
        guardian.arm { [weak self] reason in
            Task { @MainActor in self?.stop(reason) }
        }
    }

    /// The indicator is only ever shown by a host. A viewer is not sharing
    /// anything, and a strip claiming otherwise on their own screen would be
    /// alarming and wrong.
    private func showIndicator() {
        guard let mode, mode.capturesLocally else { return }
        indicator.show(
            peerName: mode.peerName,
            grant: grant.grant,
            startedAt: startedAt ?? Date(),
            onRevokeControl: { [weak self] in self?.revokeControl() },
            onStop: { [weak self] in self?.stop(.userStopped) })
    }

    /// A display changing size mid-session. The encoder has to be rebuilt for
    /// the new geometry, and a real peer additionally needs a fresh
    /// `video_config` before the next frame — a viewer laying out against the
    /// old size shows a stretched picture and maps every click wrongly.
    private func handleCaptureResize(_ size: H264VideoDimensions) {
        dimensions = size
        do {
            try sendPipeline?.resize(to: size)
            NetLogger.remote(event: "video_config",
                             reason: "\(size.width)x\(size.height)")
        } catch {
            NetLogger.remote(event: "error", reason: "resize failed: \(error)")
            stop(.error)
        }
        onChange?()
    }

    private func describe(_ mode: Mode) -> String {
        switch mode {
        case .host(_, let ip):     return "host peer=\(ip)"
        case .viewer(_, let ip):   return "viewer peer=\(ip)"
        }
    }
}
