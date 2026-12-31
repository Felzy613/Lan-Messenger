import Foundation

// Handles sending and receiving text messages, receipts, and typing indicators.
// Operates on the main actor so UI-facing state updates happen safely.
// Persistence (HistoryStore) is updated after each operation; save() is called periodically.

@MainActor
final class MessagingService {

    static let shared = MessagingService()

    weak var coordinator: NetworkCoordinator?

    // Called by AppModel to update UI state. Every callback names the
    // conversation by its id (`PeerID`) — the peer's identity key — never by
    // the address a packet happened to arrive from. DHCP hands the same
    // addresses to different machines, so an address is not a person.
    var onMessageReceived: ((String, MessageEntry) -> Void)?      // peerID, entry
    var onStatusUpdate: ((String, String, String) -> Void)?       // peerID, messageId, status
    var onTypingUpdate: ((String, String, Bool) -> Void)?         // peerID, senderName, active
    var onMessageDeleted: ((String, String) -> Void)?             // peerID, messageId
    var onMessageEdited: ((String, String, String, Double) -> Void)?  // peerID, messageId, newText, editedAt

    /// Whether `ip` is an address the device holding `key` has been seen at.
    ///
    /// The gate for packets that only *claim* a sender — typing, receipts and
    /// `delete_message` are not encrypted, so their `sender_public_key_b64` is
    /// whatever the sender typed. Encrypted packets prove the key by decrypting
    /// and do not need this. Filed by source address, those packets at least
    /// needed a completed TCP connection from that address; filed by a bare
    /// claimed key they would need nothing at all, since public keys are
    /// public. Binding the claim to an address that key is known at keeps them
    /// exactly as hard to forge as before, and adds the identity check on top.
    ///
    /// Unset means "accept", so the service stays usable without an AppModel.
    var isBoundAddress: ((_ key: String, _ ip: String) -> Bool)?

    /// A message decrypted under `key` arrived from `ip` — the device holding
    /// that key is there now. How a peer whose discovery beacons never reach
    /// us still gets its replies: the address is learned from traffic that
    /// proved who sent it, never from a claim. Fresh messages only; a
    /// duplicate may be a replay.
    var onPeerAddressProven: ((_ key: String, _ ip: String, _ sender: String) -> Void)?

    /// The conversation an unencrypted packet belongs to, or nil to drop it.
    private func claimedPeer(_ key: String, fromIP ip: String, _ what: String) -> String? {
        guard PeerID.isKey(key) else {
            NetLogger.info("Recv", "\(what) from \(ip) dropped — no usable sender key")
            return nil
        }
        if let bound = isBoundAddress, !bound(key, ip) {
            NetLogger.info("Recv", "\(what) from \(ip) dropped — not an address \(key.prefix(8)) is known at")
            return nil
        }
        return key
    }
    // Fired once the cloud relay Worker confirms an outgoing message was
    // actually stored — not when the upload is merely attempted — and with
    // false when that copy has expired. Lets the UI show the "via relay" badge
    // promptly instead of only after a full history reload.
    var onDeliveryPathUpdate: ((_ messageId: String, _ onRelay: Bool) -> Void)?

    /// How a peer can be reached at this moment.
    struct PeerRoute {
        /// Its live LAN address, or "" when it is not on the LAN.
        var address: String
        /// Its relay mailbox, when known.
        var relayIdHash: String?
    }

    /// Asked at every attempt and never remembered: an address belongs to a
    /// device only for as long as DHCP says so.
    var route: (_ key: String) -> PeerRoute = { _ in PeerRoute(address: "", relayIdHash: nil) }

    /// Writes one frame to an address and says whether it got there. `frame` is
    /// asked for once the connection is open and not before: connecting can take
    /// five seconds, and a message edited or deleted meanwhile must not go out
    /// as it was.
    typealias Transport = (_ ip: String, _ frame: @escaping @MainActor () -> Data?,
                           _ done: @escaping @MainActor (Bool) -> Void) -> Void

    // Replaced by tests.
    var transport: Transport = MessagingService.tcpTransport
    var relay: RelayMailbox = RelayClient.shared
    /// A sender repeats typing=true at least every 6 s while somebody types.
    var typingExpiry: TimeInterval = 10

    private static let tcpPort = 54232
    private var typingSentAt: [String: Date] = [:]
    private var lastTypingState: [String: Bool] = [:]
    private var typingExpiries: [String: Task<Void, Never>] = [:]

    // The outbox: `pendingMessages`, `pendingControls` and owed read receipts.
    // One connection at a time per peer, in order. deliverPending is invoked on
    // every discovery heartbeat (~1.5 s), so a peer whose last attempt failed is
    // left alone for `pendingRetryInterval`.
    private var lanBusy: Set<String> = []
    private var lanRetryAt: [String: Date] = [:]
    private let pendingRetryInterval: TimeInterval = 10

    // Relay uploads, one at a time overall: the Worker before the current one
    // lost messages that were posted to a mailbox at the same moment.
    private var relayPumping = false
    private var relayRetryAt: [String: Date] = [:]
    private var relayFailures: [String: Int] = [:]
    private var relayRetryEndpoint: String?

    private var relayAcks: [(ref: RelayRecordRef, readable: Bool)] = []
    private var relayAcking = false

    /// How long the Worker keeps a record.
    static let relayCopyLifetime: TimeInterval = TimeInterval(RelayClient.ttlSeconds)
    /// How long an unconfirmed message goes on being re-posted, once per
    /// expired copy. It stays queued for the LAN after that.
    static let relayRepostWindow: TimeInterval = 30 * 86_400
    /// Edits and deletes waiting for peers who may never come back.
    static let maxPendingControls = 500

    private init() {}

    // MARK: - Receive

