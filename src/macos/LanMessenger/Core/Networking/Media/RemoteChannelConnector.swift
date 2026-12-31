import Darwin
import Foundation

// Opens the viewer's media connection without holding up the app.
//
// The attach used to be a plain blocking `connect` on the main actor. A peer
// that vanishes between accepting and being dialled answers nothing at all, and
// the kernel then retries for about 75 seconds, with every window frozen.
//
// So this connects off the main actor, and gives up on its own.
enum RemoteChannelConnector {

    /// Shorter than the host's 10 s accept window: once that has shut, a
    /// connection that finally succeeds is refused anyway.
    static let timeout: TimeInterval = 6

    private static let queue = DispatchQueue(
        label: "com.dave.lanmessenger.media.connect", qos: .userInitiated, attributes: .concurrent)

    /// Connects, writes the one JSON frame, and hands back the open descriptor,
    /// or -1. The caller owns the descriptor and must close it if it no longer
    /// wants it.
    static func attach(ip: String, port: UInt16 = 54232, frame: Data,
                       completion: @escaping @MainActor (Int32) -> Void) {
        queue.async {
            let descriptor = connect(ip: ip, port: port, frame: frame, timeout: timeout)
            DispatchQueue.main.async {
                MainActor.assumeIsolated { completion(descriptor) }
            }
        }
    }

    /// The blocking half. `timeout` covers the connect and the write together.
    static func connect(ip: String, port: UInt16, frame: Data, timeout: TimeInterval) -> Int32 {
        var address = sockaddr_in()
        address.sin_family = sa_family_t(AF_INET)
        address.sin_port = port.bigEndian
        guard inet_pton(AF_INET, ip, &address.sin_addr) == 1 else { return -1 }

        let fd = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP)
        guard fd >= 0 else { return -1 }
        // A peer that closes on us mid-write must be an error, not a signal that
        // ends the app.
        var on: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &on, socklen_t(MemoryLayout<Int32>.size))

        let flags = fcntl(fd, F_GETFL)
        _ = fcntl(fd, F_SETFL, flags | O_NONBLOCK)
        let deadline = Date().addingTimeInterval(timeout)

        guard connected(fd, &address, by: deadline), wrote(frame, to: fd, by: deadline) else {
            close(fd)
            return -1
        }
        // The media link reads with blocking calls.
        _ = fcntl(fd, F_SETFL, flags)
        return fd
    }

    private static func connected(_ fd: Int32, _ address: inout sockaddr_in,
                                  by deadline: Date) -> Bool {
        let result = withUnsafePointer(to: &address) { pointer in
            pointer.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if result == 0 { return true }
        guard errno == EINPROGRESS, isWritable(fd, by: deadline) else { return false }

        // Writable means the attempt finished, not that it worked.
        var failure: Int32 = 0
        var length = socklen_t(MemoryLayout<Int32>.size)
        return getsockopt(fd, SOL_SOCKET, SO_ERROR, &failure, &length) == 0 && failure == 0
    }

    private static func wrote(_ frame: Data, to fd: Int32, by deadline: Date) -> Bool {
        var sent = 0
        while sent < frame.count {
            let n = frame.withUnsafeBytes {
                Darwin.send(fd, $0.baseAddress!.advanced(by: sent), frame.count - sent, 0)
            }
            if n > 0 { sent += n; continue }
            guard n < 0 else { return false }
            if errno == EINTR { continue }
            guard errno == EAGAIN, isWritable(fd, by: deadline) else { return false }
        }
        return true
    }

    private static func isWritable(_ fd: Int32, by deadline: Date) -> Bool {
        while true {
            let left = deadline.timeIntervalSinceNow
            guard left > 0 else { return false }
            var entry = pollfd(fd: fd, events: Int16(POLLOUT), revents: 0)
            let ready = poll(&entry, 1, Int32((left * 1000).rounded(.up)))
            if ready > 0 { return true }
            if ready < 0, errno == EINTR { continue }
            return false
        }
    }
}
