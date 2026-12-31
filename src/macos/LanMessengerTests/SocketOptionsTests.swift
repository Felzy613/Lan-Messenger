import XCTest
@testable import LanMessenger

// A write to a peer that has gone away raises SIGPIPE on Darwin, and nothing in
// the app handled it: a contact quitting mid-transfer ended the process. A test
// here that regresses therefore does not fail, it takes the test run down.
final class SocketOptionsTests: XCTestCase {

    private func isGuarded(_ fd: Int32) -> Bool {
        var value: Int32 = 0
        var length = socklen_t(MemoryLayout<Int32>.size)
        return getsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &value, &length) == 0 && value != 0
    }

    func testSendingToAPeerThatHasGoneIsAnErrorNotASignal() {
        var pair: [Int32] = [0, 0]
        XCTAssertEqual(socketpair(AF_UNIX, SOCK_STREAM, 0, &pair), 0)
        SocketOptions.suppressSigpipe(pair[0])
        close(pair[1])
        XCTAssertEqual(send(pair[0], "x", 1, 0), -1)
        XCTAssertEqual(errno, EPIPE)
        close(pair[0])
    }

    func testAMediaAttachToAPeerThatDisconnectsFails() {
        let peer = TestTCPPeer(.resetAfter(1000))
        defer { peer.stop() }
        // Far more than the socket buffers hold, so the write is still going
        // when the peer disappears.
        let frame = Data(count: 32 * 1024 * 1024)
        XCTAssertEqual(RemoteChannelConnector.connect(
            ip: "127.0.0.1", port: UInt16(peer.port), frame: frame, timeout: 5), -1)
    }

    func testAcceptedConnectionsInheritItFromTheListener() throws {
        let listener = try XCTUnwrap(NetworkCoordinator.createListenerSocket(port: 0))
        defer { close(listener) }
        let client = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP)
        defer { close(client) }
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = UInt16(TestTCPPeer.port(of: listener)).bigEndian
        addr.sin_addr.s_addr = inet_addr("127.0.0.1")
        let connected = withUnsafePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                connect(client, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        XCTAssertEqual(connected, 0)
        let accepted = accept(listener, nil, nil)
        XCTAssertGreaterThanOrEqual(accepted, 0)
        defer { close(accepted) }
        XCTAssertTrue(isGuarded(accepted))
    }

    func testAMediaLinkGuardsTheSocketItAdopts() {
        var pair: [Int32] = [0, 0]
        XCTAssertEqual(socketpair(AF_UNIX, SOCK_STREAM, 0, &pair), 0)
        let link = SocketMediaLink(adopting: pair[0], peerIP: "10.0.0.9")
        XCTAssertTrue(isGuarded(pair[0]))
        link.shutdownAndClose()
        close(pair[1])
    }
}
