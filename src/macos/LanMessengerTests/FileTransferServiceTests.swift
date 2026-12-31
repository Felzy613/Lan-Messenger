import XCTest
import CryptoKit
@testable import LanMessenger

// A file is either delivered whole or reported as failed, and one bad file
// never affects another. The far end is a real socket on loopback; the keys are
// made here, because the app's own live in the user's Keychain.
@MainActor
final class FileTransferServiceTests: XCTestCase {

    private let service = FileTransferService.shared
    private let me = Curve25519.KeyAgreement.PrivateKey()
    private let them = Curve25519.KeyAgreement.PrivateKey()
    private var myKey: String { me.publicKey.rawRepresentation.base64EncodedString() }
    private var peer: String { them.publicKey.rawRepresentation.base64EncodedString() }
    private let ip = "10.9.8.7"

    private var dir: URL!
    private var inbox: URL { dir.appendingPathComponent("inbox") }
    private var arrived: [FileTransferService.IncomingFile] = []
    private var failures: [FileTransferService.IncomingFailure] = []
    private var ended = 0
    private var statuses: [(id: String, status: String, reason: String?)] = []
    private var renames: [(old: String, new: String)] = []
    private var savedOwnKeys: (() -> (Curve25519.KeyAgreement.PrivateKey, String))!

