import Foundation
@testable import LanMessenger

/// The far end of a one-shot TCP connection, on loopback: what a peer's
/// listener looks like to the code that sends to it.
final class TestTCPPeer {

    enum Behaviour {
        /// Read to the end of the stream, then close, as both apps do.
        case readEverything
        /// Read this many bytes, then vanish the way a killed process does.
        case resetAfter(Int)
    }

    let port: Int
    private let listener: Int32
    private let lock = NSLock()
    private var behaviours: [Behaviour]
    private var received: [Data] = []

    /// One behaviour per connection; the last one repeats.
    init(_ behaviours: Behaviour...) {
        self.behaviours = behaviours
        listener = NetworkCoordinator.createListenerSocket(port: 0)!
        port = Self.port(of: listener)
        Thread.detachNewThread { [self] in
            while true {
                let fd = accept(listener, nil, nil)
                guard fd >= 0 else { return }
                serve(fd)
            }
        }
    }

    func stop() { Darwin.shutdown(listener, SHUT_RDWR); Darwin.close(listener) }

    static func port(of fd: Int32) -> Int {
        var addr = sockaddr_in()
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        withUnsafeMutablePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) { _ = getsockname(fd, $0, &length) }
        }
        return Int(UInt16(bigEndian: addr.sin_port))
    }

    private func serve(_ fd: Int32) {
        lock.lock()
        let behaviour = behaviours.count > 1 ? behaviours.removeFirst() : behaviours[0]
        let index = received.count
        received.append(Data())
        lock.unlock()

        var limit = Int.max
        if case .resetAfter(let bytes) = behaviour { limit = bytes }
        var buffer = [UInt8](repeating: 0, count: 64 * 1024)
        var total = 0
        while total < limit {
            let n = recv(fd, &buffer, min(buffer.count, limit - total), 0)
            if n <= 0 { break }
            total += n
            lock.lock()
            received[index].append(contentsOf: buffer[0..<n])
            lock.unlock()
        }
        if limit != Int.max {
            var abort = linger(l_onoff: 1, l_linger: 0)
            setsockopt(fd, SOL_SOCKET, SO_LINGER, &abort, socklen_t(MemoryLayout<linger>.size))
        }
        Darwin.close(fd)
    }

    /// The JSON packets each connection carried.
    var connections: [[[String: Any]]] {
        lock.lock()
        defer { lock.unlock() }
        return received.map { bytes in
            var packets: [[String: Any]] = []
            var rest = bytes[...]
            while rest.count >= 4 {
                let length = rest.prefix(4).reduce(0) { $0 << 8 | Int($1) }
                guard rest.count >= 4 + length else { break }
                let body = Data(rest.dropFirst(4).prefix(length))
                if let json = try? JSONSerialization.jsonObject(with: body) as? [String: Any] { packets.append(json) }
                rest = rest.dropFirst(4 + length)
            }
            return packets
        }
    }
}
