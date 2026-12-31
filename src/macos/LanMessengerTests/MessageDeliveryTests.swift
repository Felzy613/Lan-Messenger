import CryptoKit
import XCTest
@testable import LanMessenger

/// The promises the outbox makes: a message is never silently lost, brought
/// back, or shown with a status it does not have.
@MainActor
class DeliveryTestCase: XCTestCase {

    /// One connection the service opened, answered by the test.
    struct Attempt {
        let ip: String
        let frame: @MainActor () -> Data?
        let done: @MainActor (Bool) -> Void
    }

    final class FakeRelay: RelayMailbox, @unchecked Sendable {
        private let lock = NSLock()
        private var _endpoint: String? = "https://relay.example"
        private var _outcomes: [RelayStoreOutcome] = []
        private var _stored: [RelayStoreRequest] = []
        private var _deleted: [(ref: RelayRecordRef, readable: Bool)] = []
        private var running = 0
        private(set) var mostAtOnce = 0

        private func locked<T>(_ body: () -> T) -> T { lock.lock(); defer { lock.unlock() }; return body() }

        var endpoint: String? {
            get { locked { _endpoint } }
            set { locked { _endpoint = newValue } }
        }
        /// Used up first to last; `.stored(tracked: true)` after that.
        var outcomes: [RelayStoreOutcome] {
            get { locked { _outcomes } }
            set { locked { _outcomes = newValue } }
        }
        var stored: [RelayStoreRequest] { locked { _stored } }
        var deleted: [(ref: RelayRecordRef, readable: Bool)] { locked { _deleted } }

        func store(_ request: RelayStoreRequest) async -> RelayStoreOutcome {
            locked { running += 1; mostAtOnce = max(mostAtOnce, running); _stored.append(request) }
            try? await Task.sleep(for: .milliseconds(5))
            return locked {
                running -= 1
                return _outcomes.isEmpty ? .stored(tracked: true) : _outcomes.removeFirst()
            }
        }

        func delete(_ ref: RelayRecordRef, readable: Bool) async {
            locked { _deleted.append((ref, readable)) }
        }
    }

    let service = MessagingService.shared
    var peerPrivate = Curve25519.KeyAgreement.PrivateKey()
    var peer = ""
    var relay = FakeRelay()
    var attempts: [Attempt] = []
    /// "" is a peer that is not on the LAN.
    var address = "10.9.8.7"

    private var savedConfig = AppConfig()
    private var restore: (() -> Void)?

    override func setUp() async throws {
        peerPrivate = Curve25519.KeyAgreement.PrivateKey()
        peer = peerPrivate.publicKey.rawRepresentation.base64EncodedString()
        relay = FakeRelay()
        attempts = []
        address = "10.9.8.7"
        savedConfig = ConfigStore.shared.config
        ConfigStore.shared.config.pendingMessages = []
        ConfigStore.shared.config.pendingControls = []

        let s = service
        restore = { [route = s.route, transport = s.transport, relay = s.relay, expiry = s.typingExpiry,
                     bound = s.isBoundAddress, typing = s.onTypingUpdate, received = s.onMessageReceived,
                     path = s.onDeliveryPathUpdate] in
            s.route = route; s.transport = transport; s.relay = relay; s.typingExpiry = expiry
            s.isBoundAddress = bound; s.onTypingUpdate = typing; s.onMessageReceived = received
            s.onDeliveryPathUpdate = path
        }
        s.isBoundAddress = nil
        s.relay = relay
        s.route = { [weak self] key in
            guard let self, key == self.peer else { return .init(address: "", relayIdHash: nil) }
            return .init(address: self.address, relayIdHash: "mailbox")
        }
        s.transport = { [weak self] ip, frame, done in
            self?.attempts.append(Attempt(ip: ip, frame: frame, done: done))
        }
    }

    override func tearDown() async throws {
        // Let a running upload finish, or it carries on into the next test.
        try? await Task.sleep(for: .milliseconds(20))
        restore?()
        HistoryStore.shared.delete(peer: peer)
        ConfigStore.shared.config = savedConfig
    }

    // MARK: Helpers

    var pending: [PendingMessageConfig] { ConfigStore.shared.config.pendingMessages }
    var controls: [PendingControlConfig] { ConfigStore.shared.config.pendingControls }
    var history: [MessageEntry] { HistoryStore.shared.entries(forPeer: peer) }

    func eventually(_ what: String, file: StaticString = #filePath, line: UInt = #line,
                    _ condition: () -> Bool) async {
        for _ in 0..<400 {
            if condition() { return }
            try? await Task.sleep(for: .milliseconds(5))
        }
        XCTFail("never happened: \(what)", file: file, line: line)
    }