    func handlePacket(_ packet: ValidatedPacket) {
        switch packet {
        case .text(let pkt, let ip):    handleText(pkt, fromIP: ip)
        case .typing(let pkt, let ip):  handleTyping(pkt, fromIP: ip)
        case .receipt(let pkt, let ip): handleReceipt(pkt, fromIP: ip)
        case .delete(let pkt, let ip):  handleDeleteMessage(pkt, fromIP: ip)
        case .edit(let pkt, let ip):    handleEditMessage(pkt, fromIP: ip)
        default: break
        }
    }

    // MARK: - Send text

    /// Saves the message as pending, then sends it. In that order: it used to be
    /// queued only after its first attempt had failed, so quitting while it said
    /// "Sending" lost it for good.
    func sendText(_ text: String, toPeer peer: String, replyTo: MessageEntry? = nil) {
        // Typed text can start with a marker too, and history cannot tell.
        let text = MessageBody.plain(text)
        let messageId = RelayControlEnvelope.newRecordId()
        let timestamp = Date().timeIntervalSince1970
        // Nothing can ever be encrypted to such a key, so nothing is queued.
        let usableKey = (try? SessionCrypto.symmetricKey(
            myPrivate: KeyManager.shared.privateKey, theirPublicKeyB64: peer)) != nil

        // Record in history immediately (outgoing). Filed under the recipient's
        // identity key — the same key it is about to be encrypted to — never
        // under the address it happens to be sent to.
        let entry = MessageEntry(
            sender: ConfigStore.shared.config.username,
            text: text,
            incoming: false,
            timestamp: timestamp,
            messageId: messageId,
            status: usableKey ? MessageStatus.sending : MessageStatus.failed,
            readReceiptSent: false,
            replyToMessageId: replyTo?.messageId,
            replyToPreview: replyTo.map { Self.replyPreviewText(for: $0) },
            replyToSender: replyTo?.sender
        )

        if usableKey {
            var pending = PendingMessageConfig(
                messageId: messageId,
                peerPublicKeyB64: peer,
                peerUsername: ConfigStore.shared.config.contacts
                    .first { $0.publicKeyB64 == peer }?.username ?? "Unknown",
                text: text,
                timestamp: timestamp
            )
            if entry.replyToMessageId != nil {
                pending.replyToMessageId = entry.replyToMessageId
                pending.replyToPreview = entry.replyToPreview
                pending.replyToSender = entry.replyToSender
            }
            ConfigStore.shared.config.pendingMessages.append(pending)
            ConfigStore.shared.save()
        }

        HistoryStore.shared.append(entry: entry, forPeer: peer)
        HistoryStore.shared.save()
        onMessageReceived?(peer, entry)

        if usableKey { deliverPending(toPeer: peer, immediately: true) }
    }

    // Returns a short preview text suitable for showing in a reply chip.
    static func replyPreviewText(for entry: MessageEntry) -> String {
        if entry.text.hasPrefix("__FILE__:") {
            let path = String(entry.text.dropFirst("__FILE__:".count))
            return "📎 \(URL(fileURLWithPath: path).lastPathComponent)"
        }
        return String(entry.text.prefix(80))
    }

    // MARK: - Send typing indicator

    func sendTyping(active: Bool, toPeerIP ip: String, peerPublicKeyB64 peer: String) {
        let now = Date()
        if !active, lastTypingState[peer] == false { return }
        if active {
            if lastTypingState[peer] == true, let sent = typingSentAt[peer], now.timeIntervalSince(sent) < 3 { return }
        }
        lastTypingState[peer] = active
        typingSentAt[peer] = now

        let packet: [String: Any] = [
            "type": "typing",
            "active": active,
            "sender": ConfigStore.shared.config.username,
            "sender_public_key_b64": KeyManager.shared.publicKeyB64,
            "port": Self.tcpPort,
        ]
        sendJSON(packet, toIP: ip)
    }

    // MARK: - Send receipt

    func sendReceipt(type: String, messageId: String, toPeerIP ip: String) {
        let packet: [String: Any] = [
            "type": type,
            "message_id": messageId,
            "sender": ConfigStore.shared.config.username,
            "sender_public_key_b64": KeyManager.shared.publicKeyB64,
            "port": Self.tcpPort,
        ]
        sendJSON(packet, toIP: ip)
    }

    /// Tells the peer we have read these messages: now if they are on the LAN,
    /// otherwise when they next are. The receipt used to count as sent either
    /// way, so a message read while its sender was away stayed "Delivered".
    func sendReadReceipts(_ messageIds: [String], toPeer peer: String) {
        guard !messageIds.isEmpty, PeerID.isKey(peer) else { return }
        HistoryStore.shared.markReadReceiptsOwed(messageIds, peer: peer)
        HistoryStore.shared.save()
        deliverPending(toPeer: peer, immediately: true)
    }

    // MARK: - Edit and delete our own messages

    /// "Delete for everyone". The caller has already blanked it locally.
    func sendDeleteMessage(messageId: String, toPeer peer: String) {
        // Drop the queued copy too — delivering a message the sender has since
        // deleted would be worse than not delivering it at all.
        ConfigStore.shared.config.pendingMessages.removeAll { $0.messageId == messageId }
        queueControl(.delete, target: messageId, text: nil,
                     at: Date().timeIntervalSince1970, peer: peer)
    }

    /// Sends replacement text for a message we already sent. The caller has
    /// already applied the edit locally.
    ///
    /// An original still waiting in the queue is rewritten, so the superseded
    /// text is not what gets delivered. The edit is sent as well: a relay copy
    /// or an attempt whose answer was lost may have carried the old text.
    func sendEditMessage(messageId: String, newText: String, toPeer peer: String, editedAt: Double) {
        if let idx = ConfigStore.shared.config.pendingMessages.firstIndex(where: { $0.messageId == messageId }) {
            ConfigStore.shared.config.pendingMessages[idx].text = newText
        }
        queueControl(.edit, target: messageId, text: newText, at: editedAt, peer: peer)
    }

