import XCTest
@testable import LanMessenger

// What a transfer may do to its bubble. Mirrors FileBubblesTests.cs.
final class FileBubblesTests: XCTestCase {

    private func outgoing(_ status: String, id: String? = "a", path: String = "/tmp/a.pdf") -> MessageEntry {
        MessageEntry(sender: "Me", text: "__FILE__:" + path, incoming: false,
                     timestamp: 1, messageId: id, status: status, readReceiptSent: false)
    }

    func testAFileThatCannotBeSentFailsWithItsReason() {
        for waiting in ["Queued", "Sending", ""] {
            var thread = [outgoing(waiting)]
            XCTAssertTrue(FileBubbles.setStatus("Failed", reason: FileFailure.missing, id: "a", in: &thread))
            XCTAssertEqual(thread[0].status, "Failed")
            XCTAssertEqual(thread[0].fileError, FileFailure.missing)
        }
    }

    /// The receipt can overtake the end of the send.
    func testAFileThePeerConfirmedNeverGoesBack() {
        for done in ["Sent", "Delivered", "Read"] {
            var thread = [outgoing(done)]
            for late in ["Sent", "Queued", "Failed"] {
                XCTAssertFalse(FileBubbles.setStatus(late, id: "a", in: &thread))
            }
            XCTAssertEqual(thread[0].status, done)
        }
    }

    func testOneFilesStatusDoesNotTouchAnother() {
        var thread = [outgoing("Queued", id: "a"), outgoing("Queued", id: "b")]
        FileBubbles.setStatus("Sent", id: "b", in: &thread)
        XCTAssertEqual(thread.map(\.status), ["Queued", "Sent"])
    }

    func testARetryKeepsTheSameBubble() {
        var thread = [outgoing("Queued")]
        XCTAssertTrue(FileBubbles.rename(from: "a", to: "b", in: &thread))
        XCTAssertEqual(thread.map(\.messageId), ["b"])
        XCTAssertFalse(FileBubbles.setStatus("Sent", id: "a", in: &thread))
        XCTAssertTrue(FileBubbles.setStatus("Sent", id: "b", in: &thread))
    }

    func testABubbleQueuedByAnOlderVersionIsAdoptedOnce() {
        var thread = [outgoing("Queued", id: nil), outgoing("Queued", id: nil), outgoing("Queued", id: nil, path: "/tmp/b")]
        XCTAssertTrue(FileBubbles.adopt(path: "/tmp/a.pdf", id: "1", in: &thread))
        XCTAssertTrue(FileBubbles.adopt(path: "/tmp/a.pdf", id: "2", in: &thread))
        XCTAssertFalse(FileBubbles.adopt(path: "/tmp/a.pdf", id: "3", in: &thread))
        XCTAssertEqual(thread.map(\.messageId), ["1", "2", nil])
    }

    func testAFailedIncomingFileIsNeitherUnreadNorOpenable() {
        let inbox = URL(fileURLWithPath: "/tmp/inbox")
        let entry = FileBubbles.failedIncoming(filename: "a.pdf", reason: FileFailure.incomplete,
                                               id: "abc", sender: "Dana", inboxDir: inbox)
        XCTAssertTrue(entry.incoming)
        // Read receipts go to whatever is unread, and a receipt would tell the
        // sender that a file they lost had been seen.
        XCTAssertTrue(entry.readReceiptSent)
        XCTAssertEqual(entry.status, "Failed")
        XCTAssertEqual(entry.fileError, FileFailure.incomplete)
        XCTAssertEqual(entry.text, "__FILE__:/tmp/inbox/abc/a.pdf")
    }

    func testAFileThatArrivesAfterAllReplacesItsFailure() {
        let inbox = URL(fileURLWithPath: "/tmp/inbox")
        func failed(_ name: String) -> MessageEntry {
            FileBubbles.failedIncoming(filename: name, reason: "x", id: UUID().uuidString, sender: "Dana", inboxDir: inbox)
        }
        let received = MessageEntry(sender: "Dana", text: "__FILE__:/tmp/inbox/a.pdf", incoming: true,
                                    timestamp: 1, messageId: "r", status: "", readReceiptSent: false)
        var thread = [received, failed("a.pdf"), failed("b.pdf"), outgoing("Failed")]
        XCTAssertTrue(FileBubbles.clearFailedIncoming(filename: "a.pdf", in: &thread))
        XCTAssertEqual(thread.map { ($0.text as NSString).lastPathComponent }, ["a.pdf", "b.pdf", "a.pdf"])
        XCTAssertEqual(thread[0].messageId, "r")
        XCTAssertFalse(thread[2].incoming)
    }

    // MARK: - Stored formats

    func testTheReasonIsStoredAndOptional() throws {
        var entry = outgoing("Failed")
        entry.fileError = FileFailure.tooLarge
        let data = try JSONEncoder().encode(entry)
        XCTAssertTrue(String(decoding: data, as: UTF8.self).contains("\"file_error\""))
        XCTAssertEqual(try JSONDecoder().decode(MessageEntry.self, from: data).fileError, FileFailure.tooLarge)

        let old = #"{"sender":"Me","text":"hi","incoming":false,"timestamp":1,"status":"Sent","read_receipt_sent":false}"#
        XCTAssertNil(try JSONDecoder().decode(MessageEntry.self, from: Data(old.utf8)).fileError)
    }

    func testAQueueSavedByAnOlderVersionStillLoads() throws {
        let old = #"{"file_path":"/tmp/a","peer_public_key_b64":"k","peer_username":"Dana","timestamp":5}"#
        var item = try JSONDecoder().decode(PendingFileConfig.self, from: Data(old.utf8))
        XCTAssertNil(item.transferId)
        item.transferId = "abc"
        let json = String(decoding: try JSONEncoder().encode(item), as: UTF8.self)
        XCTAssertTrue(json.contains(#""transfer_id":"abc""#), json)
    }
}