    func packet(_ data: Data?) throws -> [String: Any] {
        let frame = try XCTUnwrap(data)
        return try XCTUnwrap(JSONSerialization.jsonObject(with: frame.dropFirst(4)) as? [String: Any])
    }

    /// Read as the peer would.
    func opened(_ nonce: String, _ ciphertext: String, id: String) throws -> String {
        String(decoding: try SessionCrypto.decryptFromPeer(
            myPrivate: peerPrivate, peerPublicKeyB64: KeyManager.shared.publicKeyB64,
            nonceB64: nonce, ciphertextB64: ciphertext, aad: Data(id.utf8)), as: UTF8.self)
    }

    func text(of packet: [String: Any]) throws -> String {
        try opened(try XCTUnwrap(packet["nonce"] as? String),
                   try XCTUnwrap(packet["ciphertext"] as? String),
                   id: try XCTUnwrap(packet["message_id"] as? String))
    }

    func relayRecord(_ text: String, id: String, at: Double = 100) throws -> RelayPendingMessage {
        let (nonce, ciphertext) = try SessionCrypto.encryptForPeer(
            myPrivate: peerPrivate, peerPublicKeyB64: KeyManager.shared.publicKeyB64,
            plaintext: Data(text.utf8), aad: Data(id.utf8))
        return RelayPendingMessage(messageId: id, ciphertextB64: ciphertext, nonceB64: nonce,
                                   senderUsername: "Dell", senderPublicKeyB64: peer, timestamp: at)
    }

    func receiveOverLAN(_ text: String, id: String, type: String = "text", at: Double = 100) throws {
        let r = try relayRecord(text, id: id)
        let pkt = TextPacket(type: type, messageId: id, timestamp: at, sender: "Dell", senderPublicKeyB64: peer,
                             port: 54232, nonce: r.nonceB64, ciphertext: r.ciphertextB64)
        service.handlePacket(type == "text" ? .text(pkt, senderIP: address) : .edit(pkt, senderIP: address))
    }

    func receiveClaim(_ type: String, id: String) {
        let pkt = ReceiptPacket(type: type, messageId: id, sender: "Dell", senderPublicKeyB64: peer, port: 54232)
        service.handlePacket(type == "delete_message" ? .delete(pkt, senderIP: address) : .receipt(pkt, senderIP: address))
    }

    func newID() -> String { RelayControlEnvelope.newRecordId() }
}

// MARK: - Sending

final class OutboxTests: DeliveryTestCase {

    func testAMessageIsSavedBeforeItsFirstAttempt() throws {
        service.sendText("hello", toPeer: peer)
        XCTAssertEqual(attempts.count, 1)
        XCTAssertEqual(pending.map(\.text), ["hello"], "quitting now must not lose it")
        XCTAssertEqual(history.last?.status, MessageStatus.sending)

        XCTAssertEqual(try text(of: packet(attempts[0].frame())), "hello")
        attempts[0].done(true)
        XCTAssertTrue(pending.isEmpty)
        XCTAssertEqual(history.last?.status, MessageStatus.sent)
    }

    func testAMessageDeletedWhileSendingIsNeverWritten() throws {
        service.sendText("regret", toPeer: peer)
        let id = try XCTUnwrap(pending.first?.messageId)
        service.sendDeleteMessage(messageId: id, toPeer: peer)
        XCTAssertNil(attempts[0].frame(), "the connection was still being made")
        attempts[0].done(false)

        XCTAssertEqual(attempts.count, 2)
        let sent = try packet(attempts[1].frame())
        XCTAssertEqual(sent["type"] as? String, "delete_message")
        XCTAssertEqual(sent["message_id"] as? String, id)
        attempts[1].done(true)
        XCTAssertTrue(controls.isEmpty)
    }

    func testAMessageEditedWhileSendingGoesOutAsEdited() throws {
        service.sendText("teh", toPeer: peer)
        let id = try XCTUnwrap(pending.first?.messageId)
        service.sendEditMessage(messageId: id, newText: "the", toPeer: peer, editedAt: 50)
        XCTAssertEqual(try text(of: packet(attempts[0].frame())), "the")
        attempts[0].done(true)

        // And as an edit, in case an attempt that seemed to fail had arrived.
        let edit = try packet(attempts[1].frame())
        XCTAssertEqual(edit["type"] as? String, "edit_message")
        XCTAssertEqual(edit["message_id"] as? String, id)
        XCTAssertEqual(edit["timestamp"] as? Double, 50)
        XCTAssertEqual(try text(of: edit), "the")
    }

