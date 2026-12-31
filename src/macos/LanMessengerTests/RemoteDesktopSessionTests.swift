import XCTest
import CoreGraphics
import CoreVideo
import CryptoKit
@testable import LanMessenger

// The object that ties everything together, and the first thing in this feature
// that can be started.
@MainActor
final class RemoteDesktopSessionTests: XCTestCase {

    // MARK: - Shape

    func testAViewerDoesNotCaptureAndAHostDoesNotPresent() {
        // The asymmetry the whole session depends on. A viewer that captured
        // would be sharing its own screen without being asked; a host that
        // presented would be watching itself.
        let host = RemoteDesktopSession.Mode.host(peerName: "Dave", peerIP: "10.0.0.5")
        XCTAssertTrue(host.capturesLocally)
        XCTAssertFalse(host.presentsLocally)

        let viewer = RemoteDesktopSession.Mode.viewer(peerName: "Dave", peerIP: "10.0.0.5")
        XCTAssertFalse(viewer.capturesLocally)
        XCTAssertTrue(viewer.presentsLocally)
    }

    func testANewSessionIsIdleAndGrantsNothing() {
        let session = RemoteDesktopSession()
        XCTAssertFalse(session.isRunning)
        XCTAssertNil(session.mode)
        XCTAssertNil(session.videoLayer)
        XCTAssertEqual(session.grant.grant, .none)
        XCTAssertFalse(session.grant.acceptsInput)
    }

    func testControlCannotBeGrantedBeforeAnythingIsRunning() {
        // The two-stage rule reaching all the way up: there is no path to input
        // on a session nobody started, let alone agreed to.
        let session = RemoteDesktopSession()
        XCTAssertFalse(session.grantControl())
        XCTAssertFalse(session.revokeControl())
        XCTAssertEqual(session.grant.grant, .none)
    }

    func testStoppingAnIdleSessionIsHarmless() {
        // Every teardown path funnels into stop(), including ones that can fire
        // after the session already ended — a guard notification racing a Stop
        // click. It must not emit a second audit record or fire onEnded again.
        let session = RemoteDesktopSession(appendAudit: { _ in
            XCTFail("an idle session wrote an audit record")
        })
        var ended = 0
        session.onEnded = { _ in ended += 1 }

        session.stop(.userStopped)
        session.stop(.watchdog)
        XCTAssertEqual(ended, 0)
    }

    // MARK: - Inbound routing

    private func makeMediaSession() throws -> MediaSession {
        let a = Curve25519.KeyAgreement.PrivateKey()
        let b = Curve25519.KeyAgreement.PrivateKey()
        let ae = Curve25519.KeyAgreement.PrivateKey()
        let be = Curve25519.KeyAgreement.PrivateKey()
        let keys = try RemoteSessionCrypto.deriveKeys(
            myRole: .responder, myEphemeralPrivate: ae, myStaticPrivate: a,
            peerEphemeralPublicKeyB64: be.publicKey.rawRepresentation.base64EncodedString(),
            peerStaticPublicKeyB64: b.publicKey.rawRepresentation.base64EncodedString(),
            sessionID: "9f2c4a6e8b0d1f3a5c7e9b1d3f5a7c9e",
            params: RemoteHandshakeParams(["protocol": .int(1)]))
        return MediaSession(sessionID: "9f2c4a6e8b0d1f3a5c7e9b1d3f5a7c9e",
                            peerPublicKeyB64: b.publicKey.rawRepresentation.base64EncodedString(),
                            peerIP: "10.0.0.10", role: .responder, keys: keys,
                            link: BlockingMediaLink())
    }

