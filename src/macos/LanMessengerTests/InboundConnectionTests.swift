import XCTest
@testable import LanMessenger

// What open connections can cost. Each inbound connection used to block a thread
// of the shared pool for up to thirty seconds, so about seventy silent ones
// stopped every send, and four bytes announcing a 50 MiB frame allocated all of
// it. The limits themselves are mirrored in InboundConnectionTests.cs.
final class InboundConnectionTests: XCTestCase {

    // MARK: - The gate

    private final class HungUp { var names: [String] = [] }

    private func admit(_ gate: InboundConnectionGate, _ name: String, from address: String,
                       _ log: HungUp) -> InboundConnectionGate.Slot? {
        gate.admit(address: address) { log.names.append(name) }
    }

    func testAnAddressAtItsLimitLosesItsOwnQuietestConnection() throws {
        let gate = InboundConnectionGate(maxTotal: 10, maxPerAddress: 2, maxClosing: 5)
        let log = HungUp()
        let first = try XCTUnwrap(admit(gate, "a1", from: "a", log))
        _ = admit(gate, "b1", from: "b", log)
        _ = admit(gate, "a2", from: "a", log)
        gate.frameArrived(on: first)   // a2 is now the one quiet for longest

        XCTAssertNotNil(admit(gate, "a3", from: "a", log), "the new connection is let in")
        XCTAssertEqual(log.names, ["a2"])
        XCTAssertEqual(gate.openCount, 3)
    }

    /// Otherwise one host could push out everybody else.
    func testAFullGateHangsUpOnWhoeverHoldsTheMost() {
        let gate = InboundConnectionGate(maxTotal: 4, maxPerAddress: 4, maxClosing: 5)
        let log = HungUp()
        _ = admit(gate, "friend", from: "b", log)   // the quietest of all
        for i in 1...3 { _ = admit(gate, "a\(i)", from: "a", log) }

        XCTAssertNotNil(admit(gate, "new", from: "c", log))
        XCTAssertEqual(log.names, ["a1"])
    }

    /// The descriptor may be closed, reused or a media session's by then.
    func testAReleasedConnectionIsNeverHungUp() throws {
        let gate = InboundConnectionGate(maxTotal: 1, maxPerAddress: 1, maxClosing: 5)
        let log = HungUp()
        let media = try XCTUnwrap(admit(gate, "media", from: "a", log))
        XCTAssertTrue(gate.release(media))
        let second = try XCTUnwrap(admit(gate, "second", from: "a", log))
        XCTAssertEqual(log.names, [])

        XCTAssertNotNil(admit(gate, "third", from: "a", log))
        XCTAssertEqual(log.names, ["second"])
        XCTAssertFalse(gate.release(second), "it has already been hung up")
    }

    func testAConnectionIsRefusedOnlyWhenHungUpOnesDoNotClose() throws {
        let gate = InboundConnectionGate(maxTotal: 1, maxPerAddress: 1, maxClosing: 1)
        let log = HungUp()
        let first = try XCTUnwrap(admit(gate, "1", from: "a", log))
        XCTAssertNotNil(admit(gate, "2", from: "a", log))
        XCTAssertNil(admit(gate, "3", from: "a", log))
        XCTAssertEqual(log.names, ["1"], "a refusal must not hang up anybody")
        gate.release(first)
        XCTAssertNotNil(admit(gate, "4", from: "a", log))
    }

    func testOnlyAFewLargeFramesAtOnce() throws {
        let gate = InboundConnectionGate()
        let log = HungUp()
        let a = try (0..<3).map { try XCTUnwrap(admit(gate, "a\($0)", from: "a", log)) }
        let others = try ["b", "c", "d"].map { try XCTUnwrap(admit(gate, $0, from: $0, log)) }
        XCTAssertTrue(gate.beginLargeFrame(on: a[0]))
        XCTAssertTrue(gate.beginLargeFrame(on: a[1]))
        XCTAssertFalse(gate.beginLargeFrame(on: a[2]), "two for one address")
        XCTAssertTrue(gate.beginLargeFrame(on: others[0]))
        XCTAssertTrue(gate.beginLargeFrame(on: others[1]))
        XCTAssertFalse(gate.beginLargeFrame(on: others[2]), "four in all")
        gate.endLargeFrame(on: a[0])
        XCTAssertTrue(gate.beginLargeFrame(on: others[2]))
    }

    /// The largest frame there is, at a slow 64 KiB a second.
    func testASlowLinkHasTimeForTheLargestFrame() {
        XCTAssertGreaterThan(InboundConnectionGate.timeAllowed(forFrameOf: FrameCodec.maxFrameSize), 800)
        XCTAssertLessThan(InboundConnectionGate.timeAllowed(forFrameOf: 100), 65)
    }

    // MARK: - Reading a frame

    func testAnAnnouncedLengthIsNotAllocatedUntilItArrives() {
        var asked: [Int] = []
        let body = FrameCodec.readBody(length: FrameCodec.maxFrameSize) { target in
            asked.append(target.count)
            return asked.count == 1 ? 10 : 0   // ten bytes, then the sender goes
        }
        XCTAssertNil(body)
        XCTAssertLessThanOrEqual(asked.max() ?? 0, 256 * 1024)
    }

    func testAFrameArrivingInPiecesIsWhole() throws {
        let sent = Data((0..<700_000).map { UInt8(truncatingIfNeeded: $0 &* 31) })
        var offset = 0
        let body = FrameCodec.readBody(length: sent.count) { target in
            let n = min(target.count, 9_001, sent.count - offset)
            sent.copyBytes(to: target, from: offset..<(offset + n))
            offset += n
            return n
        }
        XCTAssertEqual(body, sent)
        XCTAssertEqual(offset, sent.count, "it must not read into the next frame")
    }

