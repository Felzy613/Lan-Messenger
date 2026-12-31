import Foundation

// Owns all PeerSessions, the DiscoveryService, and the NetworkInterfaceMonitor.
// Routes validated packets to MessagingService / FileTransferService via the
// delegate. Manages the TCP listener for inbound connections from peers.
//
// All delegate callbacks fire on the main queue.

protocol NetworkCoordinatorDelegate: AnyObject {
    @MainActor func coordinator(_ c: NetworkCoordinator, didReceivePacket packet: ValidatedPacket)
    @MainActor func coordinator(_ c: NetworkCoordinator, didDiscoverPeer packet: DiscoveryPacket, fromIP: String)
    @MainActor func coordinator(_ c: NetworkCoordinator, didReceiveGoodbyeFrom publicKeyB64: String, fromIP: String)
    @MainActor func coordinatorNetworkAvailabilityChanged(_ c: NetworkCoordinator)
}

// Default no-ops so existing implementers don't need to add these hooks.
extension NetworkCoordinatorDelegate {
    @MainActor func coordinator(_ c: NetworkCoordinator, didReceiveGoodbyeFrom publicKeyB64: String, fromIP: String) {}
    @MainActor func coordinatorNetworkAvailabilityChanged(_ c: NetworkCoordinator) {}
}

final class NetworkCoordinator: NSObject {

    weak var delegate: NetworkCoordinatorDelegate?

    let network: NetworkInterfaceMonitor
    let discovery: DiscoveryService

    // Extra unicast beacon targets (last-known IPs of saved contacts). Lets
    // discovery reach peers that broadcast/multicast can't — different
    // subnets, APs with broadcast isolation, or a peer whose beacons are
    // firewalled while unicast works. Set by AppModel; invoked on the
    // discovery queue.
    var unicastHints: (() -> [String])?

    private var sessions: [String: PeerSession] = [:]   // keyed by peerIP
    private var listenerSocket: Int32 = -1
    private let listenerQueue = DispatchQueue(label: "com.dave.lanmessenger.listener", qos: .utility)
    private let tcpPort: UInt16
    private let listenAddress: in_addr_t   // network byte order
    private let inbound = InboundConnectionGate()
    private var running = false
    private var monitorObserverID: UUID?

    var isLocalNetworkAvailable: Bool { network.isLocalNetworkAvailable }
    var localIPs: Set<String> { network.localIPs }

    private var ownPublicKeyB64: String { ownPublicKey() }
    private let ownPublicKey: () -> String

    override convenience init() {
        self.init(tcpPort: 54232, ownPublicKey: { KeyManager.shared.publicKeyB64 })
    }

    /// The parameters are for tests, which can use neither the port of a running
    /// app nor the user's key, and listen on loopback only.
    init(tcpPort: UInt16, listenAddress: in_addr_t = INADDR_ANY, ownPublicKey: @escaping () -> String) {
        self.tcpPort = tcpPort
        self.listenAddress = listenAddress
        self.ownPublicKey = ownPublicKey
        let monitor = NetworkInterfaceMonitor()
        self.network = monitor
        self.discovery = DiscoveryService(monitor: monitor)
        super.init()
    }

    func start() {
        guard !running else { return }
        running = true

        // Monitor must be running BEFORE discovery so the first beacon sees a
        // populated interface set.
        network.start()
        monitorObserverID = network.addObserver { [weak self] in
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.delegate?.coordinatorNetworkAvailabilityChanged(self)
            }
        }

        discovery.ownPublicKeyB64 = ownPublicKeyB64
        discovery.delegate = self
        // Read the username fresh on every beacon so changes in Settings
        // propagate without restarting the network stack.
        // relay_id_hash is included so peers know where to address cloud-relay
        // messages destined for us; it is SHA256(relay_id) and safe to publish.
        discovery.buildPayload = { [weak self] in
            DiscoveryPacket(
                type: "discovery",
                username: ConfigStore.shared.config.username,
                port: 54232,
                publicKeyB64: self?.ownPublicKeyB64 ?? "",
                ips: self?.network.localIPs.map { $0 } ?? [],
                relayIdHash: RelayClient.shared.relayIdHash(),
                caps: ProtocolCapability.advertised
            )
        }
        discovery.extraTargets = { [weak self] in
            self?.unicastHints?() ?? []
        }
        discovery.start()

        startTCPListener()