    private func queueControl(_ op: RelayControlOp, target: String, text: String?, at: Double, peer: String) {
        // Only the last change matters: a newer edit replaces a waiting one, and
        // a delete replaces them all.
        ConfigStore.shared.config.pendingControls.removeAll {
            $0.target == target && $0.peerPublicKeyB64 == peer
        }
        ConfigStore.shared.config.pendingControls.append(PendingControlConfig(
            recordId: RelayControlEnvelope.newRecordId(), peerPublicKeyB64: peer,
            op: op.rawValue, target: target, text: text, at: at))
        let excess = ConfigStore.shared.config.pendingControls.count - Self.maxPendingControls
        if excess > 0 { ConfigStore.shared.config.pendingControls.removeFirst(excess) }
        ConfigStore.shared.save()
        deliverPending(toPeer: peer, immediately: true)
    }

    // MARK: - Outbox: LAN

    private enum OutboxItem {
        case message(String)       // message_id
        case control(String)       // record_id
        case readReceipt(String)   // message_id
    }

    /// Call once at launch, before history is shown.
    func resumeOutbox() {
        // Clients before this one kept a relayed message queued even after its
        // receipt had arrived.
        let confirmed = ConfigStore.shared.config.pendingMessages.filter { msg in
            let entry = HistoryStore.shared.entries(forPeer: msg.peerPublicKeyB64)
                .first { $0.messageId == msg.messageId }
            return MessageStatus.rank(entry?.status) >= MessageStatus.rank(MessageStatus.delivered)
        }
        if !confirmed.isEmpty {
            let ids = Set(confirmed.map(\.messageId))
            ConfigStore.shared.config.pendingMessages.removeAll { ids.contains($0.messageId) }
            ConfigStore.shared.save()
        }
        HistoryStore.shared.settleInterruptedSends(
            queued: Set(ConfigStore.shared.config.pendingMessages.map(\.messageId)))
    }

    /// Sends a peer everything it is owed, oldest first and one at a time, so
    /// that messages arrive in the order they were written and a change never
    /// overtakes the message it changes. Safe to call at any time.
    func deliverPending(toPeer peer: String, immediately: Bool = false) {
        guard !lanBusy.contains(peer) else { return }   // the running one gets to it
        if !immediately, let retryAt = lanRetryAt[peer], Date() < retryAt { return }
        sendNext(toPeer: peer)
    }

    private func nextOutboxItem(forPeer peer: String) -> OutboxItem? {
        if let msg = ConfigStore.shared.config.pendingMessages.first(where: { $0.peerPublicKeyB64 == peer }) {
            return .message(msg.messageId)
        }
        if let control = ConfigStore.shared.config.pendingControls.first(where: { $0.peerPublicKeyB64 == peer }) {
            return .control(control.recordId)
        }
        return HistoryStore.shared.firstOwedReadReceipt(peer: peer).map(OutboxItem.readReceipt)
    }

    private func sendNext(toPeer peer: String) {
        guard let item = nextOutboxItem(forPeer: peer) else {
            lanBusy.remove(peer)
            return
        }
        // No live address means the peer is not on the LAN right now. Leave it
        // queued and use the relay rather than dialling an address remembered
        // from earlier: that address may belong to somebody else by now.
        let address = route(peer).address
        guard !address.isEmpty else {
            lanBusy.remove(peer)
            showQueued(peer: peer)
            pumpRelay()
            return
        }
        lanBusy.insert(peer)
        transport(address, { [weak self] in self?.frame(for: item, peer: peer) }) { [weak self] success in
            self?.finished(item, peer: peer, address: address, success: success)
        }
    }

    private func finished(_ item: OutboxItem, peer: String, address: String, success: Bool) {
        if success {
            lanRetryAt.removeValue(forKey: peer)
            settle(item, peer: peer)
        } else if isStillQueued(item) {
            NetLogger.info("Send", "TCP failed \(item) peer=\(address) — keeping it queued")
            lanBusy.remove(peer)
            lanRetryAt[peer] = Date().addingTimeInterval(pendingRetryInterval)
            showQueued(peer: peer)
            return
        }
        // Delivered, or withdrawn while we were connecting. Carry on.
        sendNext(toPeer: peer)
    }

    private func isStillQueued(_ item: OutboxItem) -> Bool {
        switch item {
        case .message(let id): return ConfigStore.shared.config.pendingMessages.contains { $0.messageId == id }
        case .control(let id): return ConfigStore.shared.config.pendingControls.contains { $0.recordId == id }
        case .readReceipt:     return true
        }
    }

    private func settle(_ item: OutboxItem, peer: String) {
        switch item {
        case .message(let id):
            NetLogger.info("Send", "TCP delivered msgId=\(id) peer=\(peer.prefix(8))")
            dropPending(id, peer: peer)
            updateStatus(MessageStatus.sent, forMessageId: id, peer: peer)
        case .control(let id):
            NetLogger.info("Send", "TCP delivered change \(id) peer=\(peer.prefix(8))")
            ConfigStore.shared.config.pendingControls.removeAll { $0.recordId == id }
            ConfigStore.shared.save()
        case .readReceipt(let id):
            HistoryStore.shared.clearOwedReadReceipt(id, peer: peer)
            // Opening a long thread sends many of these; save after the last.
            // Losing the record of one only sends it again.
            if HistoryStore.shared.firstOwedReadReceipt(peer: peer) == nil { HistoryStore.shared.save() }
        }
    }

    private func dropPending(_ messageId: String, peer: String) {
        let before = ConfigStore.shared.config.pendingMessages.count
        ConfigStore.shared.config.pendingMessages.removeAll {
            $0.messageId == messageId && $0.peerPublicKeyB64 == peer
        }
        if ConfigStore.shared.config.pendingMessages.count != before { ConfigStore.shared.save() }
    }

    /// Texts only: an attachment is sent, and its bubble kept, by
    /// FileTransferService, and may be under way while a text fails.
    private func showQueued(peer: String) {
        let sending = HistoryStore.shared.entries(forPeer: peer)
            .filter { !$0.incoming && $0.status == MessageStatus.sending && !$0.text.hasPrefix("__FILE__:") }
            .compactMap(\.messageId)
        for id in sending { updateStatus(MessageStatus.queued, forMessageId: id, peer: peer) }
    }