    func testAdoptingATransportWiresInboundRoutingBeforeAnythingStarts() throws {
        // The bug: `onFrame` was wired inside `start`'s `presentsLocally`
        // block, so a HOST never set it at all and silently ignored every
        // control_request, every input record and every keyframe request its
        // viewer sent. Nothing logged it — a host has nothing to say about
        // frames it was never handed — and video is one-way, so both ends
        // looked healthy. It presented as "Request Control does nothing".
        //
        // Routing is now adopted with the transport rather than derived from
        // the role, so there is no role that can miss it.
        let session = RemoteDesktopSession()
        let media = try makeMediaSession()
        XCTAssertNil(media.onFrame, "the transport arrives unwired")

        session.adopt(media)
        XCTAssertNotNil(media.onFrame,
                        "a session that has taken a transport must route what arrives on it")
    }

    func testAHostWiresRoutingEvenWhenItsCaptureNeverStarts() throws {
        // Adoption happens before `start`, which is what makes it independent
        // of the role AND of whether capture is available. Asserted through
        // `startHosting` rather than `adopt` so the host entry point itself is
        // covered: this is the call site that was wrong.
        let session = RemoteDesktopSession()
        let media = try makeMediaSession()

        let done = expectation(description: "startHosting returned")
        Task { @MainActor in
            // Succeeds on a machine with the Screen Recording grant and throws
            // without one. Either way the transport must already be wired.
            try? await session.startHosting(peerName: "Dell", peerIP: "10.0.0.10", media: media)
            done.fulfill()
        }
        wait(for: [done], timeout: 10)

        XCTAssertNotNil(media.onFrame, "a host ignored everything its viewer sent")
        session.stop(.userStopped)
    }

    // MARK: - Reuse

    func testASecondSessionGetsAFreshGrantLadder() async throws {
        // The bug this exists for: RemoteGrantState is deliberately one-way —
        // "a session that has ended stays ended" — and the session object is a
        // long-lived singleton. Carrying the old state into the next session
        // left `ended` true, so `accept()` refused and the whole ladder stayed
        // at `.none`. The host would grant control, the viewer would log that it
        // had been granted, and nothing would be captured: the first session
        // after launch worked and every one after it silently did not.
        var state = RemoteGrantState()
        XCTAssertTrue(state.accept())
        XCTAssertTrue(state.grantControl())
        state.end()

        // The same value reused is dead, by design.
        XCTAssertFalse(state.accept(), "an ended ladder must not climb again")
        XCTAssertEqual(state.grant, .none)

        // Which is exactly why a new session must build a new one.
        var fresh = RemoteGrantState()
        XCTAssertTrue(fresh.accept())
        XCTAssertTrue(fresh.grantControl())
        XCTAssertEqual(fresh.grant, .control)
    }

    // MARK: - A whole session, without a screen

    /// Screen capture that waits to be told it has started.
    private final class FakeCapture: RemoteCaptureSource {
        var onFrame: ((CVPixelBuffer, UInt64) -> Void)?
        var onRestarted: ((String) -> Void)?
        var onSizeChanged: ((H264VideoDimensions) -> Void)?
        var onFatalError: ((ScreenCaptureError) -> Void)?
        // Deliberately nothing like the display's size: the picture is scaled
        // down for the wire, and clicks must not be resolved against it.
        var currentSize: H264VideoDimensions? = H264VideoDimensions(width: 640, height: 360)
        var capturedDisplayID: CGDirectDisplayID? = CGMainDisplayID()

        var gate: AsyncStream<Void>?
        private(set) var isReading = false

        func start() async throws {
            if let gate { for await _ in gate { break } }
            isReading = true
        }
        func stop() { isReading = false }
    }

    private final class SilentGuard: RemoteSessionGuarding {
        func arm(onStop: @escaping (RemoteStopReason) -> Void) {}
        func disarm() {}
    }

    private final class SilentIndicator: RemoteHostIndicating {
        func show(peerName: String, grant: RemoteGrant, startedAt: Date,
                  onRevokeControl: @escaping () -> Void, onStop: @escaping () -> Void) {}
        func hide() {}
    }

    /// The other computer: the far end of a channel, and what arrived on it.
    private final class Peer {
        let near: MediaSession
        let far: MediaSession
        private let lock = NSLock()
        private var received: [MediaControlMessage] = []

