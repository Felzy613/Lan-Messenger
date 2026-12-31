import XCTest
@testable import LanMessenger

final class RemoteChannelConnectorTests: XCTestCase {

    /// A listener on loopback. `backlog` 0 with nobody accepting leaves later
    /// connections unanswered, which is what a machine that has gone looks like.
    private func listen(backlog: Int32 = 4) throws -> (fd: Int32, port: UInt16) {
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        XCTAssertGreaterThanOrEqual(fd, 0)
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_addr.s_addr = inet_addr("127.0.0.1")
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let bound = withUnsafeMutablePointer(to: &address) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, length) == 0 && Darwin.listen(fd, backlog) == 0
                    && getsockname(fd, $0, &length) == 0
            }
        }
        XCTAssertTrue(bound)
        return (fd, UInt16(bigEndian: address.sin_port))
    }

    func testItDeliversTheFrameAndHandsBackABlockingSocket() throws {
        let server = try listen()
        defer { close(server.fd) }
        let frame = Data("attach".utf8)
        let fd = RemoteChannelConnector.connect(ip: "127.0.0.1", port: server.port,
                                                frame: frame, timeout: 3)
        XCTAssertGreaterThanOrEqual(fd, 0)
        defer { close(fd) }
        // The media link reads with plain blocking calls, and would take
        // "nothing yet" for a broken connection.
        XCTAssertEqual(fcntl(fd, F_GETFL) & O_NONBLOCK, 0)

        let accepted = accept(server.fd, nil, nil)
        defer { close(accepted) }
        var bytes = [UInt8](repeating: 0, count: 16)
        XCTAssertEqual(recv(accepted, &bytes, bytes.count, 0), frame.count)
        XCTAssertEqual(Data(bytes.prefix(frame.count)), frame)
    }

    func testARefusedConnectionFailsAtOnce() throws {
        let server = try listen()
        close(server.fd)
        XCTAssertEqual(RemoteChannelConnector.connect(ip: "127.0.0.1", port: server.port,
                                                      frame: Data([1]), timeout: 3), -1)
        XCTAssertEqual(RemoteChannelConnector.connect(ip: "not an address", port: 1,
                                                      frame: Data([1]), timeout: 3), -1)
    }

    func testAPeerThatNeverAnswersIsGivenUpOn() throws {
        // Fills the listener's queue so the next connection gets no answer at
        // all. A blocking connect sat here for over a minute.
        let server = try listen(backlog: 1)
        defer { close(server.fd) }
        var waiting: [Int32] = []
        defer { waiting.forEach { close($0) } }

        let started = Date()
        for _ in 0..<64 {
            let fd = RemoteChannelConnector.connect(ip: "127.0.0.1", port: server.port,
                                                    frame: Data(), timeout: 0.4)
            guard fd >= 0 else {
                XCTAssertLessThan(Date().timeIntervalSince(started), 5)
                return
            }
            waiting.append(fd)
        }
        throw XCTSkip("this system accepted every connection")
    }

    @MainActor
    func testAttachDoesNotHoldUpTheMainActor() async throws {
        let server = try listen()
        defer { close(server.fd) }
        var answered = false
        let done = expectation(description: "answered")
        RemoteChannelConnector.attach(ip: "127.0.0.1", port: server.port, frame: Data([1])) { fd in
            answered = true
            if fd >= 0 { close(fd) }
            done.fulfill()
        }
        XCTAssertFalse(answered, "it connected before returning")
        await fulfillment(of: [done], timeout: 5)
    }

    func testTheTimeoutFitsInsideTheHostsAcceptWindow() {
        XCTAssertLessThan(RemoteChannelConnector.timeout, 10)
    }
}