    /// The packet as it should go out right now, or nil if it no longer should.
    private func frame(for item: OutboxItem, peer: String) -> Data? {
        var packet: [String: Any] = [
            "sender": ConfigStore.shared.config.username,
            "sender_public_key_b64": KeyManager.shared.publicKeyB64,
            "port": Self.tcpPort,
        ]
        // AAD is the message_id; for an edit, the ORIGINAL message's.
        func encrypt(_ text: String, messageId: String) -> Bool {
            guard let (nonceB64, ctB64) = try? SessionCrypto.encryptForPeer(
                myPrivate: KeyManager.shared.privateKey, peerPublicKeyB64: peer,
                plaintext: Data(text.utf8), aad: Data(messageId.utf8)) else { return false }
            packet["message_id"] = messageId
            packet["nonce"] = nonceB64
            packet["ciphertext"] = ctB64
            return true
        }

        switch item {
        case .message(let id):
            guard let msg = ConfigStore.shared.config.pendingMessages.first(where: { $0.messageId == id }),
                  encrypt(msg.text, messageId: id) else { return nil }
            packet["type"] = "text"
            packet["timestamp"] = msg.timestamp
            if let replyId = msg.replyToMessageId {
                packet["reply_to_message_id"] = replyId
                if let preview = msg.replyToPreview { packet["reply_to_preview"] = preview }
                if let sender = msg.replyToSender { packet["reply_to_sender"] = sender }
            }

        case .control(let id):
            guard let control = ConfigStore.shared.config.pendingControls.first(where: { $0.recordId == id }),
                  let op = RelayControlOp(rawValue: control.op) else { return nil }
            switch op {
            case .edit:
                guard let text = control.text, encrypt(text, messageId: control.target) else { return nil }
                packet["type"] = "edit_message"
                packet["timestamp"] = control.at
            case .delete:
                // Unencrypted — same shape as a receipt.
                packet["type"] = "delete_message"
                packet["message_id"] = control.target
            }

        case .readReceipt(let id):
            packet["type"] = "read_receipt"
            packet["message_id"] = id
        }
        return try? FrameCodec.encodeDict(packet)
    }

    // MARK: - Outbox: cloud relay

    /// Uploads whatever is waiting for peers who are not reachable on the LAN.
    /// Called when something is queued and on every relay poll, so an upload
    /// that failed — network blip, Worker cold start, a full mailbox — gets
    /// another chance. A stored message stays queued: "via relay" means it is
    /// waiting there, and only a receipt or a LAN write ends that.
    ///
    /// Each upload is encrypted afresh, since the queue only keeps plaintext.
    func pumpRelay() {
        let current = relay.endpoint
        expireRelayCopies(endpoint: current)
        guard let endpoint = current else { return }
        if endpoint != relayRetryEndpoint {
            relayRetryEndpoint = endpoint
            relayRetryAt = [:]
            relayFailures = [:]
        }
        guard !relayPumping, nextRelayUpload(endpoint: endpoint) != nil else { return }
        relayPumping = true
        Task { [weak self] in
            while let self, let upload = self.nextRelayUpload(endpoint: endpoint) {
                NetLogger.info("Relay", "store \(upload.messageId) — uploading to cloud relay mailbox")
                let outcome = await self.relay.store(upload)
                self.relayAnswered(outcome, id: upload.messageId, endpoint: endpoint)
                if outcome == .unavailable { break }    // the next poll tries again
            }
            self?.relayPumping = false
        }
    }

    /// Whether something that is not on the relay now may be posted to it.
    /// A first upload always may. A second one may not go to a Worker that
    /// would not know the first had been collected: a recipient who has deleted
    /// the message since could see it come back.
    private func mayUpload(_ copy: RelayCopy?, madeAt: Double, endpoint: String) -> Bool {
        guard let copy else { return true }
        guard Date().timeIntervalSince1970 - madeAt < Self.relayRepostWindow else { return false }
        return copy.tracked || (!copy.url.isEmpty && copy.url != endpoint)
    }

    private func nextRelayUpload(endpoint: String) -> RelayStoreRequest? {
        let now = Date()
        func mailbox(_ peer: String, _ id: String) -> String? {
            if let retryAt = relayRetryAt[id], now < retryAt { return nil }
            let route = self.route(peer)
            // While a peer is on the LAN the relay is only for what the LAN has
            // already failed to deliver.
            guard route.address.isEmpty || (lanRetryAt[peer] != nil && !lanBusy.contains(peer)),
                  let hash = route.relayIdHash, !hash.isEmpty else { return nil }
            return hash
        }
        func request(_ id: String, _ text: String, _ peer: String, _ hash: String, _ at: Double) -> RelayStoreRequest? {
            guard let (nonceB64, ctB64) = try? SessionCrypto.encryptForPeer(
                myPrivate: KeyManager.shared.privateKey, peerPublicKeyB64: peer,
                plaintext: Data(text.utf8), aad: Data(id.utf8)) else { return nil }
            return RelayStoreRequest(
                relayIdHash: hash, messageId: id, ciphertextB64: ctB64, nonceB64: nonceB64,
                senderUsername: ConfigStore.shared.config.username,
                senderPublicKeyB64: KeyManager.shared.publicKeyB64,
                timestamp: at, ttlS: RelayClient.ttlSeconds)
        }

        let config = ConfigStore.shared.config
        for msg in config.pendingMessages
            where !msg.relayStored && mayUpload(msg.relayCopy, madeAt: msg.timestamp, endpoint: endpoint) {
            guard let hash = mailbox(msg.peerPublicKeyB64, msg.messageId),
                  var upload = request(msg.messageId, msg.text, msg.peerPublicKeyB64, hash, msg.timestamp)
            else { continue }
            if let replyId = msg.replyToMessageId,
               let quote = RelayReply(messageId: replyId, preview: msg.replyToPreview, sender: msg.replyToSender)
                .sealed(for: msg.peerPublicKeyB64, messageId: msg.messageId) {
                upload.replyB64 = quote.b64
                upload.replyNonceB64 = quote.nonceB64
            }
            return upload
        }
        // A change waits for its message: in the mailbox ahead of it, it would
        // find nothing to change and be spent.
        let notYetUploaded = Set(config.pendingMessages
            .filter { !$0.relayStored && $0.relayCopy == nil }.map(\.messageId))
        for control in config.pendingControls
            where !control.relayStored && !notYetUploaded.contains(control.target)
            && mayUpload(control.relayCopy, madeAt: control.at, endpoint: endpoint) {
            guard let hash = mailbox(control.peerPublicKeyB64, control.recordId),
                  let op = RelayControlOp(rawValue: control.op) else { continue }
            let envelope = RelayControlEnvelope(op: op, target: control.target, text: control.text, at: control.at)
            if let upload = request(control.recordId, envelope.encoded(), control.peerPublicKeyB64, hash, control.at) {
                return upload
            }
        }
        return nil
    }

