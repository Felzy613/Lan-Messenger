import Darwin

enum SocketOptions {
    /// Makes writing to a peer that has gone away fail with `EPIPE`.
    ///
    /// By default Darwin raises SIGPIPE instead, whose default action ends the
    /// process: a contact quitting in the middle of a file took this app down
    /// with it. Every TCP socket the app creates goes through here; the ones it
    /// accepts inherit the setting from the listener.
    /// Per socket rather than a process-wide `SIG_IGN`, because an ignored
    /// signal stays ignored in every child process the updater starts.
    static func suppressSigpipe(_ fd: Int32) {
        var on: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_NOSIGPIPE, &on, socklen_t(MemoryLayout<Int32>.size))
    }
}
