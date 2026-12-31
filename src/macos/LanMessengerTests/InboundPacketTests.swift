import XCTest
@testable import LanMessenger

// What anybody on the LAN can put on the wire, and what may come of it.
//
// One packet with `-1e999` in it used to end the app: the validator re-encoded
// what it had parsed, and JSONSerialization answers an infinite number with an
// Objective-C exception, which `try?` does not catch. Mirror of
// InboundPacketTests.cs.
final class InboundPacketTests: XCTestCase {

    // MARK: - The shared vector

    private struct Vector: Decodable {
        struct Case: Decodable { let name: String; let accept: Bool; let packet: String }
        let own_public_key_b64: String
        let tcp: [Case]
        let udp: [Case]
    }

    private func vector() throws -> Vector {
        let url: URL
        if let bundled = Bundle(for: InboundPacketTests.self)
            .url(forResource: "inbound_packet_vector", withExtension: "json") {
            url = bundled
        } else {
            url = URL(fileURLWithPath: #file).deletingLastPathComponent()
                .appendingPathComponent("inbound_packet_vector.json")
        }
        return try JSONDecoder().decode(Vector.self, from: try Data(contentsOf: url))
    }

    /// A packet only one platform accepts is a message that vanishes, or a crash
    /// only one platform has.
    func testBothPlatformsAcceptExactlyTheSamePackets() throws {
        let v = try vector()
        for c in v.tcp {
            let result = PacketValidator.validate(
                data: Data(c.packet.utf8), senderIP: "10.0.0.2", ownPublicKeyB64: v.own_public_key_b64)
            if case .success = result {
                XCTAssertTrue(c.accept, "accepted — \(c.name)")
            } else {
                XCTAssertFalse(c.accept, "refused — \(c.name): \(result)")
            }
        }
        for c in v.udp {
            let packet = PacketValidator.validateDiscovery(
                data: Data(c.packet.utf8), senderIP: "10.0.0.2",
                ownPublicKeyB64: v.own_public_key_b64, ownIPs: [])
            XCTAssertEqual(packet != nil, c.accept, "udp — \(c.name)")
        }
    }

    // MARK: - Objective-C exceptions

    /// Each of these would raise, and end the test run, rather than fail.
    func testAnInfiniteNumberIsAnErrorAndNotAnException() throws {
        let parsed = try FrameCodec.parseJSON(from: Data(#"{"type":"typing","x":-1e999}"#.utf8))
        guard case .failure = PacketValidator.validate(
            json: parsed, senderIP: "10.0.0.2", ownPublicKeyB64: "mine") else {
            return XCTFail("a dictionary JSON cannot hold must be refused")
        }
        XCTAssertThrowsError(try FrameCodec.encodeDict(["x": -Double.infinity]))
        XCTAssertThrowsError(try FrameCodec.encodeDict(["x": Double.nan]))
    }

    // MARK: - Dates and ids

    func testTimestampRange() {
        for good in [0, 1, 1_715_000_000.25, WireTimestamp.latest] {
            XCTAssertTrue(WireTimestamp.isValid(good), "\(good)")
            XCTAssertEqual(WireTimestamp.usable(good, else: 7), good)
        }
        for bad in [-1, WireTimestamp.latest + 1, 1e300, .infinity, -.infinity, .nan] {
            XCTAssertFalse(WireTimestamp.isValid(bad), "\(bad)")
            XCTAssertEqual(WireTimestamp.usable(bad, else: 7), 7)
        }
    }

    /// What this app itself puts in both fields.
    func testAGeneratedIdIsValid() {
        for _ in 0..<50 {
            XCTAssertTrue(WireID.isValid(
                UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()))
        }
    }

    // MARK: - The temp file

    /// The validator refuses such an id. This is the second lock, in the function
    /// that creates, and empties, whatever file the path names.
    func testATempFileNeverLeavesTheInbox() throws {
        let root = FileManager.default.temporaryDirectory
            .appendingPathComponent("lanmessenger-inbound-\(UUID().uuidString)")
        let inbox = root.appendingPathComponent("inbox")
        try FileManager.default.createDirectory(at: inbox, withIntermediateDirectories: true)
        defer { try? FileManager.default.removeItem(at: root) }

        let good = "aabbccddeeff00112233445566778899"
        let victim = root.appendingPathComponent("victim_x.part")
        try Data("keep".utf8).write(to: victim)

        func begin(_ id: String, _ name: String) -> IncomingTransfer? {
            FileTransferStore.shared.beginIncoming(
                transferId: id, filename: name, size: 1, senderIP: "10.0.0.2",
                senderPublicKeyB64: "k", inboxDir: inbox)
        }
        XCTAssertNil(begin("../victim", "x"))
        XCTAssertNil(begin("a/../../victim", "x"))
        // "/" and a combining accent are one Character, so splitting the name on
        // "/" does not see the separator the file system does.
        XCTAssertNil(begin(good, "../\u{301}x"))
        XCTAssertEqual(try Data(contentsOf: victim), Data("keep".utf8), "a file outside the inbox was emptied")

        let transfer = begin(good, "../../photo.jpg")
        XCTAssertEqual(transfer?.tempURL.lastPathComponent, "\(good)_photo.jpg.part")
        XCTAssertEqual(try FileManager.default.contentsOfDirectory(atPath: inbox.path), ["\(good)_photo.jpg.part"])
        FileTransferStore.shared.cancelIncoming(key: .init(ip: "10.0.0.2", transferId: good))
    }

    // MARK: - The relay mailbox

    private static let senderKey = Data(repeating: 7, count: 32).base64EncodedString()

    private func record(_ id: String, timestamp: String = "1715000000") -> String {
        #"{"message_id":"\#(id)","ciphertext_b64":"AA==","nonce_b64":"AA==","sender_username":"Bob","sender_public_key_b64":"\#(Self.senderKey)","timestamp":\#(timestamp)}"#
    }

    /// Anybody can leave a record there, and one nobody could read used to hold
    /// back every other message until it expired.
    func testOneBadRelayRecordDoesNotHoldBackTheOthers() throws {
        let a = "aabbccddeeff00112233445566778899", b = "00112233445566778899aabbccddeeff"
        let c = String(repeating: "c", count: 32)
        let mailbox = "[" + [
            record(a), "5", "null", "{}", record("../../x"), record(c, timestamp: "null"), record(b),
        ].joined(separator: ",") + "]"
        let messages = RelayClient.decodePending(Data(mailbox.utf8))?.messages
        XCTAssertEqual(messages?.map(\.messageId), [a, c, b])
        XCTAssertTrue(messages?.allSatisfy { WireTimestamp.isValid($0.timestamp) } ?? false)
        XCTAssertNil(RelayClient.decodePending(Data(#"{"error":"x"}"#.utf8)))
    }
}