    private func relayAnswered(_ outcome: RelayStoreOutcome, id: String, endpoint: String) {
        func retry(in seconds: TimeInterval) { relayRetryAt[id] = Date().addingTimeInterval(seconds) }
        func backOff(limit: TimeInterval) {
            let failures = relayFailures[id, default: 0]
            relayFailures[id] = failures + 1
            retry(in: min(30 * pow(2, Double(min(failures, 10))), limit))
        }
        switch outcome {
        case .stored(let tracked):
            relayRetryAt.removeValue(forKey: id)
            relayFailures.removeValue(forKey: id)
            let copy = RelayCopy(at: Date().timeIntervalSince1970, url: endpoint, tracked: tracked)
            if let i = ConfigStore.shared.config.pendingMessages.firstIndex(where: { $0.messageId == id }) {
                ConfigStore.shared.config.pendingMessages[i].relayStored = true
                ConfigStore.shared.config.pendingMessages[i].relayCopy = copy
                showOnRelay(id, true)
            } else if let i = ConfigStore.shared.config.pendingControls.firstIndex(where: { $0.recordId == id }) {
                ConfigStore.shared.config.pendingControls[i].relayStored = true
                ConfigStore.shared.config.pendingControls[i].relayCopy = copy
            }
            ConfigStore.shared.save()

        case .collected:
            // The recipient's client took it out of the mailbox. That is the
            // relay's word, not a receipt, so it is shown as sent and no more.
            NetLogger.info("Relay", "\(id) was already collected — no longer queued")
            if let msg = ConfigStore.shared.config.pendingMessages.first(where: { $0.messageId == id }) {
                dropPending(id, peer: msg.peerPublicKeyB64)
                updateStatus(MessageStatus.sent, forMessageId: id, peer: msg.peerPublicKeyB64)
                showOnRelay(id, true)
            }
            ConfigStore.shared.config.pendingControls.removeAll { $0.recordId == id }
            ConfigStore.shared.save()

        case .refused(let status):
            // The same bytes would be refused every 30 seconds for ever. It
            // stays queued for the LAN.
            NetLogger.warn("Relay", "store \(id) refused with HTTP \(status) — next try in a day")
            retry(in: 86_400)
        case .full:
            NetLogger.warn("Relay", "store \(id) — mailbox full, will retry")
            backOff(limit: 1800)
        case .unavailable:
            NetLogger.warn("Relay", "store \(id) not confirmed by Worker — will retry")
            backOff(limit: 300)
        }
    }

    /// Takes back "via relay" from copies that are gone: past the Worker's 72
    /// hours, or on a relay we no longer use. Time runs while the relay is off.
    private func expireRelayCopies(endpoint: String?) {
        let now = Date().timeIntervalSince1970
        // Queues from before copies were recorded: the send time is the
        // earliest it can have been stored.
        func expired(_ copy: RelayCopy?, madeAt: Double) -> RelayCopy? {
            let copy = copy ?? RelayCopy(at: madeAt, url: endpoint ?? "", tracked: false)
            return (endpoint != nil && copy.url != endpoint) || now - copy.at >= Self.relayCopyLifetime ? copy : nil
        }
        var changed = false
        for i in ConfigStore.shared.config.pendingMessages.indices {
            let msg = ConfigStore.shared.config.pendingMessages[i]
            guard msg.relayStored, let copy = expired(msg.relayCopy, madeAt: msg.timestamp) else { continue }
            NetLogger.info("Relay", "relay copy of \(msg.messageId) is gone and nobody confirmed it — queued again")
            ConfigStore.shared.config.pendingMessages[i].relayStored = false
            ConfigStore.shared.config.pendingMessages[i].relayCopy = copy
            showOnRelay(msg.messageId, false)
            changed = true
        }
        for i in ConfigStore.shared.config.pendingControls.indices {
            let control = ConfigStore.shared.config.pendingControls[i]
            guard control.relayStored, let copy = expired(control.relayCopy, madeAt: control.at) else { continue }
            ConfigStore.shared.config.pendingControls[i].relayStored = false
            ConfigStore.shared.config.pendingControls[i].relayCopy = copy
            changed = true
        }
        if changed { ConfigStore.shared.save() }
    }

    private func showOnRelay(_ messageId: String, _ stored: Bool) {
        HistoryStore.shared.markRelayDelivery(messageId: messageId, stored: stored)
        HistoryStore.shared.save()
        onDeliveryPathUpdate?(messageId, stored)
    }

    // MARK: - Private receive handlers