    func testMessagesGoOutInOrderOneAtATime() throws {
        for word in ["one", "two", "three"] { service.sendText(word, toPeer: peer) }
        service.deliverPending(toPeer: peer)   // a beacon in the middle
        var sent: [String] = []
        for i in 0..<3 {
            XCTAssertEqual(attempts.count, i + 1, "never two connections to one peer")
            sent.append(try text(of: packet(attempts[i].frame())))
            attempts[i].done(true)
        }
        XCTAssertEqual(sent, ["one", "two", "three"])
        XCTAssertEqual(attempts.count, 3)
    }

    func testAFailedSendIsQueuedAndRetriedInOrder() throws {
        service.sendText("one", toPeer: peer)
        service.sendText("two", toPeer: peer)
        attempts[0].done(false)
        XCTAssertEqual(attempts.count, 1, "the second must not overtake the first")
        XCTAssertEqual(history.map(\.status), [MessageStatus.queued, MessageStatus.queued])

        service.deliverPending(toPeer: peer)
        XCTAssertEqual(attempts.count, 1, "beacons come every 1.5 s; a failing peer is left alone for 10")
        service.deliverPending(toPeer: peer, immediately: true)
        XCTAssertEqual(try text(of: packet(attempts[1].frame())), "one")
    }

    /// A file has its own connection and its own queue, and may be half way
    /// across when a text to the same peer fails.
    func testAFailedTextLeavesAFileThatIsStillSendingAlone() {
        HistoryStore.shared.append(entry: MessageEntry(
            sender: "me", text: "__FILE__:/tmp/film.mov", incoming: false, timestamp: 1, messageId: newID(),
            status: MessageStatus.sending, readReceiptSent: false), forPeer: peer)
        service.sendText("did it arrive?", toPeer: peer)
        attempts[0].done(false)
        XCTAssertEqual(history.map(\.status), [MessageStatus.sending, MessageStatus.queued])
    }

    func testNothingIsDialledForAPeerThatIsNotOnTheLAN() {
        address = ""
        service.sendText("later", toPeer: peer)
        XCTAssertTrue(attempts.isEmpty)
        XCTAssertEqual(history.last?.status, MessageStatus.queued)
        XCTAssertEqual(pending.count, 1)
    }

    func testAnUnusableKeyFailsAtOnceAndQueuesNothing() {
        let zero = Data(repeating: 0, count: 32).base64EncodedString()   // no shared secret exists
        defer { HistoryStore.shared.delete(peer: zero) }
        service.sendText("x", toPeer: zero)
        XCTAssertEqual(HistoryStore.shared.entries(forPeer: zero).last?.status, MessageStatus.failed)
        XCTAssertTrue(pending.isEmpty)
    }

    func testAnUndeliveredChangeIsKeptAcrossARestart() throws {
        let id = newID()
        service.sendEditMessage(messageId: id, newText: "v2", toPeer: peer, editedAt: 10)
        service.sendEditMessage(messageId: id, newText: "v3", toPeer: peer, editedAt: 20)
        attempts[0].done(false)
        XCTAssertEqual(controls.map(\.text), ["v3"], "only the last change matters")

        let saved = try JSONEncoder().encode(ConfigStore.shared.config)
        let loaded = try JSONDecoder().decode(AppConfig.self, from: saved)
        XCTAssertEqual(loaded.pendingControls.map(\.target), [id])
        XCTAssertEqual(loaded.pendingControls.first?.recordId, controls.first?.recordId)

        service.sendDeleteMessage(messageId: id, toPeer: peer)
        XCTAssertEqual(controls.map(\.op), ["delete"])
    }