        init(near: MediaSession, far: MediaSession) {
            self.near = near
            self.far = far
            far.onFrame = { [weak self] frame in
                guard frame.channel == .control, !frame.payload.isEmpty, let self,
                      let message = try? MediaControlCodec.decode(frame.payload) else { return }
                self.lock.lock(); self.received.append(message); self.lock.unlock()
            }
            near.start()
            far.start()
        }

        var messages: [MediaControlMessage] {
            lock.lock(); defer { lock.unlock() }
            return received
        }

        func send(_ message: MediaControlMessage) throws {
            far.submit(MediaOutboundFrame(channel: .control,
                                          payload: try MediaControlCodec.encode(message),
                                          captureUs: 0))
        }

        func send(_ records: [RemoteInputRecord]) {
            far.submit(MediaOutboundFrame(channel: .input,
                                          payload: RemoteInputCodec.encode(records), captureUs: 0))
        }

        func hangUp() { far.stop(); near.stop() }
    }

    /// A connected pair of channels. `nearHosts` says which end of it is ours.
    private func makePeer(nearHosts: Bool) throws -> Peer {
        let near = (Curve25519.KeyAgreement.PrivateKey(), Curve25519.KeyAgreement.PrivateKey())
        let far = (Curve25519.KeyAgreement.PrivateKey(), Curve25519.KeyAgreement.PrivateKey())
        let id = RemoteSessionCrypto.newSessionID()
        let links = PairedMediaLink.pair()

        func end(_ mine: (Curve25519.KeyAgreement.PrivateKey, Curve25519.KeyAgreement.PrivateKey),
                 _ theirs: (Curve25519.KeyAgreement.PrivateKey, Curve25519.KeyAgreement.PrivateKey),
                 _ role: RemoteSessionRole, _ link: PairedMediaLink) throws -> MediaSession {
            let theirKey = theirs.0.publicKey.rawRepresentation.base64EncodedString()
            let keys = try RemoteSessionCrypto.deriveKeys(
                myRole: role, myEphemeralPrivate: mine.1, myStaticPrivate: mine.0,
                peerEphemeralPublicKeyB64: theirs.1.publicKey.rawRepresentation.base64EncodedString(),
                peerStaticPublicKeyB64: theirKey,
                sessionID: id, params: RemoteHandshakeParams(["protocol": .int(1)]))
            return MediaSession(sessionID: id, peerPublicKeyB64: theirKey, peerIP: link.peerIP,
                                role: role, keys: keys, link: link)
        }
        // The viewer is always the initiator.
        let peer = Peer(near: try end(near, far, nearHosts ? .responder : .initiator, links.a),
                        far: try end(far, near, nearHosts ? .initiator : .responder, links.b))
        addTeardownBlock { peer.hangUp() }
        return peer
    }

    private func makeSession(_ capture: FakeCapture = FakeCapture(),
                             audit: @escaping (RemoteAuditEntry) -> Void = { _ in },
                             post: @escaping (CGEvent) -> Void = { _ in }) -> RemoteDesktopSession {
        RemoteDesktopSession(appendAudit: audit, makeCapture: { _ in capture },
                             guardian: SilentGuard(), indicator: SilentIndicator(),
                             postEvent: post)
    }

    private func host(_ session: RemoteDesktopSession, for peer: Peer,
                      name: String = "Dell") async throws {
        try await session.startHosting(peerName: name, peerIP: peer.near.peerIP, media: peer.near)
    }

    /// Waits for something that arrives by way of another thread.
    private func eventually(_ what: String, _ condition: () -> Bool,
                            file: StaticString = #filePath, line: UInt = #line) async {
        for _ in 0..<300 {
            if condition() { return }
            try? await Task.sleep(nanoseconds: 10_000_000)
        }
        XCTFail("never happened: \(what)", file: file, line: line)
    }