    private func handleText(_ pkt: TextPacket, fromIP ip: String) {
        // Decrypt FIRST. Opening under the claimed key is what proves who sent
        // it — after this, `pkt.senderPublicKeyB64` is an identity rather than
        // a claim, and it is the conversation the message belongs to. Checking
        // for a duplicate before this answered a forged packet naming a real
        // message id with a receipt, confirming to a stranger that we had it.
        let aad = Data(pkt.messageId.utf8)
        guard let plaintext = try? SessionCrypto.decryptFromPeer(
            myPrivate: KeyManager.shared.privateKey,
            peerPublicKeyB64: pkt.senderPublicKeyB64,
            nonceB64: pkt.nonce,
            ciphertextB64: pkt.ciphertext,
            aad: aad
        ) else { return }
        let peer = pkt.senderPublicKeyB64

        // Duplicate suppression: heartbeat-driven queue retries (and a sender
        // whose sent_receipt got lost) can legitimately re-send a message we
        // already have. Don't append it twice — but do re-acknowledge, because
        // a re-send means the sender never saw our first receipt. The ledger
        // knows the ones that have since been deleted here.
        if HistoryStore.shared.entries(forPeer: peer).contains(where: { $0.messageId == pkt.messageId })
            || DeliveredLedger.shared.contains(pkt.messageId, peer: peer) {
            NetLogger.info("Recv", "duplicate text msgId=\(pkt.messageId) peer=\(ip) — re-sending receipt only")
            sendReceipt(type: "sent_receipt", messageId: pkt.messageId, toPeerIP: ip)
            return
        }

        onPeerAddressProven?(peer, ip, pkt.sender)
        let text = MessageBody.received(String(data: plaintext, encoding: .utf8) ?? "")

        // If the packet didn't include a preview but we have the original in history, fill it in.
        var preview = MessageBody.receivedPreview(pkt.replyToPreview)
        var replyToSender = MessageBody.receivedPreview(pkt.replyToSender)
        // Saved with the message, so nothing but an id. The message itself is kept.
        let replyToId = pkt.replyToMessageId.flatMap { WireID.isValid($0) ? $0 : nil }
        if let replyId = replyToId, preview == nil {
            if let orig = HistoryStore.shared.entries(forPeer: peer).first(where: { $0.messageId == replyId }) {
                preview = Self.replyPreviewText(for: orig)
                replyToSender = orig.sender
            }
        }

        let entry = MessageEntry(
            sender: pkt.sender,
            text: text,
            incoming: true,
            timestamp: pkt.timestamp,
            messageId: pkt.messageId,
            status: "",
            readReceiptSent: false,
            replyToMessageId: replyToId,
            replyToPreview: preview,
            replyToSender: replyToSender
        )
        HistoryStore.shared.append(entry: entry, forPeer: peer)
        HistoryStore.shared.save()
        onMessageReceived?(peer, entry)

        // Emit typing=false and sent_receipt (delivered)
        showTyping(peer: peer, sender: pkt.sender, active: false)
        sendReceipt(type: "sent_receipt", messageId: pkt.messageId, toPeerIP: ip)
    }

    private func handleTyping(_ pkt: TypingPacket, fromIP ip: String) {
        guard let peer = claimedPeer(pkt.senderPublicKeyB64, fromIP: ip, "typing") else { return }
        showTyping(peer: peer, sender: pkt.sender, active: pkt.active)
    }

    /// typing=false is a packet like any other and can be lost — the sender
    /// quits, sleeps or leaves the network — so "typing…" also ends by itself.
    private func showTyping(peer: String, sender: String, active: Bool) {
        typingExpiries.removeValue(forKey: peer)?.cancel()
        onTypingUpdate?(peer, sender, active)
        guard active else { return }
        typingExpiries[peer] = Task { [weak self, typingExpiry] in
            try? await Task.sleep(for: .seconds(typingExpiry))
            guard !Task.isCancelled, let self else { return }
            self.typingExpiries.removeValue(forKey: peer)
            self.onTypingUpdate?(peer, sender, false)
        }
    }

    // Applies an inbound "delete for everyone" notice: marks the matching
    // history entry as deleted (clearing text and reply preview fields) and
    // notifies the UI so the in-memory copy is updated to match.
    private func handleDeleteMessage(_ pkt: ReceiptPacket, fromIP ip: String) {
        guard let peer = claimedPeer(pkt.senderPublicKeyB64, fromIP: ip, "delete_message") else { return }
        // Scoped to the sender's own conversation AND to its incoming messages:
        // a device can only withdraw what that same device said.
        guard HistoryStore.shared.markDeleted(messageId: pkt.messageId, peer: peer, requireIncoming: true) else {
            NetLogger.info("Delete", "ignored inbound delete msgId=\(pkt.messageId) peer=\(ip) — no deletable incoming message")
            rememberWithdrawn(pkt.messageId, peer: peer)
            return
        }
        onMessageDeleted?(peer, pkt.messageId)
    }

    /// A delete can overtake its message when they travel by different routes.
    /// Without this the message then arrived and stayed.
    private func rememberWithdrawn(_ messageId: String, peer: String) {
        guard WireID.isValid(messageId),
              !HistoryStore.shared.entries(forPeer: peer).contains(where: { $0.messageId == messageId })
        else { return }
        DeliveredLedger.shared.record([messageId], peer: peer)
    }

    // Applies an inbound edit: replaces the stored text of the peer's own
    // earlier message. HistoryStore.applyEdit enforces that only an *incoming*
    // entry can be rewritten — the peer knows the message_id of everything we
    // sent them, so an edit naming one of our outgoing messages is refused.
    private func handleEditMessage(_ pkt: TextPacket, fromIP ip: String) {
        let aad = Data(pkt.messageId.utf8)
        guard let plaintext = try? SessionCrypto.decryptFromPeer(
            myPrivate: KeyManager.shared.privateKey,
            peerPublicKeyB64: pkt.senderPublicKeyB64,
            nonceB64: pkt.nonce,
            ciphertextB64: pkt.ciphertext,
            aad: aad
        ) else {
            NetLogger.warn("Edit", "decrypt failed for inbound edit msgId=\(pkt.messageId) peer=\(ip)")
            return
        }
        let newText = MessageBody.received(String(data: plaintext, encoding: .utf8) ?? "")
        // Decrypted, so the key is proven: only this device's own conversation
        // is searched, and within it only its incoming messages.
        let peer = pkt.senderPublicKeyB64

        guard HistoryStore.shared.applyEdit(
            messageId: pkt.messageId,
            peer: peer,
            newText: newText,
            editedAt: pkt.timestamp,
            requireIncoming: true
        ) else {
            NetLogger.info("Edit", "ignored inbound edit msgId=\(pkt.messageId) peer=\(ip) — no editable incoming message")
            return
        }
        NetLogger.info("Recv", "edit_message applied msgId=\(pkt.messageId) peer=\(ip)")
        onMessageEdited?(peer, pkt.messageId, newText, pkt.timestamp)
    }