    override func setUp() async throws {
        continueAfterFailure = false
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("lm-files-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: dir, withIntermediateDirectories: true)
        ConfigStore.shared.config.inboxDir = inbox.path
        ConfigStore.shared.config.pendingFiles = []
        savedOwnKeys = service.ownKeys
        let keys = (me, myKey)
        service.ownKeys = { keys }
        service.sendRetryCooldown = 0
        service.isBoundAddress = { _, _ in false }
        service.onIncomingFile = { [unowned self] in arrived.append($0) }
        service.onIncomingFailed = { [unowned self] in failures.append($0) }
        service.onTransferEnded = { [unowned self] _ in ended += 1 }
        service.onOutgoingStatus = { [unowned self] in statuses.append(($1, $2, $3)) }
        service.onOutgoingRenamed = { [unowned self] in renames.append(($1, $2)) }
    }

    override func tearDown() async throws {
        service.ownKeys = savedOwnKeys
        service.peerPort = 54232
        service.sendRetryCooldown = 15
        service.isBoundAddress = nil
        service.onIncomingFile = nil
        service.onIncomingFailed = nil
        service.onTransferEnded = nil
        service.onOutgoingStatus = nil
        service.onOutgoingRenamed = nil
        ConfigStore.shared.config.inboxDir = ""
        ConfigStore.shared.config.pendingFiles = []
        try? FileManager.default.removeItem(at: dir)
    }

    private func waitUntil(_ what: String, timeout: TimeInterval = 10, line: UInt = #line, _ done: () -> Bool) {
        let deadline = Date().addingTimeInterval(timeout)
        while !done(), Date() < deadline {
            RunLoop.main.run(until: Date().addingTimeInterval(0.01))
        }
        XCTAssertTrue(done(), "timed out waiting for \(what)", line: line)
    }

    // MARK: - Receiving

    private func start(_ id: String, name: String = "a.bin", size: Int) {
        service.handlePacket(.fileStart(FileStartPacket(
            type: "file_start", transferId: id, filename: name, size: Int64(size),
            sender: "Dana", senderPublicKeyB64: peer, port: 54232), senderIP: ip))
    }

    private func chunk(_ id: String, _ data: Data, from key: Curve25519.KeyAgreement.PrivateKey? = nil) throws {
        let sealed = try SessionCrypto.encryptForPeer(
            myPrivate: key ?? them, peerPublicKeyB64: myKey, plaintext: data, aad: Data(id.utf8))
        service.handlePacket(.fileChunk(FileChunkPacket(
            type: "file_chunk", transferId: id, sender: "Dana", senderPublicKeyB64: peer, port: 54232,
            nonce: sealed.nonceB64, ciphertext: sealed.ciphertextB64), senderIP: ip))
    }

    private func end(_ id: String) {
        service.handlePacket(.fileEnd(FileEndPacket(
            type: "file_end", transferId: id, sender: "Dana", senderPublicKeyB64: peer, port: 54232), senderIP: ip))
    }

    private var inboxContents: [String] {
        ((try? FileManager.default.contentsOfDirectory(atPath: inbox.path)) ?? []).sorted()
    }

    func testAFileThatArrivesWholeIsKept() throws {
        let id = FileTransferStore.newTransferID()
        let body = Data((0..<150_000).map { UInt8(truncatingIfNeeded: $0) })
        start(id, size: body.count)
        for offset in stride(from: 0, to: body.count, by: 65536) {
            try chunk(id, body[offset..<min(offset + 65536, body.count)])
        }
        end(id)
        waitUntil("the file") { !arrived.isEmpty }

        XCTAssertEqual(try Data(contentsOf: arrived[0].url), body)
        XCTAssertEqual(inboxContents, ["a.bin"])
        XCTAssertEqual(arrived[0].transferId, id)
        XCTAssertEqual(ended, 1)
        XCTAssertTrue(failures.isEmpty)
    }

    func testAFileThatIsCutShortIsNotDelivered() throws {
        let id = FileTransferStore.newTransferID()
        start(id, size: 1000)
        try chunk(id, Data(count: 999))
        end(id)
        waitUntil("the failure") { !failures.isEmpty }

        XCTAssertEqual(failures[0].reason, FileFailure.incomplete)
        XCTAssertEqual(failures[0].filename, "a.bin")
        XCTAssertTrue(arrived.isEmpty)
        XCTAssertEqual(inboxContents, [])
        XCTAssertEqual(ended, 1)
    }

    func testMoreDataThanAnnouncedIsNeverWritten() throws {
        let id = FileTransferStore.newTransferID()
        start(id, size: 10)
        try chunk(id, Data(count: 10))
        try chunk(id, Data(count: 1))
        end(id)
        waitUntil("the failure") { !failures.isEmpty }

        XCTAssertEqual(failures[0].reason, FileFailure.damaged)
        XCTAssertTrue(arrived.isEmpty)
        XCTAssertEqual(inboxContents, [])
    }

    /// The descriptor is swapped for one that cannot be written to, which fails
    /// the way a full disk does. `write(_:)` raised an exception here that no
    /// Swift code can catch, so without the fix this ends the test process.
    func testAWriteErrorEndsOnlyThatTransfer() throws {
        let bad = FileTransferStore.newTransferID(), good = FileTransferStore.newTransferID()
        start(bad, name: "bad.bin", size: 20)
        start(good, name: "good.bin", size: 20)
        try chunk(bad, Data(count: 10))
        let key = FileTransferStore.TransferKey(ip: ip, transferId: bad)
        let handle = try XCTUnwrap(FileTransferStore.shared.incoming[key]?.fileHandle)
        waitUntil("the first chunk") { FileTransferStore.shared.incoming[key]?.bytesReceived == 10 }
        let readOnly = open("/dev/null", O_RDONLY)
        XCTAssertGreaterThanOrEqual(dup2(readOnly, handle.fileDescriptor), 0)
        close(readOnly)

        try chunk(good, Data(count: 10))
        try chunk(bad, Data(count: 10))
        end(bad)
        try chunk(good, Data(count: 10))
        end(good)
        waitUntil("both to finish") { !failures.isEmpty && !arrived.isEmpty }

        XCTAssertEqual(failures.map(\.reason), [FileFailure.notSaved])
        XCTAssertEqual(failures.map(\.transferId), [bad])
        XCTAssertEqual(arrived.map(\.transferId), [good])
        XCTAssertEqual(inboxContents, ["good.bin"])
    }

    func testAnInboxThatCannotBeWrittenIsReported() throws {
        try Data().write(to: inbox)   // a file where the folder should be
        service.isBoundAddress = { _, _ in true }
        start(FileTransferStore.newTransferID(), size: 10)
        XCTAssertEqual(failures.map(\.reason), [FileFailure.notSaved])
    }

    func testALostConnectionLeavesNothingBehind() throws {
        let id = FileTransferStore.newTransferID()
        start(id, size: 100)
        try chunk(id, Data(count: 10))
        XCTAssertEqual(inboxContents.count, 1)
        service.connectionEnded(from: ip, transferIds: [id])
        waitUntil("the failure") { !failures.isEmpty }

        XCTAssertEqual(failures[0].reason, FileFailure.connectionLost)
        XCTAssertEqual(inboxContents, [])
        XCTAssertEqual(ended, 1)
        XCTAssertTrue(FileTransferStore.shared.incoming.isEmpty)
    }

    /// Every transfer's connection ends. For one that is complete it must not
    /// matter, even while its last chunks are still being written.
    func testAConnectionThatEndsAfterTheFileChangesNothing() throws {
        let id = FileTransferStore.newTransferID()
        start(id, size: 100)
        try chunk(id, Data(count: 100))
        end(id)
        service.connectionEnded(from: ip, transferIds: [id])
        waitUntil("the file") { !arrived.isEmpty }
        RunLoop.main.run(until: Date().addingTimeInterval(0.1))
        XCTAssertTrue(failures.isEmpty)
        XCTAssertEqual(inboxContents, ["a.bin"])
    }

    /// Reads no key: the coordinator is gone by the time a frame arrives.
    func testTheListenerReportsAConnectionThatEnds() throws {
        let id = FileTransferStore.newTransferID()
        start(id, size: 100)
        try chunk(id, Data(count: 10))
        var pair: [Int32] = [0, 0]
        XCTAssertEqual(socketpair(AF_UNIX, SOCK_STREAM, 0, &pair), 0)
        autoreleasepool { NetworkCoordinator().handleInbound(socket: pair[0], fromIP: ip) }
        let frame = try FrameCodec.encodeDict([
            "type": "file_start", "transfer_id": id, "filename": "a.bin", "size": 100,
            "sender": "Dana", "sender_public_key_b64": peer, "port": 54232,
        ])
        XCTAssertEqual(frame.withUnsafeBytes { send(pair[1], $0.baseAddress, frame.count, 0) }, frame.count)
        close(pair[1])
        waitUntil("the failure") { !failures.isEmpty }
        XCTAssertEqual(failures[0].reason, FileFailure.connectionLost)
    }

    /// `file_start` only claims a key, and public keys are public.
    func testAStrangerCannotFillAThreadWithFailures() throws {
        let id = FileTransferStore.newTransferID()
        start(id, size: 100)
        try chunk(id, Data(count: 10), from: Curve25519.KeyAgreement.PrivateKey())
        waitUntil("the transfer to end") { ended == 1 }
        XCTAssertTrue(failures.isEmpty)
        XCTAssertEqual(inboxContents, [])
    }

    func testARepeatedStartDoesNotTruncateTheFile() throws {
        let id = FileTransferStore.newTransferID()
        start(id, size: 20)
        try chunk(id, Data(repeating: 1, count: 10))
        start(id, size: 20)
        try chunk(id, Data(repeating: 2, count: 10))
        end(id)
        waitUntil("the file") { !arrived.isEmpty }
        XCTAssertEqual(try Data(contentsOf: arrived[0].url), Data(repeating: 1, count: 10) + Data(repeating: 2, count: 10))
    }

    // MARK: - Quarantine

    func testAReceivedFileIsQuarantinedAndStillUsable() throws {
        let image = NSBitmapImageRep(bitmapDataPlanes: nil, pixelsWide: 4, pixelsHigh: 4, bitsPerSample: 8,
                                     samplesPerPixel: 4, hasAlpha: true, isPlanar: false,
                                     colorSpaceName: .deviceRGB, bytesPerRow: 0, bitsPerPixel: 0)!
        let png = image.representation(using: .png, properties: [:])!
        let id = FileTransferStore.newTransferID()
        start(id, name: "a.png", size: png.count)
        try chunk(id, png)
        end(id)
        waitUntil("the file") { !arrived.isEmpty }

        let url = arrived[0].url
        let properties = try url.resourceValues(forKeys: [.quarantinePropertiesKey]).quarantineProperties
        XCTAssertEqual(properties?[kLSQuarantineAgentNameKey as String] as? String, "LAN Messenger")
        XCTAssertNotNil(NSImage(contentsOf: url))
        XCTAssertNotNil(AttachmentPasteboard.outgoingProvider(forFileAt: url.path))
        // The user can send it on.
        guard case .success(let file) = OutgoingFile.open(url.path) else { return XCTFail("cannot be opened") }
        XCTAssertEqual(file.size, Int64(png.count))
    }

    // MARK: - Leftovers

    func testOnlyOurOwnUnfinishedFilesAreSwept() throws {
        let store = FileTransferStore.shared
        let old = FileTransferStore.newTransferID(), kept = FileTransferStore.newTransferID()
        let arriving = FileTransferStore.newTransferID()
        start(arriving, size: 100)
        let untouched = [
            "report.part", "movie.mkv.part", "\(old).part", "x\(old)_a.part", "\(old)_a.partial",
            "\(old.uppercased())_a.part",
        ]
        for name in untouched + ["\(old)_a b.pdf.part", "\(kept)_c.pdf.part"] {
            try Data("x".utf8).write(to: inbox.appendingPathComponent(name))
        }
        let folder = inbox.appendingPathComponent("\(old)_folder.part")
        try FileManager.default.createDirectory(at: folder, withIntermediateDirectories: true)

        store.removeUnfinished(FileTransferStore.unfinishedFiles(in: inbox), keeping: ["\(kept)_c.pdf.part"])
        XCTAssertEqual(inboxContents, (untouched + [
            "\(kept)_c.pdf.part", "\(old)_folder.part", "\(arriving)_a.bin.part",
        ]).sorted())
        store.cancelIncoming(key: .init(ip: ip, transferId: arriving))
    }

    // MARK: - Sending

    private func makeFile(_ name: String, bytes: Int) throws -> URL {
        let url = dir.appendingPathComponent(name)
        try Data((0..<bytes).map { UInt8(truncatingIfNeeded: $0 &* 7) }).write(to: url)
        return url
    }

    @discardableResult
    private func enqueue(_ url: URL, address: String = "127.0.0.1") -> String {
        let id = FileTransferStore.newTransferID()
        service.enqueue(filePath: url.path, id: id, toPeer: peer, peerName: "Dana", address: address)
        return id
    }

    private var queued: [String?] { ConfigStore.shared.config.pendingFiles.map(\.transferId) }

    private func contents(_ packets: [[String: Any]]) throws -> Data {
        try packets.filter { $0["type"] as? String == "file_chunk" }.reduce(into: Data()) { all, packet in
            all += try SessionCrypto.decryptFromPeer(
                myPrivate: them, peerPublicKeyB64: myKey, nonceB64: packet["nonce"] as! String,
                ciphertextB64: packet["ciphertext"] as! String,
                aad: Data((packet["transfer_id"] as! String).utf8))
        }
    }

    func testAFileGoesOutWholeUnderItsBubblesID() throws {
        let far = TestTCPPeer(.readEverything)
        defer { far.stop() }
        service.peerPort = far.port
        let file = try makeFile("a.bin", bytes: 200_000)
        var queuedWhileSending = false
        let record = service.onOutgoingStatus
        service.onOutgoingStatus = { [unowned self] in
            if $2 == "Sending" { queuedWhileSending = queued == [$1] }
            record?($0, $1, $2, $3)
        }
        let id = enqueue(file)
        waitUntil("the send") { statuses.last?.status == "Sent" }

        XCTAssertEqual(statuses.map(\.status), ["Sending", "Sent"])
        XCTAssertEqual(statuses.map(\.id), [id, id])
        XCTAssertTrue(queuedWhileSending, "off the saved queue before it was delivered")
        XCTAssertEqual(queued, [])
        let packets = far.connections[0]
        XCTAssertEqual(packets.first?["type"] as? String, "file_start")
        XCTAssertEqual(packets.first?["transfer_id"] as? String, id)
        XCTAssertEqual(packets.first?["size"] as? Int, 200_000)
        XCTAssertEqual(packets.last?["type"] as? String, "file_end")
        XCTAssertEqual(try contents(packets), try Data(contentsOf: file))
    }

    /// The announced size used to be the link's own, a few dozen bytes.
    func testASymbolicLinkAnnouncesTheSizeOfWhatItPointsAt() throws {
        let far = TestTCPPeer(.readEverything)
        defer { far.stop() }
        service.peerPort = far.port
        let link = dir.appendingPathComponent("link.bin")
        try FileManager.default.createSymbolicLink(at: link, withDestinationURL: makeFile("a.bin", bytes: 5000))
        enqueue(link)
        waitUntil("the send") { statuses.last?.status == "Sent" }
        XCTAssertEqual(far.connections[0].first?["size"] as? Int, 5000)
    }

    func testAFileThatCannotBeSentDoesNotHoldUpTheNext() throws {
        let far = TestTCPPeer(.readEverything)
        defer { far.stop() }
        let gone = try makeFile("gone.bin", bytes: 10)
        let good = try makeFile("good.bin", bytes: 10)
        // Queued while the peer is away, and deleted before they come back.
        let goneID = enqueue(gone, address: ""), goodID = enqueue(good, address: "")
        XCTAssertEqual(queued, [goneID, goodID])
        try FileManager.default.removeItem(at: gone)
        service.peerPort = far.port
        service.retryQueue(toPeer: peer, address: "127.0.0.1")
        waitUntil("the second file") { statuses.last?.status == "Sent" }

        XCTAssertEqual(statuses.map(\.id), [goneID, goneID, goodID, goodID])
        XCTAssertEqual(statuses.map(\.status), ["Sending", "Failed", "Sending", "Sent"])
        XCTAssertEqual(statuses[1].reason, FileFailure.missing)
        XCTAssertEqual(queued, [])
        XCTAssertEqual(far.connections.count, 1, "the peer must hear nothing of a file that cannot be opened")
    }

    func testAPeerThatDisconnectsMidSendGetsTheFileLater() throws {
        let far = TestTCPPeer(.resetAfter(100_000), .readEverything)
        defer { far.stop() }
        service.peerPort = far.port
        let file = try makeFile("a.bin", bytes: 8_000_000)
        let id = enqueue(file)
        waitUntil("the send to be broken off") { statuses.last?.status == "Queued" }
        XCTAssertEqual(queued, [id])

        // Under a new id: a 2.2.5 peer still holds the first one's temp file
        // open, and drops a second transfer of the same name.
        service.retryQueue(toPeer: peer, address: "127.0.0.1")
        waitUntil("the retry") { statuses.last?.status == "Sent" }
        XCTAssertEqual(renames.map(\.old), [id])
        let retry = try XCTUnwrap(renames.first?.new)
        XCTAssertNotEqual(retry, id)
        XCTAssertEqual(far.connections[1].first?["transfer_id"] as? String, retry)
        XCTAssertEqual(try contents(far.connections[1]), try Data(contentsOf: file))
        XCTAssertEqual(queued, [])
    }

    func testAFileThatBreaksTheConnectionLetsTheOthersGoFirst() throws {
        let far = TestTCPPeer(.resetAfter(100_000), .readEverything)
        defer { far.stop() }
        service.peerPort = far.port
        let first = enqueue(try makeFile("big.bin", bytes: 8_000_000))
        let second = enqueue(try makeFile("small.bin", bytes: 10))
        waitUntil("the first to fail") { statuses.last?.status == "Queued" }
        XCTAssertEqual(queued, [second, first])
    }

    func testAPeerThatCannotBeReachedKeepsTheFileAndItsID() throws {
        // A port that was just free: nothing listens there.
        let far = TestTCPPeer(.readEverything)
        far.stop()
        service.peerPort = far.port
        let id = enqueue(try makeFile("a.bin", bytes: 10))
        waitUntil("the attempt") { statuses.last?.status == "Queued" }
        XCTAssertEqual(queued, [id])

        let back = TestTCPPeer(.readEverything)
        defer { back.stop() }
        service.peerPort = back.port
        service.retryQueue(toPeer: peer, address: "127.0.0.1")
        waitUntil("the retry") { statuses.last?.status == "Sent" }
        XCTAssertTrue(renames.isEmpty)
        XCTAssertEqual(back.connections[0].first?["transfer_id"] as? String, id)
    }

    /// The connection was lost after the last byte, and the receipt came by
    /// another one.
    func testAFileThePeerConfirmedIsNotSentTwice() throws {
        let far = TestTCPPeer(.readEverything)
        defer { far.stop() }
        service.peerPort = far.port
        let id = enqueue(try makeFile("a.bin", bytes: 10), address: "")
        HistoryStore.shared.append(entry: MessageEntry(
            sender: "Me", text: "__FILE__:/tmp/a.bin", incoming: false, timestamp: 1,
            messageId: id, status: "Delivered", readReceiptSent: false), forPeer: peer)
        service.retryQueue(toPeer: peer, address: "127.0.0.1")
        XCTAssertEqual(queued, [])
        XCTAssertTrue(statuses.isEmpty)
        XCTAssertTrue(far.connections.isEmpty)
    }

    func testADeletedFileIsNotSent() throws {
        let far = TestTCPPeer(.readEverything)
        defer { far.stop() }
        service.peerPort = far.port
        let deleted = enqueue(try makeFile("a.bin", bytes: 10), address: "")
        let kept = enqueue(try makeFile("b.bin", bytes: 10), address: "")
        service.cancelOutgoing(id: deleted)
        service.retryQueue(toPeer: peer, address: "127.0.0.1")
        waitUntil("the other file") { statuses.last?.status == "Sent" }
        XCTAssertEqual(far.connections.map { $0.first?["transfer_id"] as? String }, [kept])
    }

    func testDeletingAFileOnItsWayBreaksItOff() throws {
        let far = TestTCPPeer(.readEverything)
        defer { far.stop() }
        service.peerPort = far.port
        let deleted = enqueue(try makeFile("a.bin", bytes: 200_000), address: "")
        let kept = enqueue(try makeFile("b.bin", bytes: 10), address: "")
        let record = service.onOutgoingStatus
        service.onOutgoingStatus = { [unowned self] in
            record?($0, $1, $2, $3)
            if $1 == deleted { service.cancelOutgoing(id: deleted) }
        }
        service.retryQueue(toPeer: peer, address: "127.0.0.1")
        waitUntil("the other file") { statuses.last?.status == "Sent" }

        XCTAssertEqual(statuses.map(\.id), [deleted, kept, kept], "nothing more is said about it")
        XCTAssertEqual(queued, [])
        XCTAssertEqual(far.connections.first?.compactMap { $0["type"] as? String }, ["file_start"],
                       "the peer must not be left with a file it takes for whole")
    }

    // MARK: - What can be sent at all

    private func reason(_ path: String) -> String? {
        let asked = OutgoingFile.problem(atPath: path)
        switch OutgoingFile.open(path) {
        case .success: XCTAssertNil(asked)
        case .failure(let problem): XCTAssertEqual(asked, problem.reason); return problem.reason
        }
        return nil
    }

    func testWhatCannotBeSentSaysWhy() throws {
        XCTAssertNil(reason(try makeFile("a.bin", bytes: 0).path))
        XCTAssertEqual(reason(dir.appendingPathComponent("nothing").path), FileFailure.missing)
        XCTAssertEqual(reason(dir.path), FileFailure.folder)
        let pipe = dir.appendingPathComponent("pipe").path
        XCTAssertEqual(mkfifo(pipe, 0o600), 0)
        XCTAssertEqual(reason(pipe), FileFailure.notAFile)
    }

    func testTheSizeLimitIsExactlyWhatAPeerAccepts() throws {
        let path = try makeFile("big.bin", bytes: 0).path
        XCTAssertEqual(truncate(path, 2_147_483_648), 0)   // sparse, takes no space
        XCTAssertNil(reason(path))
        XCTAssertEqual(truncate(path, 2_147_483_649), 0)
        XCTAssertEqual(reason(path), FileFailure.tooLarge)
    }

    func testAFileThatMayNotBeReadFailsOnlyThatFile() throws {
        let file = try makeFile("secret.bin", bytes: 10)
        XCTAssertEqual(chmod(file.path, 0), 0)
        guard case .failure(let problem) = OutgoingFile.open(file.path) else { return XCTFail("opened") }
        XCTAssertEqual(problem.reason, FileFailure.unreadable)
    }
}