        NetLogger.info("Net",
            "coordinator started user='\(ConfigStore.shared.config.username)' tcp=\(tcpPort) udp=54231 " +
            "interfaces=\(network.adapters.count) available=\(network.isLocalNetworkAvailable)")
    }

    func stop() {
        running = false
        discovery.stop()
        if let id = monitorObserverID { network.removeObserver(id); monitorObserverID = nil }
        network.stop()
        sessions.values.forEach { $0.stop() }
        sessions.removeAll()
        // Detached media sockets are owned by RemoteDesktopService, not by
        // `sessions`, so they need their own reach-through or they outlive the
        // network stack that produced them.
        RemoteDesktopService.shared.stopAll()
        stopTCPListener()
    }

    // Send a pre-encoded frame to a peer by IP. Opens a one-shot connection if needed.
    func send(frame: Data, toIP: String, port: Int = 54232) {
        if let session = sessions[toIP] {
            session.send(frame)
        } else {
            DispatchQueue.global(qos: .utility).async {
                guard let socket = self.openSocket(ip: toIP, port: port) else { return }
                defer { Darwin.close(socket) }
                _ = frame.withUnsafeBytes { ptr in
                    Darwin.send(socket, ptr.baseAddress, frame.count, 0)
                }
            }
        }
    }

    /// Opens a connection, writes one JSON frame, and hands back the still-open
    /// descriptor for the caller to adopt.
    ///
    /// This is the initiator's half of the media upgrade, and the reason it
    /// cannot use `send(frame:)`: that closes the socket, which is precisely
    /// what must not happen here. The frame is a `media_attach`, and everything
    /// after it on this descriptor is binary media framing.
    ///
    /// Returns -1 on failure, with nothing left open. The caller owns the
    /// descriptor on success and must close it if it then declines to use it.
    func attachOutbound(toIP ip: String, port: Int = 54232, frame: Data) -> Int32 {
        guard let socket = openSocket(ip: ip, port: port) else { return -1 }

        var sent = 0
        let ok = frame.withUnsafeBytes { ptr -> Bool in
            guard let base = ptr.baseAddress else { return false }
            while sent < frame.count {
                let n = Darwin.send(socket, base.advanced(by: sent), frame.count - sent, 0)
                if n <= 0 { return false }
                sent += n
            }
            return true
        }
        guard ok else {
            Darwin.close(socket)
            NetLogger.remote(event: "error", peer: ip, reason: "media_attach write failed")
            return -1
        }
        return socket
    }

    func send(frames: [Data], toIP: String, port: Int = 54232) {
        for frame in frames { send(frame: frame, toIP: toIP, port: port) }
    }

    // Announce our departure so peers flip us offline immediately.
    func sendGoodbye() { discovery.sendGoodbye() }

    // Actively reconfirm a quiet peer before declaring it offline.
    func probe(ip: String) { discovery.probe(ip: ip) }

    // Ensure a persistent session exists for this peer.
    func ensureSession(ip: String, port: Int) {
        guard sessions[ip] == nil else { return }
        let session = PeerSession(ip: ip, port: port)
        session.ownPublicKeyB64 = ownPublicKeyB64
        session.onPacket = { [weak self] pkt in
            guard let self else { return }
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.delegate?.coordinator(self, didReceivePacket: pkt)
            }
        }
        session.onDisconnect = { [weak self] s in
            self?.sessions.removeValue(forKey: s.peerIP)
        }
        sessions[ip] = session
        session.start()
    }

    // MARK: - TCP Listener (inbound connections)

    /// Starts accepting connections. If the port cannot be bound now, because an
    /// older copy is still quitting or another app holds it, the accept loop keeps
    /// trying: this used to give up, and the Mac then showed as online while
    /// nothing could reach it until it was restarted.
    func startTCPListener() {
        running = true
        if let fd = createListenerSocket() {
            listenerSocket = fd
            NetLogger.info("Net", "TCP listener bound on 0.0.0.0:\(tcpPort)")
        } else {
            NetLogger.error("Net", "listener setup failed for port \(tcpPort) — retrying until it is free")
        }
        runAcceptLoop()
    }

    func stopTCPListener() {
        running = false
        if listenerSocket >= 0 { Darwin.close(listenerSocket); listenerSocket = -1 }
    }

    /// Seconds to wait before bind attempt `attempt` (from 1): half a second,
    /// doubling, never more than fifteen.
    static func listenerRetryDelay(attempt: Int) -> TimeInterval {
        min(0.5 * pow(2, Double(attempt - 1)), 15)
    }

    private func createListenerSocket(quietly: Bool = false) -> Int32? {
        func report(_ call: String) {
            guard !quietly else { return }
            NetLogger.error("Net", "listener \(call) failed: \(String(cString: strerror(errno)))")
        }
        let fd = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP)
        guard fd >= 0 else {
            report("socket()")
            return nil
        }

        var enable: Int32 = 1
        setsockopt(fd, SOL_SOCKET, SO_REUSEADDR, &enable, socklen_t(MemoryLayout<Int32>.size))

        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = tcpPort.bigEndian
        addr.sin_addr.s_addr = listenAddress
        let bindResult = withUnsafePointer(to: &addr) { ptr -> Int32 in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                Darwin.bind(fd, sockPtr, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        guard bindResult == 0 else {
            report("bind()")
            Darwin.close(fd)
            return nil
        }
        guard listen(fd, 128) == 0 else {
            report("listen()")
            Darwin.close(fd)
            return nil
        }
        return fd
    }

    private func runAcceptLoop() {
        listenerQueue.async { [weak self] in
            var consecutiveFailures = 0
            var bindAttempts = 0
            var aborted = 0
            while self?.running == true {
                guard let self else { break }
                if self.listenerSocket < 0 {
                    bindAttempts += 1
                    Thread.sleep(forTimeInterval: Self.listenerRetryDelay(attempt: bindAttempts))
                    guard self.running else { break }
                    // The first failures say why; after that, about every five minutes.
                    let quietly = bindAttempts > 3 && bindAttempts % 20 != 0
                    guard let fd = self.createListenerSocket(quietly: quietly) else { continue }
                    self.listenerSocket = fd
                    NetLogger.info("Net", "TCP listener bound on 0.0.0.0:\(self.tcpPort) after \(bindAttempts) more attempt(s)")
                    bindAttempts = 0
                    consecutiveFailures = 0
                }
                var clientAddr = sockaddr_in()
                var addrLen = socklen_t(MemoryLayout<sockaddr_in>.size)
                let clientSocket = withUnsafeMutablePointer(to: &clientAddr) { ptr in
                    ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                        accept(self.listenerSocket, sockPtr, &addrLen)
                    }
                }
                guard clientSocket >= 0 else {
                    // The caller hung up before we got to it. Nothing is wrong
                    // with the listener, and backing off would let anybody
                    // stall it by connecting and resetting in a loop. A dead
                    // listener can answer the same thing for ever, though.
                    if errno == EINTR { continue }
                    if errno == ECONNABORTED, aborted < 100 { aborted += 1; continue }
                    aborted = 0
                    // A dead listener socket (fd invalidated by a driver reset
                    // or descriptor error) would otherwise spin this loop at
                    // 100% CPU while silently accepting no more inbound
                    // connections — the "can't receive anything until restart"
                    // failure mode. Back off, then rebuild after a few misses.
                    consecutiveFailures += 1
                    Thread.sleep(forTimeInterval: min(Double(consecutiveFailures), 10) * 0.5)
                    if consecutiveFailures >= 3, self.running {
                        NetLogger.warn("Net", "accept() failing repeatedly — rebuilding listener socket")
                        // Forgotten at once: the number is reused by the next
                        // file or socket opened, and the loop would then be
                        // accepting on, and closing, somebody else's.
                        Darwin.close(self.listenerSocket)
                        self.listenerSocket = -1
                    }
                    continue
                }
                consecutiveFailures = 0
                aborted = 0
                let ip = String(cString: inet_ntoa(clientAddr.sin_addr))
                self.handleInbound(socket: clientSocket, fromIP: ip)
            }
        }
    }

    /// Reads a connection on a thread of its own.
    ///
    /// Never on a shared queue: the read blocks for as long as the caller stays
    /// silent, and the global pool stops at about 64 blocked threads. Enough idle
    /// connections used to take all of them, and every send waited behind them.
    ///
    /// Not private so that a test can hand it one end of a socket pair.
    func handleInbound(socket: Int32, fromIP: String) {
        guard let slot = inbound.admit(address: fromIP, hangUp: { shutdown(socket, SHUT_RDWR) }) else {
            Darwin.close(socket)
            return
        }
        let thread = Thread { [self] in readInbound(socket: socket, fromIP: fromIP, slot: slot) }
        thread.name = "com.dave.lanmessenger.inbound"
        thread.qualityOfService = .utility
        thread.start()
    }

    private func readInbound(socket: Int32, fromIP: String, slot: InboundConnectionGate.Slot) {
        // Ownership of this descriptor is single-owner but no longer
        // unconditional: a `media_attach` hands it to the media subsystem,
        // which then owns it for the rest of its life. Closing it here as
        // well would pull the socket out from under a live session.
        var handedOn = false
        defer {
            if !handedOn {
                inbound.release(slot)
                Darwin.close(socket)
            }
        }

        // 30 s read timeout — kills stuck readers without losing fresh data.
        // SocketMediaLink CLEARS this on adoption: a media session is
        // legitimately idle whenever the peer's screen is static, and this
        // timeout would tear it down mid-stream.
        var tv = timeval(tv_sec: 30, tv_usec: 0)
        setsockopt(socket, SOL_SOCKET, SO_RCVTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var reportedInvalid = false
        while let frameData = recvFrame(socket: socket, slot: slot) {
            inbound.frameArrived(on: slot)
            switch PacketValidator.validate(data: frameData, senderIP: fromIP,
                                            ownPublicKeyB64: ownPublicKeyB64) {
            case .failure(let error):
                // Once per connection; the text is the sender's to choose.
                if !reportedInvalid {
                    reportedInvalid = true
                    NetLogger.warn("Net", "dropped invalid frame from \(fromIP) bytes=\(frameData.count): \(error.description.prefix(80))")
                }

            // Decided HERE, synchronously, on this thread. The delegate
            // hop below is @MainActor and therefore async; by the time it
            // landed, this loop would already have read the first 22
            // binary header bytes of the media stream and interpreted
            // them as a JSON length prefix.
            case .success(.mediaAttach(let attach, _)):
                handedOn = true
                // Out of the gate first. A media channel is quiet for as long as
                // the shared screen is still, and must never be the one hung up.
                guard inbound.release(slot),
                      RemoteDesktopService.shared.attachInbound(
                        packet: attach, socket: socket, fromIP: fromIP) == .detached else {
                    Darwin.close(socket)
                    return
                }
                // `return`, never `break`: the loop must not touch this
                // descriptor again either way.
                return

            case .success(let pkt):
                DispatchQueue.main.async { [weak self] in
                    guard let self else { return }
                    self.delegate?.coordinator(self, didReceivePacket: pkt)
                }
            }
        }
    }

    // Reads one length-prefixed frame directly from the socket using recv().
    // CFStream wrappers around accepted sockets have been unreliable in practice;
    // raw recv() with a socket-level read timeout works deterministically.
    private func recvFrame(socket: Int32, slot: InboundConnectionGate.Slot) -> Data? {
        var header = [UInt8](repeating: 0, count: 4)
        guard Self.recvExact(socket: socket, buffer: &header, count: 4) else { return nil }
        let length = Int(UInt32(bigEndian: header.withUnsafeBytes { $0.load(as: UInt32.self) }))
        guard length > 0, length <= FrameCodec.maxFrameSize else { return nil }

        let isLarge = length > InboundConnectionGate.largeFrame
        if isLarge, !inbound.beginLargeFrame(on: slot) { return nil }
        defer { if isLarge { inbound.endLargeFrame(on: slot) } }

        // SO_RCVTIMEO starts again with every byte, so on its own it lets one
        // byte every 29 seconds hold a connection for good.
        let allowed = InboundConnectionGate.timeAllowed(forFrameOf: length)
        let deadline = DispatchTime.now() + allowed
        return FrameCodec.readBody(length: length) { target in
            guard DispatchTime.now() < deadline else { return 0 }
            return Darwin.recv(socket, target.baseAddress, target.count, 0)
        }
    }

    private static func recvExact(socket: Int32, buffer: inout [UInt8], count: Int) -> Bool {
        var total = 0
        while total < count {
            let n = buffer.withUnsafeMutableBytes { ptr in
                Darwin.recv(socket, ptr.baseAddress!.advanced(by: total), count - total, 0)
            }
            if n <= 0 { return false }
            total += n
        }
        return true
    }

    // MARK: - Helpers

    private func openSocket(ip: String, port: Int) -> Int32? {
        guard let port = UInt16(exactly: port) else { return nil }
        let fd = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP)
        guard fd >= 0 else { return nil }
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = port.bigEndian
        addr.sin_addr.s_addr = inet_addr(ip)
        let result = withUnsafePointer(to: &addr) { ptr in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) { sockPtr in
                Darwin.connect(fd, sockPtr, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if result != 0 { Darwin.close(fd); return nil }
        return fd
    }
}

// MARK: - DiscoveryServiceDelegate

extension NetworkCoordinator: DiscoveryServiceDelegate {
    func discoveryService(_ service: DiscoveryService, didDiscoverPeer packet: DiscoveryPacket, fromIP: String) {
        Task { @MainActor [weak self] in
            guard let self else { return }
            self.delegate?.coordinator(self, didDiscoverPeer: packet, fromIP: fromIP)
        }
    }

    func discoveryService(_ service: DiscoveryService, didReceiveGoodbyeFrom publicKeyB64: String, fromIP: String) {
        Task { @MainActor [weak self] in
            guard let self else { return }
            self.delegate?.coordinator(self, didReceiveGoodbyeFrom: publicKeyB64, fromIP: fromIP)
        }
    }
}