    /// Applies a relay control record. Routed through the same HistoryStore
    /// entry points as the LAN `edit_message` / `delete_message` packets, so the
    /// `requireIncoming` gate applies identically: a peer can only edit or
    /// delete their own messages, never ours.
    private func applyRelayControl(_ envelope: RelayControlEnvelope, peer: String) {
        switch envelope.op {
        case .edit:
            let editedAt = WireTimestamp.usable(envelope.at, else: Date().timeIntervalSince1970)
            guard let newText = envelope.text.map(MessageBody.received),
                  HistoryStore.shared.applyEdit(
                    messageId: envelope.target, peer: peer, newText: newText,
                    editedAt: editedAt, requireIncoming: true) else {
                NetLogger.info("Relay", "ignored relayed edit target=\(envelope.target) peer=\(peer.prefix(8)) — no editable incoming message")
                return
            }
            NetLogger.info("Relay", "applied relayed edit target=\(envelope.target) peer=\(peer.prefix(8))")
            onMessageEdited?(peer, envelope.target, newText, editedAt)

        case .delete:
            guard HistoryStore.shared.markDeleted(
                    messageId: envelope.target, peer: peer, requireIncoming: true) else {
                NetLogger.info("Relay", "ignored relayed delete target=\(envelope.target) peer=\(peer.prefix(8)) — no deletable incoming message")
                rememberWithdrawn(envelope.target, peer: peer)
                return
            }
            NetLogger.info("Relay", "applied relayed delete target=\(envelope.target) peer=\(peer.prefix(8))")
            onMessageDeleted?(peer, envelope.target)
        }
    }

    private func handleReceipt(_ pkt: ReceiptPacket, fromIP ip: String) {
        guard let peer = claimedPeer(pkt.senderPublicKeyB64, fromIP: ip, pkt.type) else { return }
        // sent_receipt = the peer has received the message (two grey ticks)
        // read_receipt = the peer has read it (two blue ticks)
        let status = pkt.type == "read_receipt" ? MessageStatus.read : MessageStatus.delivered
        // updateStatus is now rank-aware (see HistoryStore + MessageStatus): a
        // late "Sent" dispatch from the sender's own TCP-write completion
        // cannot regress this, and a "Delivered" cannot regress a prior "Read".
        updateStatus(status, forMessageId: pkt.messageId, peer: peer)
        // It has arrived, whichever way it went: stop re-sending it.
        dropPending(pkt.messageId, peer: peer)
    }

    // MARK: - Helpers

    private func updateStatus(_ status: String, forMessageId id: String, peer: String) {
        // Only notify the UI when the rank-aware HistoryStore actually applied
        // the change — otherwise the OnStatusUpdate listener would re-set the
        // status on its in-memory copy and the message would regress.
        guard HistoryStore.shared.updateStatus(status, forMessageId: id, peer: peer) else { return }
        HistoryStore.shared.save()
        onStatusUpdate?(peer, id, status)
    }

    // MARK: - Handle relay-delivered messages (from cloud Worker)

    /// Decrypts and processes a message that arrived via the cloud relay.
    /// The ciphertext was produced by the sender and is decoded here exactly
    /// like a normal LAN text packet. Call from AppModel after fetchPending().
    /// `ip` is only where to send the delivery receipt — the live address of
    /// the sender if they are on the LAN, empty if not. The message is filed
    /// under the sender's key, which decrypting it proves.
    func handleRelayMessage(_ msg: RelayPendingMessage, replyAddress ip: String) {
        // Decrypt first, as for a LAN packet: until then the id and the sender
        // are only claims, and "we already have that" would be said about a
        // record that is not the message at all.
        let aad = Data(msg.messageId.utf8)
        guard let plaintext = try? SessionCrypto.decryptFromPeer(
            myPrivate: KeyManager.shared.privateKey,
            peerPublicKeyB64: msg.senderPublicKeyB64,
            nonceB64: msg.nonceB64,
            ciphertextB64: msg.ciphertextB64,
            aad: aad
        ) else {
            // It will not decrypt next time either. Left there, it takes up the
            // mailbox and is downloaded every 30 seconds for three days.
            NetLogger.warn("Relay", "failed to decrypt relay message \(msg.messageId) — removing it from the mailbox")
            acknowledge(msg.ref, readable: false)
            return
        }

        // Global dedup: the same message may already have arrived over the LAN,
        // and history written before conversations were filed by key can hold
        // it under an address-named bucket this key's thread never reads. The
        // ledger holds the ones deleted here since.
        if HistoryStore.shared.containsMessageId(msg.messageId)
            || DeliveredLedger.shared.contains(msg.messageId, peer: msg.senderPublicKeyB64) {
            NetLogger.info("Relay", "duplicate relay msg \(msg.messageId) — already delivered, deleting from mailbox only")
            // The sender is still holding it, so it never saw a receipt.
            if !ip.isEmpty { sendReceipt(type: "sent_receipt", messageId: msg.messageId, toPeerIP: ip) }
            acknowledge(msg.ref)
            return
        }
        let text = String(data: plaintext, encoding: .utf8) ?? ""

        // A control record carries an edit or delete the sender made while we
        // were offline. It is never a chat message and must not become a bubble.
        let peer = msg.senderPublicKeyB64
        if let envelope = RelayControlEnvelope.decode(text) {
            applyRelayControl(envelope, peer: peer)
            // Applied or refused, the record is spent: leaving it would replay
            // on every poll until the Worker's 72-hour TTL expires it.
            acknowledge(msg.ref)
            return
        }

        let reply = RelayReply.open(msg)
        let entry = MessageEntry(
            sender: msg.senderUsername,
            text: MessageBody.received(text),
            incoming: true,
            // A record cannot be refused the way a packet is: the sender has
            // gone, and this is the only copy. Keep the message, date it now.
            timestamp: WireTimestamp.usable(msg.timestamp, else: Date().timeIntervalSince1970),
            messageId: msg.messageId,
            status: "",
            readReceiptSent: false,
            replyToMessageId: reply?.messageId,
            replyToPreview: reply?.preview,
            replyToSender: reply?.sender,
            deliveryPath: "relay"
        )
        HistoryStore.shared.append(entry: entry, forPeer: peer)
        HistoryStore.shared.save()
        onMessageReceived?(peer, entry)
        NetLogger.info("Relay", "delivered relay msg \(msg.messageId) from \(msg.senderUsername) peer=\(peer.prefix(8))")

        // Send sent_receipt so the sender sees "Delivered" for their relayed
        // message — only when they are on the LAN right now. There is no
        // longer a placeholder address to guard against: an empty one means
        // "not here".
        if !ip.isEmpty {
            sendReceipt(type: "sent_receipt", messageId: msg.messageId, toPeerIP: ip)
        }

        acknowledge(msg.ref)
    }

