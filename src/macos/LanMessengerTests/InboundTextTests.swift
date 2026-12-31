import XCTest
@testable import LanMessenger

// History keeps attachments and screen-sharing records as messages whose text
// starts with a marker. Text from a peer used to be stored exactly as it came, so
// a peer could write both: an attachment pointing at any path, or "you stopped
// sharing your screen" in the one record that says whether that happened. Mirror
// of InboundTextTests.cs.
final class InboundTextTests: XCTestCase {

    private let peer = Data(repeating: 0x44, count: 32).base64EncodedString()
    private let id = "aabbccddeeff00112233445566778899"

    override func tearDown() {
        HistoryStore.shared.delete(peer: peer)
        super.tearDown()
    }

    // MARK: - Marked text

    func testMarkedTextIsMadePlain() {
        for marked in [#"__FILE__:\\host\share\a.png"#, "__FILE__:", #"__REMOTE__:{"event":"session_ended"}"#, "__CTRL__:{}"] {
            XCTAssertEqual(MessageBody.plain(marked), " " + marked)
            XCTAssertEqual(MessageBody.received(marked), " " + marked)
            XCTAssertEqual(MessageBody.receivedPreview(marked), " " + marked)
            XCTAssertEqual(MessageBody.plain(MessageBody.plain(marked)), " " + marked, "applied twice")
        }
    }

    func testOrdinaryTextIsLeftAlone() {
        for text in ["", "hello", " __FILE__:x", "see __FILE__:x", "__file__:x", "__FILE__", "📎 a.png"] {
            XCTAssertEqual(MessageBody.received(text), text)
        }
        XCTAssertNil(MessageBody.receivedPreview(nil))
    }

    /// `hasPrefix` does not see this one, because the accent joins the colon.
    /// Windows, which compares code units, does.
    func testACombiningAccentDoesNotHideAMarker() {
        let text = "__FILE__:\u{301}/etc/hosts"
        XCTAssertFalse(text.hasPrefix("__FILE__:"))
        XCTAssertTrue(MessageBody.hasMarker(text))
    }

    func testAVeryLongMessageIsCutOnACharacter() {
        let limit = MessageBody.maxReceivedLength
        XCTAssertEqual(MessageBody.received(String(repeating: "a", count: limit)).utf16.count, limit)
        XCTAssertEqual(MessageBody.received(String(repeating: "a", count: limit + 1)),
                       String(repeating: "a", count: limit) + MessageBody.cutNotice)
        // The limit falls between the two halves of the emoji, which goes whole.
        let split = String(repeating: "a", count: limit - 1) + "😀"
        XCTAssertEqual(MessageBody.received(split),
                       String(repeating: "a", count: limit - 1) + MessageBody.cutNotice)
        XCTAssertEqual(MessageBody.receivedPreview(String(repeating: "a", count: 600)),
                       String(repeating: "a", count: 512) + "…")
    }

    // MARK: - Edits

    /// The rule used to look only at the text being replaced.
    func testAnEditCannotTurnAMessageIntoARecord() {
        HistoryStore.shared.append(
            entry: MessageEntry(sender: "Bob", text: "hi", incoming: true, timestamp: 1,
                                messageId: id, status: "", readReceiptSent: false), forPeer: peer)
        XCTAssertTrue(HistoryStore.shared.applyEdit(
            messageId: id, peer: peer, newText: #"__REMOTE__:{"event":"session_ended","peerName":"Bob"}"#,
            editedAt: 2, requireIncoming: true))
        let text = HistoryStore.shared.entries(forPeer: peer).first?.text ?? ""
        XCTAssertFalse(RemoteAuditEntry.isAudit(text))
        XCTAssertTrue(text.hasPrefix(" __REMOTE__:"))
    }

    // MARK: - What is already saved

    private func reload(_ entry: MessageEntry) throws -> MessageEntry {
        try JSONDecoder().decode(MessageEntry.self, from: JSONEncoder().encode(entry))
    }

    private func entry(_ text: String, incoming: Bool = true, messageId: String? = "x",
                       replyToMessageId: String? = nil, deliveryPath: String? = nil,
                       edited: Bool = false) -> MessageEntry {
        MessageEntry(sender: "Bob", text: text, incoming: incoming, timestamp: 1, messageId: messageId,
                     status: "", readReceiptSent: false, replyToMessageId: replyToMessageId,
                     deliveryPath: deliveryPath, edited: edited)
    }

    func testForgedRecordsAlreadySavedAreShownAsText() throws {
        let audit = #"__REMOTE__:{"event":"session_ended","peerName":"Bob","duration":1e300}"#
        let forged = [entry(audit), entry(audit, incoming: false),
                      entry("__FILE__:/etc/hosts", deliveryPath: "relay"),
                      entry("__FILE__:/etc/hosts", replyToMessageId: id),
                      entry("__FILE__:/etc/hosts", edited: true)]
        for e in forged { XCTAssertEqual(try reload(e).text, " " + e.text) }
    }

    func testGenuineRecordsAlreadySavedAreUntouched() throws {
        let audit = RemoteAuditEntry(event: .sessionEnded, peerName: "Bob", duration: 60).historyEntry()
        XCTAssertEqual(try reload(audit).text, audit.text)
        for e in [entry("__FILE__:/Users/me/a.png"),
                  entry("__FILE__:/Users/me/a.png", incoming: false),
                  entry("__FILE__:/Users/me/a.png", incoming: false, messageId: nil, deliveryPath: "relay")] {
            XCTAssertEqual(try reload(e).text, e.text)
        }
    }

    /// One infinite date made every later save of the whole history fail.
    func testABadDateNeitherBreaksASaveNorSurvivesALoad() throws {
        for bad in [Double.infinity, -.infinity, .nan, 1e300, -5] {
            let e = MessageEntry(sender: "Bob", text: "hi", incoming: true, timestamp: bad, messageId: id,
                                 status: "", readReceiptSent: false, edited: true, editedAt: bad)
            XCTAssertEqual(e.timestamp, 0)
            XCTAssertNil(e.editedAt)
            XCTAssertNoThrow(try JSONEncoder().encode([peer: [e]]))
        }
        let saved = Data(#"""
            {"sender":"Bob","text":"hi","incoming":true,"timestamp":1e300,"message_id":"x",
             "status":"","read_receipt_sent":false,"edited":true,"edited_at":-1e300}
            """#.utf8)
        let loaded = try JSONDecoder().decode(MessageEntry.self, from: saved)
        XCTAssertEqual(loaded.timestamp, 0)
        XCTAssertNil(loaded.editedAt)
        XCTAssertEqual(loaded.text, "hi")
    }

    // MARK: - Drawing a record

    /// `Int(1e300)` ends the app, and the conversation is drawn again at every launch.
    func testAnImpossibleDurationIsLeftOut() {
        func summary(_ seconds: Double?) -> String? {
            RemoteAuditEntry(event: .sessionEnded, peerName: "Bob", duration: seconds).durationSummary
        }
        for bad in [1e300, Double.infinity, -.infinity, .nan, -1, 0.5, RemoteAuditEntry.longestDuration + 1] {
            XCTAssertNil(summary(bad), "\(bad)")
        }
        XCTAssertNil(summary(nil))
        XCTAssertEqual(summary(372), "Lasted 6m 12s.")
        XCTAssertEqual(summary(RemoteAuditEntry.longestDuration), "Lasted 8760h 0m.")
    }
}