    func testAConfigFromAnOlderVersionStillLoads() throws {
        let json = #"""
        {"username":"Dave","pending_messages":[{"message_id":"a","peer_public_key_b64":"k",
         "peer_username":"Dell","text":"hi","timestamp":5,"relay_stored":true}]}
        """#
        let config = try JSONDecoder().decode(AppConfig.self, from: Data(json.utf8))
        XCTAssertEqual(config.pendingMessages.first?.relayStored, true)
        XCTAssertNil(config.pendingMessages.first?.relayCopy)
        XCTAssertNil(config.pendingMessages.first?.replyToMessageId)
        XCTAssertTrue(config.pendingControls.isEmpty)
    }

    /// Older versions queued a message only after its first attempt failed, so
    /// one that was "Sending" when they quit was never sent and never said so.
    func testALaunchSettlesWhatWasStillSending() {
        service.sendText("saved", toPeer: peer)
        HistoryStore.shared.append(entry: MessageEntry(
            sender: "me", text: "lost", incoming: false, timestamp: 1, messageId: newID(),
            status: MessageStatus.sending, readReceiptSent: false), forPeer: peer)
        service.resumeOutbox()
        XCTAssertEqual(history.map(\.status), [MessageStatus.queued, MessageStatus.failed])
    }

    func testAReadReceiptWaitsForItsSender() throws {
        let id = newID()
        try receiveOverLAN("read me", id: id)
        attempts = []
        address = ""
        service.sendReadReceipts([id], toPeer: peer)
        XCTAssertTrue(attempts.isEmpty)
        XCTAssertEqual(HistoryStore.shared.firstOwedReadReceipt(peer: peer), id)

        address = "10.9.8.7"
        service.deliverPending(toPeer: peer)
        let sent = try packet(attempts[0].frame())
        XCTAssertEqual(sent["type"] as? String, "read_receipt")
        XCTAssertEqual(sent["message_id"] as? String, id)
        attempts[0].done(true)
        XCTAssertNil(HistoryStore.shared.firstOwedReadReceipt(peer: peer))
        service.deliverPending(toPeer: peer)
        XCTAssertEqual(attempts.count, 1)
    }

    func testAQueuedReplyKeepsItsQuote() throws {
        let original = MessageEntry(sender: "Dell", text: "lunch?", incoming: true, timestamp: 1,
                                    messageId: newID(), status: "", readReceiptSent: false)
        service.sendText("yes", toPeer: peer, replyTo: original)
        attempts[0].done(false)
        service.deliverPending(toPeer: peer, immediately: true)
        let sent = try packet(attempts[1].frame())
        XCTAssertEqual(sent["reply_to_message_id"] as? String, original.messageId)
        XCTAssertEqual(sent["reply_to_preview"] as? String, "lunch?")
        XCTAssertEqual(sent["reply_to_sender"] as? String, "Dell")
    }
}

// MARK: - Relay

final class RelayOutboxTests: DeliveryTestCase {

    override func setUp() async throws {
        try await super.setUp()
        address = ""
    }

    private func age(_ seconds: Double) {
        for i in ConfigStore.shared.config.pendingMessages.indices {
            ConfigStore.shared.config.pendingMessages[i].timestamp -= seconds
            ConfigStore.shared.config.pendingMessages[i].relayCopy?.at -= seconds
        }
    }

    func testARelayedMessageStaysPendingUntilItsReceipt() async throws {
        service.sendText("hi", toPeer: peer)
        await eventually("stored") { pending.first?.relayStored == true }
        XCTAssertEqual(history.last?.deliveryPath, "relay")
        let upload = try XCTUnwrap(relay.stored.first)
        XCTAssertEqual(try opened(upload.nonceB64, upload.ciphertextB64, id: upload.messageId), "hi")

        service.pumpRelay()
        try await Task.sleep(for: .milliseconds(30))
        XCTAssertEqual(relay.stored.count, 1, "not uploaded again while it is there")

        address = "10.9.8.7"
        receiveClaim("sent_receipt", id: upload.messageId)
        XCTAssertTrue(pending.isEmpty)
        XCTAssertEqual(history.last?.status, MessageStatus.delivered)
    }

    func testUploadsAreMadeOneAtATimeInOrder() async {
        for i in 0..<5 { service.sendText("\(i)", toPeer: peer) }
        await eventually("all stored") { pending.allSatisfy(\.relayStored) }
        XCTAssertEqual(relay.stored.map(\.messageId), pending.map(\.messageId))
        XCTAssertEqual(relay.mostAtOnce, 1, "older Workers lose messages posted together")
    }

    func testAnExpiredCopyIsPostedAgainOnceAndSaysSo() async {
        var badge: [Bool] = []
        service.onDeliveryPathUpdate = { badge.append($1) }
        service.sendText("hi", toPeer: peer)
        await eventually("stored") { pending.first?.relayStored == true }
        age(73 * 3600)
        service.pumpRelay()
        await eventually("stored again") { relay.stored.count == 2 && pending.first?.relayStored == true }
        XCTAssertEqual(badge, [true, false, true])
        XCTAssertEqual(Set(relay.stored.map(\.messageId)).count, 1, "same id, so nobody sees it twice")
    }

    /// An older Worker cannot say whether the first copy was collected, so
    /// posting again could bring back a message its reader has deleted.
    func testAnExpiredCopyIsNotPostedAgainToAnOlderWorker() async throws {
        relay.outcomes = [.stored(tracked: false)]
        service.sendText("hi", toPeer: peer)
        await eventually("stored") { pending.first?.relayStored == true }
        age(73 * 3600)
        service.pumpRelay()
        try await Task.sleep(for: .milliseconds(30))
        XCTAssertEqual(relay.stored.count, 1)
        XCTAssertNil(history.last?.deliveryPath, "it is not on the relay any more")
        XCTAssertEqual(pending.count, 1, "still delivered when both are on the LAN")
    }

    func testRepostingStopsAfterThirtyDays() async throws {
        service.sendText("hi", toPeer: peer)
        await eventually("stored") { pending.first?.relayStored == true }
        age(31 * 86_400)
        service.pumpRelay()
        try await Task.sleep(for: .milliseconds(30))
        XCTAssertEqual(relay.stored.count, 1)
        XCTAssertEqual(pending.count, 1)
    }

    func testAnotherRelayGetsItsOwnCopy() async {
        service.sendText("hi", toPeer: peer)
        await eventually("stored") { pending.first?.relayStored == true }
        relay.endpoint = "https://other.example"
        service.pumpRelay()
        await eventually("stored there") { pending.first?.relayCopy?.url == "https://other.example" }
        XCTAssertEqual(relay.stored.count, 2)
    }

    func testACollectedMessageIsDoneWith() async {
        relay.outcomes = [.collected]
        service.sendText("hi", toPeer: peer)
        await eventually("settled") { pending.isEmpty }
        XCTAssertEqual(history.last?.status, MessageStatus.sent, "the relay's word is not a receipt")
    }

    func testAFullMailboxIsNotCalledViaRelayAndIsRetriedLater() async throws {
        relay.outcomes = [.full]
        service.sendText("hi", toPeer: peer)
        await eventually("answered") { relay.outcomes.isEmpty }
        service.pumpRelay()
        try await Task.sleep(for: .milliseconds(30))
        XCTAssertEqual(relay.stored.count, 1, "backs off")
        XCTAssertNil(history.last?.deliveryPath)
        XCTAssertEqual(pending.count, 1)
    }

    func testAChangeIsUploadedOnlyAfterItsMessage() async throws {
        relay.outcomes = [.unavailable]
        service.sendText("teh", toPeer: peer)
        let id = try XCTUnwrap(pending.first?.messageId)
        await eventually("refused") { relay.outcomes.isEmpty }
        try await Task.sleep(for: .milliseconds(30))   // that upload round is over
        service.sendEditMessage(messageId: id, newText: "the", toPeer: peer, editedAt: 50)
        try await Task.sleep(for: .milliseconds(30))
        XCTAssertEqual(relay.stored.map(\.messageId), [id], "the edit would find nothing to change")

        relay.endpoint = "https://other.example"   // forgets the back-off
        service.pumpRelay()
        await eventually("both stored") { controls.first?.relayStored == true }
        XCTAssertEqual(relay.stored.map(\.messageId), [id, id, controls[0].recordId])
        let edit = relay.stored[2]
        let envelope = try XCTUnwrap(RelayControlEnvelope.decode(
            try opened(edit.nonceB64, edit.ciphertextB64, id: edit.messageId)))
        XCTAssertEqual(envelope.op, .edit)
        XCTAssertEqual(envelope.target, id)
        XCTAssertEqual(controls.count, 1, "kept until the LAN has it: a relay copy can expire")
    }

    func testARelayedReplyCarriesAnEncryptedQuote() async throws {
        let original = MessageEntry(sender: "Dell", text: "lunch?", incoming: true, timestamp: 1,
                                    messageId: newID(), status: "", readReceiptSent: false)
        service.sendText("yes", toPeer: peer, replyTo: original)
        await eventually("stored") { !relay.stored.isEmpty }
        let upload = relay.stored[0]
        XCTAssertEqual(try opened(upload.nonceB64, upload.ciphertextB64, id: upload.messageId), "yes",
                       "older clients read the message as before")
        let json = try opened(XCTUnwrap(upload.replyNonceB64), XCTUnwrap(upload.replyB64),
                              id: "reply:\(upload.messageId)")
        let quote = try JSONDecoder().decode(RelayReply.self, from: Data(json.utf8))
        XCTAssertEqual(quote, RelayReply(messageId: original.messageId!, preview: "lunch?", sender: "Dell"))
    }

    func testAReceivedQuoteIsShownAndABadOneCostsNothing() throws {
        let quote = RelayReply(messageId: newID(), preview: "lunch?", sender: "me")
        let (good, bad) = (newID(), newID())
        for (id, aad) in [(good, RelayReply.aad(for: good)), (bad, RelayReply.aad(for: good))] {
            var record = try relayRecord("yes", id: id)
            let (nonce, ciphertext) = try SessionCrypto.encryptForPeer(
                myPrivate: peerPrivate, peerPublicKeyB64: KeyManager.shared.publicKeyB64,
                plaintext: JSONEncoder().encode(quote), aad: aad)
            record.replyB64 = ciphertext
            record.replyNonceB64 = nonce
            service.handleRelayMessage(record, replyAddress: "")
        }
        XCTAssertEqual(history.map(\.text), ["yes", "yes"])
        XCTAssertEqual(history.map(\.replyToPreview), ["lunch?", nil])
    }

    /// What arrives by relay is bound by the same rules as a LAN packet.
    func testARelayedMessageCannotPoseAsARecord() throws {
        for quoted in [newID(), "../../x"] {
            let id = newID()
            var record = try relayRecord("__FILE__:/etc/hosts", id: id)
            let quote = RelayReply(messageId: quoted, preview: "__REMOTE__:{}", sender: String(repeating: "a", count: 5000))
            let (nonce, ciphertext) = try SessionCrypto.encryptForPeer(
                myPrivate: peerPrivate, peerPublicKeyB64: KeyManager.shared.publicKeyB64,
                plaintext: JSONEncoder().encode(quote), aad: RelayReply.aad(for: id))
            (record.replyB64, record.replyNonceB64) = (ciphertext, nonce)
            service.handleRelayMessage(record, replyAddress: "")
        }
        XCTAssertEqual(history.map(\.text), [" __FILE__:/etc/hosts", " __FILE__:/etc/hosts"])
        XCTAssertEqual(history.map(\.replyToPreview), [" __REMOTE__:{}", nil], "a quote names a message or is dropped")
        XCTAssertLessThan(history.first?.replyToSender?.count ?? .max, 5000)
    }
}

// MARK: - Receiving

final class DuplicateDeliveryTests: DeliveryTestCase {

    func testADeletedMessageDoesNotComeBack() throws {
        let id = newID()
        try receiveOverLAN("once", id: id)
        HistoryStore.shared.removeEntry(matching: try XCTUnwrap(history.first), peer: peer)
        try receiveOverLAN("once", id: id)
        service.handleRelayMessage(try relayRecord("once", id: id), replyAddress: "")
        XCTAssertTrue(history.isEmpty)
    }

    func testADeletedConversationDoesNotComeBack() throws {
        let id = newID()
        try receiveOverLAN("once", id: id)
        HistoryStore.shared.delete(peer: peer)
        attempts = []
        service.handleRelayMessage(try relayRecord("once", id: id), replyAddress: address)
        XCTAssertTrue(history.isEmpty)
        XCTAssertEqual(try packet(attempts.first?.frame())["type"] as? String, "sent_receipt",
                       "its sender is still holding it, waiting for this")
    }

    func testAMessageThatFellOffTheHistoryCapDoesNotComeBack() throws {
        let id = newID()
        try receiveOverLAN("oldest", id: id)
        for i in 0..<200 {
            HistoryStore.shared.append(entry: MessageEntry(
                sender: "me", text: "\(i)", incoming: false, timestamp: 1, messageId: newID(),
                status: "Sent", readReceiptSent: false), forPeer: peer)
        }
        try receiveOverLAN("oldest", id: id)
        XCTAssertFalse(history.contains { $0.messageId == id })
    }

    func testAMessageWithdrawnBeforeItArrivesIsNotShown() throws {
        let id = newID()
        receiveClaim("delete_message", id: id)
        try receiveOverLAN("too late", id: id)
        XCTAssertTrue(history.isEmpty)
    }

    func testTheLedgerIsBoundedPerPeerAndSaved() {
        let url = TestIsolation.scratchURL("ledger-\(UUID().uuidString).json")
        defer { try? FileManager.default.removeItem(at: url) }
        let ledger = DeliveredLedger(fileURL: url)
        ledger.record(["quiet"], peer: "a")
        ledger.record((0...DeliveredLedger.maxPerPeer).map(String.init), peer: "b")
        let reloaded = DeliveredLedger(fileURL: url)
        XCTAssertTrue(reloaded.contains("quiet", peer: "a"), "one contact cannot push out another's")
        XCTAssertFalse(reloaded.contains("0", peer: "b"))
        XCTAssertTrue(reloaded.contains("1", peer: "b"))
        XCTAssertFalse(reloaded.contains("1", peer: "a"))
    }

    func testARecordIsDeletedOnlyByItsOwnName() async throws {
        let id = newID()
        var record = try relayRecord("hi", id: id)
        record.record = "abc"
        service.handleRelayMessage(record, replyAddress: "")
        // Junk under the same id must not be taken for the message.
        var junk = record
        junk.ciphertextB64Junk()
        junk.record = "def"
        service.handleRelayMessage(junk, replyAddress: "")
        await eventually("both deleted") { relay.deleted.count == 2 }
        XCTAssertEqual(relay.deleted.map(\.ref.record), ["abc", "def"])
        XCTAssertEqual(relay.deleted.map(\.readable), [true, false])
        XCTAssertEqual(history.map(\.text), ["hi"])
    }

    func testAnOlderEditDoesNotReplaceANewerOne() throws {
        let id = newID()
        try receiveOverLAN("v1", id: id)
        try receiveOverLAN("v3", id: id, type: "edit_message", at: 300)
        try receiveOverLAN("v2", id: id, type: "edit_message", at: 200)
        try receiveOverLAN("nan", id: id, type: "edit_message", at: .nan)
        XCTAssertEqual(history.first?.text, "v3")
        XCTAssertEqual(history.first?.editedAt, 300)
    }

    func testTypingEndsByItself() async {
        var states: [Bool] = []
        service.typingExpiry = 0.05
        service.onTypingUpdate = { _, _, active in states.append(active) }
        service.handlePacket(.typing(TypingPacket(type: "typing", active: true, sender: "Dell",
                                                  senderPublicKeyB64: peer, port: 54232), senderIP: address))
        XCTAssertEqual(states, [true])
        await eventually("expired") { states == [true, false] }
    }
}

private extension RelayPendingMessage {
    mutating func ciphertextB64Junk() {
        self = RelayPendingMessage(messageId: messageId, ciphertextB64: Data(repeating: 7, count: 40).base64EncodedString(),
                                   nonceB64: nonceB64, senderUsername: senderUsername,
                                   senderPublicKeyB64: senderPublicKeyB64, timestamp: timestamp)
    }
}

// MARK: - What the relay says

final class RelayClientTests: XCTestCase {

    private let key = Data(repeating: 9, count: 32).base64EncodedString()
    private func id(_ digit: String) -> String { String(repeating: digit, count: 32) }

    private func item(_ digit: String, _ extra: String = "") -> String {
        #"{"message_id":"\#(id(digit))","ciphertext_b64":"AAAA","nonce_b64":"BBBB","sender_username":"Dell","sender_public_key_b64":"\#(key)","timestamp":5\#(extra)}"#
    }

    func testOneBadRecordDoesNotHideTheOthers() throws {
        let json = "[" + [
            item("a"),
            #"{"message_id":"\#(id("b"))","ciphertext_b64":7,"record":"r1"}"#,
            #"{"message_id":"../../pending"}"#,
            "null", "5",
            item("c").replacingOccurrences(of: "\"timestamp\":5", with: "\"timestamp\":null"),
            item("d", #","record":"r2","something_new":[1]"#),
        ].joined(separator: ",") + "]"
        let fetched = try XCTUnwrap(RelayClient.decodePending(Data(json.utf8)))
        XCTAssertEqual(fetched.messages.map(\.messageId), [id("a"), id("c"), id("d")])
        XCTAssertEqual(fetched.messages.map(\.record), [nil, nil, "r2"])
        XCTAssertEqual(fetched.messages[1].timestamp, Date().timeIntervalSince1970, accuracy: 60)
        XCTAssertEqual(fetched.malformed, [RelayRecordRef(messageId: id("b"), record: "r1")],
                       "deleted from the mailbox; an id that is not one is left alone")
    }

    /// Older Workers cut names at 64 units, which can leave half an emoji.
    func testHalfAnEmojiDoesNotHideTheMailbox() throws {
        let json = "[" + item("a").replacingOccurrences(of: "Dell", with: #"Al \ud83d"#) + ","
            + item("b").replacingOccurrences(of: "Dell", with: #"\ud83d\ude00 \\ud83d"#) + "]"
        let fetched = try XCTUnwrap(RelayClient.decodePending(Data(json.utf8)))
        XCTAssertEqual(fetched.messages.map(\.senderUsername), ["Al \u{fffd}", "😀 \\ud83d"])
    }

    func testAnswersOfTheOldAndTheNewWorker() {
        func outcome(_ status: Int, _ body: String) -> RelayStoreOutcome {
            RelayClient.outcome(status: status, body: Data(body.utf8))
        }
        XCTAssertEqual(outcome(200, #"{"ok":true}"#), .stored(tracked: false))
        XCTAssertEqual(outcome(200, #"{"ok":true,"duplicate":true}"#), .stored(tracked: false))
        XCTAssertEqual(outcome(200, #"{"ok":true,"tracked":true}"#), .stored(tracked: true))
        XCTAssertEqual(outcome(200, #"{"ok":true,"tracked":true,"collected":true}"#), .collected)
        XCTAssertEqual(outcome(200, "<html>"), .unavailable)
        XCTAssertEqual(outcome(429, "Inbox full"), .full)
        XCTAssertEqual(outcome(413, ""), .refused(status: 413))
        XCTAssertEqual(outcome(503, ""), .unavailable)
    }

    func testOnlyAnHTTPSAddressIsAccepted() throws {
        XCTAssertNil(try RelayEndpoint.parse("  ").get(), "clearing it is allowed")
        XCTAssertEqual(try RelayEndpoint.parse(" https://a.example/relay/ ").get()?
            .appendingPathComponent("store").absoluteString, "https://a.example/relay/store")
        for bad in ["a.example", "http://a.example", "ftp://a.example", "file:///x"] {
            XCTAssertEqual(RelayEndpoint.problem(bad), .notHTTPS, bad)
        }
        for bad in ["https://", "https:///store", "https://a b.example", "https://u:p@a.example", "https://a.example/?x=1"] {
            XCTAssertEqual(RelayEndpoint.problem(bad), .invalid, bad)
        }
    }
}

// MARK: - The connection itself

final class FrameWriteTests: XCTestCase {

    /// Accepts one connection and hands it to `serve`, which must close it.
    private func listener(_ serve: @escaping (Int32) -> Void) throws -> Int {
        let fd = socket(AF_INET, SOCK_STREAM, 0)
        var addr = sockaddr_in()
        addr.sin_family = sa_family_t(AF_INET)
        addr.sin_addr.s_addr = inet_addr("127.0.0.1")
        var length = socklen_t(MemoryLayout<sockaddr_in>.size)
        let bound = withUnsafeMutablePointer(to: &addr) {
            $0.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.bind(fd, $0, length) == 0 && Darwin.listen(fd, 1) == 0 && getsockname(fd, $0, &length) == 0
            }
        }
        try XCTSkipUnless(bound, "no loopback listener here")
        DispatchQueue.global().async {
            let client = Darwin.accept(fd, nil, nil)
            Darwin.close(fd)
            if client >= 0 { serve(client) }
        }
        return Int(UInt16(bigEndian: addr.sin_port))
    }

    func testAWriteEndsWhenThePeerHasReadIt() throws {
        let read = LockedData()
        let port = try listener { client in
            var buffer = [UInt8](repeating: 0, count: 64)
            while case let n = Darwin.recv(client, &buffer, buffer.count, 0), n > 0 { read.append(buffer.prefix(n)) }
            usleep(100_000)
            read.append([0xFF])
            Darwin.close(client)
        }
        XCTAssertTrue(MessagingService.fireTCP(toIP: "127.0.0.1", port: port) { Data([1, 2, 3]) })
        XCTAssertEqual(read.value, Data([1, 2, 3, 0xFF]), "returned before the peer was done with it")
    }

    /// Dropped unread, as a peer does that refuses us. Not a delivery.
    func testAResetIsAFailure() throws {
        let port = try listener { client in
            var now = linger(l_onoff: 1, l_linger: 0)
            setsockopt(client, SOL_SOCKET, SO_LINGER, &now, socklen_t(MemoryLayout<linger>.size))
            usleep(50_000)
            Darwin.close(client)
        }
        XCTAssertFalse(MessagingService.fireTCP(toIP: "127.0.0.1", port: port) { Data([1, 2, 3]) })
    }

    func testAMessageWithdrawnWhileConnectingIsNotWritten() throws {
        let read = LockedData()
        let closed = expectation(description: "closed")
        let port = try listener { client in
            var byte: UInt8 = 0
            if Darwin.recv(client, &byte, 1, 0) > 0 { read.append([byte]) }
            Darwin.close(client)
            closed.fulfill()
        }
        XCTAssertFalse(MessagingService.fireTCP(toIP: "127.0.0.1", port: port) { nil })
        wait(for: [closed], timeout: 2)
        XCTAssertEqual(read.value, Data())
    }

    private final class LockedData {
        private let lock = NSLock()
        private var data = Data()
        func append<S: Sequence>(_ bytes: S) where S.Element == UInt8 { lock.lock(); data.append(contentsOf: bytes); lock.unlock() }
        var value: Data { lock.lock(); defer { lock.unlock() }; return data }
    }
}