    /// Records that cannot be read at all; see `RelayFetch.malformed`.
    func discardRelayRecords(_ refs: [RelayRecordRef]) {
        for ref in refs { acknowledge(ref, readable: false) }
    }

    /// Deletes a record from our mailbox, once what it brought has reached the
    /// disk: the mailbox holds the only other copy. One request at a time, for
    /// the same reason uploads are.
    private func acknowledge(_ ref: RelayRecordRef, readable: Bool = true) {
        HistoryStore.shared.afterPendingSaves { saved in
            // Not on the disk: leave the record. The next poll brings it again,
            // recognises it, and tries once more.
            guard saved else { return }
            Task { @MainActor [weak self] in
                guard let self else { return }
                self.relayAcks.append((ref, readable))
                guard !self.relayAcking else { return }
                self.relayAcking = true
                while !self.relayAcks.isEmpty {
                    let next = self.relayAcks.removeFirst()
                    await self.relay.delete(next.ref, readable: next.readable)
                }
                self.relayAcking = false
            }
        }
    }

    // MARK: - Transport

    /// Fire and forget: typing and delivery receipts.
    private func sendJSON(_ dict: [String: Any], toIP ip: String) {
        // An empty address is a peer that is not on the LAN, and must fail
        // rather than reach `inet_addr("")` — which is 0.0.0.0, and connecting
        // to that reaches this machine's own listener.
        guard !ip.isEmpty, let frame = try? FrameCodec.encodeDict(dict) else { return }
        transport(ip, { frame }, { _ in })
    }

    nonisolated static func tcpTransport(
        _ ip: String, _ frame: @escaping @MainActor () -> Data?, _ done: @escaping @MainActor (Bool) -> Void
    ) {
        DispatchQueue.global(qos: .utility).async {
            let success = fireTCP(toIP: ip, port: tcpPort) {
                DispatchQueue.main.sync { MainActor.assumeIsolated { frame() } }
            }
            DispatchQueue.main.async { MainActor.assumeIsolated { done(success) } }
        }
    }

    nonisolated static func fireTCP(toIP: String, port: Int, frame makeFrame: () -> Data?) -> Bool {
        let fd = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP)
        guard fd >= 0 else { return false }
        defer { Darwin.close(fd) }
        SocketOptions.suppressSigpipe(fd)

        // 5-second send timeout — if a send stalls the background thread
        // returns promptly so the message can be queued for later delivery.
        var tv = timeval(tv_sec: 5, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_port = UInt16(port).bigEndian
        addr.sin_addr.s_addr = inet_addr(toIP)

        // Non-blocking connect with a 5-second poll timeout.
        // Darwin.connect() without a timeout can block for up to ~75 s when
        // the peer is offline — that's long enough for a user to close the
        // app before the message gets queued, losing it permanently.
        let origFlags = fcntl(fd, F_GETFL, 0)
        _ = fcntl(fd, F_SETFL, origFlags | O_NONBLOCK)
        let connectResult = withUnsafePointer(to: &addr) { ptr in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if connectResult != 0 {
            guard errno == EINPROGRESS else { return false }
            var pfd = pollfd()
            pfd.fd     = fd
            pfd.events = Int16(POLLOUT)
            guard Darwin.poll(&pfd, 1, 5_000) > 0 else { return false }
            var sockErr: Int32 = 0
            var errLen = socklen_t(MemoryLayout<Int32>.size)
            getsockopt(fd, SOL_SOCKET, SO_ERROR, &sockErr, &errLen)
            guard sockErr == 0 else { return false }
        }
        _ = fcntl(fd, F_SETFL, origFlags)  // restore blocking mode for send

        guard let frame = makeFrame() else { return false }
        var sent = 0
        while sent < frame.count {
            let n = frame.withUnsafeBytes { ptr in
                Darwin.send(fd, ptr.baseAddress!.advanced(by: sent), frame.count - sent, 0)
            }
            if n <= 0 { return false }
            sent += n
        }

        // Say we are done and wait for the peer to close as well, which it does
        // after reading the frame. Without that the next connection could be
        // read first, and messages sent in order would show up out of order;
        // and a peer that dropped us unread would count as delivered. Windows
        // has always done this. A peer that is merely slow still counts.
        Darwin.shutdown(fd, SHUT_WR)
        var closed = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
        guard Darwin.poll(&closed, 1, 1_000) > 0 else { return true }
        var byte: UInt8 = 0
        return Darwin.recv(fd, &byte, 1, 0) >= 0
    }
}