    // MARK: - Over real sockets

    @MainActor
    private final class Receiver: NetworkCoordinatorDelegate {
        var onPacket: ((ValidatedPacket) -> Void)?
        func coordinator(_ c: NetworkCoordinator, didReceivePacket packet: ValidatedPacket) { onPacket?(packet) }
        func coordinator(_ c: NetworkCoordinator, didDiscoverPeer packet: DiscoveryPacket, fromIP: String) {}
    }

    private let peerKey = Data(repeating: 4, count: 32).base64EncodedString()

    private func typingFrame() throws -> Data {
        try FrameCodec.encodeDict(["type": "typing", "active": true, "sender": "Bob",
                                   "sender_public_key_b64": peerKey, "port": 54232])
    }

    private func frame(_ json: String) -> Data {
        let body = Data(json.utf8)
        return withUnsafeBytes(of: UInt32(body.count).bigEndian) { Data($0) } + body
    }

    private func write(_ data: Data, to fd: Int32) {
        XCTAssertEqual(data.withUnsafeBytes { Darwin.send(fd, $0.baseAddress, data.count, 0) }, data.count)
    }

    private func socketPair() throws -> (ours: Int32, theirs: Int32) {
        var fds: [Int32] = [-1, -1]
        XCTAssertEqual(Darwin.socketpair(AF_UNIX, SOCK_STREAM, 0, &fds), 0)
        return (fds[0], fds[1])
    }

    @MainActor
    func testAnInfiniteNumberDoesNotEndTheConnectionOrTheApp() async throws {
        let coordinator = NetworkCoordinator(tcpPort: 0, ownPublicKey: { "mine" })
        let receiver = Receiver()
        coordinator.delegate = receiver
        let arrived = expectation(description: "the packet after it")
        receiver.onPacket = { if case .typing = $0 { arrived.fulfill() } }

        let pair = try socketPair()
        defer { close(pair.ours) }
        coordinator.handleInbound(socket: pair.theirs, fromIP: "10.0.0.2")
        write(frame(#"{"type":"typing","active":true,"x":-1e999}"#), to: pair.ours)
        write(try typingFrame(), to: pair.ours)
        await fulfillment(of: [arrived], timeout: 5)
    }

    /// Sends run on this queue. With seventy silent connections open nothing on
    /// it ran at all.
    func testSilentConnectionsDoNotStopTheSharedQueue() throws {
        let coordinator = NetworkCoordinator(tcpPort: 0, ownPublicKey: { "mine" })
        var ours: [Int32] = []
        defer { ours.forEach { close($0) } }
        for i in 0..<80 {
            let pair = try socketPair()
            ours.append(pair.ours)
            coordinator.handleInbound(socket: pair.theirs, fromIP: "10.0.0.\(i % 4)")
        }
        // Long enough for every read to have started and blocked.
        Thread.sleep(forTimeInterval: 0.5)
        let ran = expectation(description: "work on the shared queue")
        DispatchQueue.global(qos: .utility).async { ran.fulfill() }
        wait(for: [ran], timeout: 3)
    }

    /// The port may be held for a moment by a copy that is still quitting. One
    /// failure used to leave the Mac looking online and unreachable until restart.
    @MainActor
    func testTheListenerComesUpOnceThePortIsFree() async throws {
        let (holder, port) = try loopbackListener()
        let coordinator = NetworkCoordinator(
            tcpPort: port, listenAddress: inet_addr("127.0.0.1"), ownPublicKey: { "mine" })
        let receiver = Receiver()
        coordinator.delegate = receiver
        let arrived = expectation(description: "a packet over the retried listener")
        receiver.onPacket = { if case .typing = $0 { arrived.fulfill() } }

        coordinator.startTCPListener()
        defer { coordinator.stopTCPListener() }
        close(holder)

        let message = try typingFrame()
        let sender = Task.detached { () -> Int32 in
            for _ in 0..<50 {
                let fd = Self.connect(to: port)
                if fd >= 0 { return fd }
                try? await Task.sleep(nanoseconds: 100_000_000)
            }
            return -1
        }
        let fd = await sender.value
        XCTAssertGreaterThanOrEqual(fd, 0, "nothing is listening")
        guard fd >= 0 else { return }
        defer { close(fd) }
        write(message, to: fd)
        await fulfillment(of: [arrived], timeout: 5)
    }

    func testTheRetryBacksOffAndStaysBounded() {
        XCTAssertEqual((1...8).map(NetworkCoordinator.listenerRetryDelay), [0.5, 1, 2, 4, 8, 15, 15, 15])
        XCTAssertEqual(NetworkCoordinator.listenerRetryDelay(attempt: 100_000), 15)
    }

    // Loopback only: listening anywhere else can put up a firewall question.
    private static func loopbackAddress(_ port: UInt16) -> sockaddr_in {
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        addr.sin_addr.s_addr = inet_addr("127.0.0.1")
        return addr
    }

    private func loopbackListener() throws -> (fd: Int32, port: UInt16) {
        let fd = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP)
        var addr = Self.loopbackAddress(0)
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let ok = withUnsafeMutablePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, length) == 0 && Darwin.listen(fd, 1) == 0 && getsockname(fd, $0, &length) == 0
            }
        }
        XCTAssertTrue(ok, "could not hold a loopback port")
        return (fd, UInt16(bigEndian: addr.sin_port))
    }

    private static func connect(to port: UInt16) -> Int32 {
        let fd = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP)
        var addr = loopbackAddress(port)
        let result = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if result != 0 { close(fd); return -1 }
        return fd
    }
}