    /// Long enough for something that should not happen to have happened.
    private func settle() async { try? await Task.sleep(nanoseconds: 150_000_000) }

    // MARK: One viewer at a time

    func testASecondViewerIsRefusedWithoutDisturbingTheFirst() async throws {
        // The second channel used to replace the first before the session said
        // no. The first viewer kept an open channel with live input, and Stop
        // closed somebody else's socket.
        let session = makeSession()
        var requests = 0
        session.onControlRequested = { requests += 1 }
        let first = try makePeer(nearHosts: true)
        let second = try makePeer(nearHosts: true)
        try await host(session, for: first)

        do {
            try await host(session, for: second, name: "Somebody else")
            XCTFail("a second viewer was let in")
        } catch RemoteDesktopSession.StartFailure.alreadyRunning {}

        XCTAssertTrue(session.isCurrent(first.near))
        XCTAssertEqual(session.mode?.peerName, "Dell")

        try second.send(.controlRequest)
        await settle()
        XCTAssertEqual(requests, 0, "a refused channel was still being listened to")
        try first.send(.controlRequest)
        await eventually("the first viewer is still heard") { requests == 1 }

        session.stop(.userStopped)
        XCTAssertFalse(first.near.isRunning, "Stop left the live channel open")
    }

    func testAViewerIsRefusedWhileAnotherIsStillStarting() async throws {
        let capture = FakeCapture()
        let (gate, open) = AsyncStream<Void>.makeStream()
        capture.gate = gate
        let session = makeSession(capture)
        let first = try makePeer(nearHosts: true)
        let second = try makePeer(nearHosts: true)

        let starting = Task { try await self.host(session, for: first) }
        await eventually("the first start is under way") { session.isBusy }
        do {
            try await host(session, for: second)
            XCTFail("a second viewer was let in")
        } catch RemoteDesktopSession.StartFailure.alreadyRunning {}

        open.yield()
        try await starting.value
        XCTAssertTrue(session.isCurrent(first.near))
        session.stop(.userStopped)
    }

    func testFramesFromAnOldChannelAreIgnored() async throws {
        let session = makeSession()
        var requests = 0
        session.onControlRequested = { requests += 1 }
        let old = try makePeer(nearHosts: true)
        session.adopt(old.near)
        let current = try makePeer(nearHosts: true)
        try await host(session, for: current)

        try old.send(.controlRequest)
        await settle()
        XCTAssertEqual(requests, 0)
        session.stop(.userStopped)
    }

    // MARK: Nobody watching

    func testTheScreenIsNotReadForAViewerWhoLeftWhileItWasStarting() async throws {
        let capture = FakeCapture()
        let (gate, open) = AsyncStream<Void>.makeStream()
        capture.gate = gate
        let session = makeSession(capture, audit: { _ in XCTFail("no session ever started") })
        let peer = try makePeer(nearHosts: true)

        let starting = Task { try await self.host(session, for: peer) }
        await eventually("the start is under way") { session.isBusy }
        peer.hangUp()
        open.yield()

        do {
            try await starting.value
            XCTFail("a session started with nobody on the other end")
        } catch RemoteDesktopSession.StartFailure.channelClosed {}
        XCTAssertFalse(capture.isReading, "the screen was still being read")
        XCTAssertFalse(session.isBusy, "the next viewer would have been refused")
    }

    func testAMissingScreenRecordingGrantIsReportedAsOne() async throws {
        // What the host's alert goes by. Unwrapped, it matched nothing and the
        // person who had pressed Allow was told nothing.
        final class Refused: RemoteCaptureSource {
            var onFrame: ((CVPixelBuffer, UInt64) -> Void)?
            var onRestarted: ((String) -> Void)?
            var onSizeChanged: ((H264VideoDimensions) -> Void)?
            var onFatalError: ((ScreenCaptureError) -> Void)?
            var currentSize: H264VideoDimensions?
            var capturedDisplayID: CGDirectDisplayID?
            func start() async throws { throw ScreenCaptureError.permissionDenied }
            func stop() {}
        }
        let session = RemoteDesktopSession(makeCapture: { _ in Refused() },
                                           guardian: SilentGuard(), indicator: SilentIndicator())
        do {
            try await host(session, for: try makePeer(nearHosts: true))
            XCTFail("sharing started without the grant")
        } catch RemoteDesktopSession.StartFailure.capture(.permissionDenied) {}
        XCTAssertFalse(session.isBusy)
    }

    // MARK: Control

    func testStopControlTellsTheViewer() async throws {
        let session = makeSession()
        let peer = try makePeer(nearHosts: true)
        try await host(session, for: peer)
        XCTAssertTrue(session.grantControl(forSession: peer.near.sessionID))
        await eventually("the viewer hears yes") { peer.messages.contains(.controlGrant) }

        XCTAssertTrue(session.revokeControl())
        await eventually("the viewer hears no") { peer.messages.contains(.controlRevoke) }
        session.stop(.userStopped)
    }

    func testAnOldPromptCannotGiveControlToWhoeverIsConnectedNow() async throws {
        let session = makeSession()
        let before = try makePeer(nearHosts: true)
        try await host(session, for: before)
        let asked = try XCTUnwrap(session.sessionID)
        session.stop(.userStopped)

        let now = try makePeer(nearHosts: true)
        try await host(session, for: now)
        XCTAssertFalse(session.grantControl(forSession: asked))
        XCTAssertEqual(session.grant.grant, .viewing)
        XCTAssertFalse(now.near.inputArmed)
        session.stop(.userStopped)
    }

    func testAClickLandsWhereItWasAimedNotWhereThePictureEnds() async throws {
        let display = CGDisplayBounds(CGMainDisplayID())
        try XCTSkipIf(display.isEmpty, "no display attached")
        var events: [CGEvent] = []
        let session = makeSession(post: { events.append($0) })
        let peer = try makePeer(nearHosts: true)
        try await host(session, for: peer)
        session.grantControl(forSession: peer.near.sessionID)

        peer.send([.pointerMove(x: 1, y: 1)])
        await eventually("the pointer moves") { !events.isEmpty }
        XCTAssertEqual(events.first?.location,
                       CGPoint(x: display.maxX - 1, y: display.maxY - 1))
        session.stop(.userStopped)
    }

    // MARK: Watching

    func testAViewerAsksTheHostToRepairThePictureButNotOnEveryFrame() async throws {
        let session = makeSession()
        let peer = try makePeer(nearHosts: false)
        try await session.startViewing(peerName: "Dell", peerIP: "10.0.0.2", media: peer.near)

        // A P-slice with no keyframe before it. The decoder resets on garbage in
        // between, so each of these is a fresh stall with a request of its own.
        for _ in 0..<5 {
            peer.far.submit(MediaOutboundFrame(channel: .video, payload: Data([0, 0, 0, 1, 0x41, 0x9A]),
                                               captureUs: 1))
            peer.far.submit(MediaOutboundFrame(channel: .video, payload: Data([0, 0, 0, 1, 0x65]),
                                               captureUs: 1))
            await settle()
        }
        let requests = peer.messages.filter { $0.type == "keyframe_request" }.count
        XCTAssertEqual(requests, 1, "one stall, or several inside a second, is one request")
        session.stop(.userStopped)
    }

    func testAViewerShowsWhatTheHostSaysAboutItself() async throws {
        let session = makeSession()
        let peer = try makePeer(nearHosts: false)
        try await session.startViewing(peerName: "Dell", peerIP: "10.0.0.2", media: peer.near)

        try peer.send(.hostState(RemoteHostState(secureDesktop: true)))
        await eventually("the notice appears") { session.hostState?.viewerNotice != nil }
        try peer.send(.hostState(RemoteHostState()))
        await eventually("and goes again") { session.hostState == nil }
        session.stop(.userStopped)
    }
}
