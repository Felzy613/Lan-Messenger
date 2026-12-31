import XCTest
import CryptoKit
@testable import LanMessenger

// No failed read or write may cost a user their identity, contacts, queues or
// history. Everything here works in its own temp directory with its own key
// store. Mirrors DataSafetyTests.cs.
final class DataSafetyTests: XCTestCase {

    private var dir: URL!
    private var configURL: URL { dir.appendingPathComponent("config.json") }
    private var historyURL: URL { dir.appendingPathComponent("history.enc") }
    private var pythonDir: URL { dir.appendingPathComponent("python") }

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("data-safety-\(UUID().uuidString)")
        try FileManager.default.createDirectory(at: pythonDir, withIntermediateDirectories: true)
        _ = StartupNotices.take()
    }

    override func tearDownWithError() throws {
        for url in [dir!, configURL, historyURL] {
            try? FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: url.path)
        }
        try FileManager.default.removeItem(at: dir)
        _ = StartupNotices.take()
    }

    private func openConfig() -> ConfigStore {
        ConfigStore(directory: dir, pythonDirectory: pythonDir, retryDelays: [0.01])
    }

    private func openHistory(_ keys: KeyManager) -> HistoryStore {
        HistoryStore(file: SafeFile(url: historyURL, retryDelays: [0.01]), keys: keys, contacts: { [] })
    }

    private func kept(_ name: String) -> [URL] {
        ((try? FileManager.default.contentsOfDirectory(at: dir, includingPropertiesForKeys: nil)) ?? [])
            .filter { $0.lastPathComponent.hasPrefix(name + ".unreadable-") }
            .sorted { $0.lastPathComponent < $1.lastPathComponent }
    }

    private func entry(_ text: String, at time: Double = 1) -> MessageEntry {
        MessageEntry(sender: "Alice", text: text, incoming: true, timestamp: time,
                     messageId: text, status: "", readReceiptSent: false)
    }

    private static let contactsJSON = """
        {"username":"Dave","contacts":[{"public_key_b64":"AAAA","username":"Alice","last_ip":"10.0.0.1"}],\
        "pending_messages":[{"message_id":"m1","peer_public_key_b64":"AAAA","peer_username":"Alice",\
        "text":"unsent","timestamp":1}]}
        """

    // MARK: - Identity key

    private final class FakeKeyStorage: KeyStorage {
        var raw: Data?
        var readError: Error?
        var writeError: Error?
        var writes = 0
        init(_ raw: Data? = nil) { self.raw = raw }
        func read() throws -> Data? {
            if let readError { throw readError }
            return raw
        }
        func add(_ raw: Data) throws { try replace(raw) }
        func replace(_ raw: Data) throws {
            if let writeError { throw writeError }
            writes += 1
            self.raw = raw
        }
    }

    func testAKeyIsCreatedOnlyWhenTheStoreHasNone() {
        let storage = FakeKeyStorage()
        let keys = KeyManager(storage: storage)
        XCTAssertNil(keys.failure)
        XCTAssertTrue(keys.createdKey)
        XCTAssertEqual(storage.raw, keys.privateKey.rawRepresentation)

        let again = KeyManager(storage: storage)
        XCTAssertFalse(again.createdKey)
        XCTAssertEqual(again.publicKeyB64, keys.publicKeyB64)
    }

    func testAKeyThatCannotBeReadIsLeftAlone() {
        let original = Curve25519.KeyAgreement.PrivateKey().rawRepresentation
        let storage = FakeKeyStorage(original)
        storage.readError = KeyManagerError.keychainRead(errSecInteractionNotAllowed)

        let keys = KeyManager(storage: storage)
        XCTAssertNotNil(keys.failure)
        XCTAssertFalse(keys.createdKey)
        XCTAssertEqual(storage.writes, 0, "a new key was saved over one that could not be read")

        storage.readError = nil
        keys.load()
        XCTAssertNil(keys.failure)
        XCTAssertEqual(keys.privateKey.rawRepresentation, original)
    }

    func testAKeyOfTheWrongSizeIsLeftAlone() {
        let storage = FakeKeyStorage(Data(repeating: 7, count: 31))
        XCTAssertNotNil(KeyManager(storage: storage).failure)
        XCTAssertEqual(storage.writes, 0)
    }

    func testANewKeyThatCannotBeStoredIsNotUsed() {
        let storage = FakeKeyStorage()
        storage.writeError = KeyManagerError.keychainWrite(errSecDuplicateItem)
        XCTAssertNotNil(KeyManager(storage: storage).failure)
    }

    func testAFailedImportKeepsTheOldKey() {
        let storage = FakeKeyStorage()
        let keys = KeyManager(storage: storage)
        let before = keys.publicKeyB64
        storage.writeError = KeyManagerError.keychainWrite(errSecAuthFailed)
        XCTAssertThrowsError(try keys.replaceKey(Curve25519.KeyAgreement.PrivateKey()))
        XCTAssertEqual(keys.publicKeyB64, before)
    }

    func testTheSuiteNeverOpensTheKeychain() {
        let storage = Mirror(reflecting: KeyManager.shared).children.first { $0.label == "storage" }?.value
        XCTAssertTrue(storage is VolatileKeyStorage)
    }

    // MARK: - Config

    func testAnExistingConfigLoadsAndGetsABackup() throws {
        try Data(Self.contactsJSON.utf8).write(to: configURL)
        let store = openConfig()
        XCTAssertFalse(store.isFirstRun)
        XCTAssertEqual(store.config.contacts.map(\.username), ["Alice"])
        XCTAssertEqual(try Data(contentsOf: configURL), Data(Self.contactsJSON.utf8), "loading must not rewrite the file")
        XCTAssertEqual(try Data(contentsOf: configURL.appendingPathExtension("bak")), Data(Self.contactsJSON.utf8))
        XCTAssertTrue(StartupNotices.take().isEmpty)
    }

    func testAConfigThatCannotBeOpenedIsNeverSavedOver() throws {
        try Data(Self.contactsJSON.utf8).write(to: configURL)
        try FileManager.default.setAttributes([.posixPermissions: 0], ofItemAtPath: configURL.path)

        let store = openConfig()
        XCTAssertNotNil(store.loadFailure)
        XCTAssertFalse(store.isFirstRun)
        store.config.username = "Somebody"
        store.save()

        try FileManager.default.setAttributes([.posixPermissions: 0o644], ofItemAtPath: configURL.path)
        XCTAssertEqual(try Data(contentsOf: configURL), Data(Self.contactsJSON.utf8))
        store.load()
        XCTAssertNil(store.loadFailure)
        XCTAssertEqual(store.config.username, "Dave")
    }

    func testALinkToAMissingDiskIsNotAFirstRun() throws {
        try FileManager.default.createSymbolicLink(at: configURL, withDestinationURL: dir.appendingPathComponent("unplugged"))
        let store = openConfig()
        XCTAssertNotNil(store.loadFailure)
        XCTAssertFalse(store.isFirstRun)
    }

    func testADamagedConfigIsRestoredFromItsBackup() throws {
        try Data(Self.contactsJSON.utf8).write(to: configURL)
        _ = openConfig()
        try Data("{\"username\":\"Da".utf8).write(to: configURL)

        let store = openConfig()
        XCTAssertEqual(store.config.contacts.map(\.username), ["Alice"])
        XCTAssertEqual(store.config.pendingMessages.map(\.text), ["unsent"])
        XCTAssertEqual(try Data(contentsOf: kept("config.json")[0]), Data("{\"username\":\"Da".utf8))
        XCTAssertEqual(StartupNotices.take().count, 1)
        XCTAssertEqual(openConfig().config.username, "Dave", "the restored copy is back in place")
    }

    func testADamagedConfigWithoutABackupIsKept() throws {
        try Data("not json".utf8).write(to: configURL)
        let store = openConfig()
        XCTAssertNil(store.loadFailure)
        store.save()
        XCTAssertEqual(try Data(contentsOf: kept("config.json")[0]), Data("not json".utf8))
        XCTAssertEqual(StartupNotices.take().count, 1)
    }

    func testAMissingConfigIsRestoredFromItsBackup() throws {
        try Data(Self.contactsJSON.utf8).write(to: configURL)
        _ = openConfig()
        try FileManager.default.removeItem(at: configURL)
        let store = openConfig()
        XCTAssertFalse(store.isFirstRun)
        XCTAssertEqual(store.config.contacts.count, 1)
    }

    func testOneBadContactCostsOnlyThatContact() throws {
        let json = """
            {"username":"Dave","last_update_check":"never","contacts":[\
            {"public_key_b64":"AAAA","username":"Alice","last_ip":"10.0.0.1"},\
            {"public_key_b64":"BBBB","username":null,"last_ip":"10.0.0.2"}],"relay_enabled":true}
            """
        try Data(json.utf8).write(to: configURL)
        let store = openConfig()
        XCTAssertEqual(store.config.contacts.map(\.username), ["Alice"])
        XCTAssertEqual(store.config.username, "Dave")
        XCTAssertTrue(store.config.relayEnabled)
        XCTAssertEqual(try Data(contentsOf: kept("config.json")[0]), Data(json.utf8))
        _ = openConfig()
        XCTAssertEqual(kept("config.json").count, 1, "the cleaned file was saved, so there is nothing left to keep")
    }

    func testOneBadQueuedEditCostsOnlyThatEdit() throws {
        let good = #"{"record_id":"r1","peer_public_key_b64":"AAAA","op":"delete","target":"m1","at":1,"relay_stored":false}"#
        let json = #"{"username":"Dave","pending_controls":[\#(good),{"record_id":7},null]}"#
        try Data(json.utf8).write(to: configURL)
        XCTAssertEqual(openConfig().config.pendingControls.map(\.recordId), ["r1"])
        XCTAssertEqual(try Data(contentsOf: kept("config.json")[0]), Data(json.utf8))
    }

    func testCopiesOfUnreadableFilesAreLimited() throws {
        for i in 0..<9 {
            try Data("damaged \(i)".utf8).write(to: configURL)
            _ = openConfig()
        }
        let copies = try kept("config.json").map { String(decoding: try Data(contentsOf: $0), as: UTF8.self) }
        XCTAssertEqual(copies.count, SafeFile.maxKept)
        XCTAssertTrue(copies.contains("damaged 0"), "the first copy is the one worth most")
        XCTAssertTrue(copies.contains("damaged 8"))
    }

    func testAFailedWriteLeavesThePreviousFile() throws {
        let file = SafeFile(url: configURL, retryDelays: [])
        XCTAssertTrue(file.write(Data("one".utf8)))
        try FileManager.default.setAttributes([.posixPermissions: 0o555], ofItemAtPath: dir.path)
        XCTAssertFalse(file.write(Data("two".utf8)))
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: dir.path)
        XCTAssertEqual(try Data(contentsOf: configURL), Data("one".utf8))
        XCTAssertFalse(FileManager.default.fileExists(atPath: configURL.path + ".tmp"))

        NetLogger._testFlush()
        let log = try String(contentsOf: NetLogger.logURL(for: .app), encoding: .utf8)
        XCTAssertTrue(log.contains("could not write config.json"))
    }

    // MARK: - History

    private func writeHistory(_ json: String, _ keys: KeyManager) throws -> Data {
        let data = Data(try HistoryCrypto.encryptHistory(plaintext: Data(json.utf8), privateKey: keys.privateKey).utf8)
        try data.write(to: historyURL)
        return data
    }

    func testOneBadEntryCostsOnlyThatEntry() throws {
        let keys = KeyManager(storage: FakeKeyStorage())
        let good = #"{"sender":"A","text":"hi","incoming":true,"timestamp":1,"status":"","read_receipt_sent":false}"#
        let original = try writeHistory("""
            {"ip:10.0.0.1":[\(good),{"sender":"A","text":7},\(good)],"ip:10.0.0.2":"?","ip:10.0.0.3":[\(good)]}
            """, keys)

        let store = openHistory(keys)
        XCTAssertEqual(store.entries(forPeer: "ip:10.0.0.1").count, 2)
        XCTAssertEqual(store.entries(forPeer: "ip:10.0.0.3").count, 1)
        XCTAssertEqual(try Data(contentsOf: kept("history.enc")[0]), original)
        XCTAssertTrue(store.flush(timeout: 5))
        XCTAssertEqual(openHistory(keys).history.count, 2)
        XCTAssertEqual(kept("history.enc").count, 1)
    }

    func testAHistoryOfAnotherKeyIsKept() throws {
        let original = try writeHistory("{}", KeyManager(storage: FakeKeyStorage()))
        let store = openHistory(KeyManager(storage: FakeKeyStorage()))
        XCTAssertNil(store.loadFailure)
        store.append(entry: entry("new"), forPeer: "ip:1")
        store.save()
        XCTAssertTrue(store.flush(timeout: 5))
        XCTAssertEqual(try Data(contentsOf: kept("history.enc")[0]), original)
    }

    /// The relay's copy of a message is deleted on this answer.
    func testAFailedSaveIsNotReportedAsSaved() async throws {
        let store = openHistory(KeyManager(storage: FakeKeyStorage()))
        func saved() async -> Bool {
            await withCheckedContinuation { answer in store.afterPendingSaves { answer.resume(returning: $0) } }
        }
        store.append(entry: entry("kept"), forPeer: "ip:1")
        try FileManager.default.setAttributes([.posixPermissions: 0o555], ofItemAtPath: dir.path)
        store.save()
        let whileFull = await saved()
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: dir.path)
        XCTAssertFalse(whileFull)
        let afterwards = await saved()
        XCTAssertTrue(afterwards, "what could not be written is tried again")
    }

    func testNothingIsLoadedOrSavedWithoutTheKey() throws {
        let storage = FakeKeyStorage()
        let good = KeyManager(storage: storage)
        let original = try writeHistory(#"{"ip:1":[]}"#, good)
        storage.readError = KeyManagerError.keychainRead(errSecAuthFailed)
        let keys = KeyManager(storage: storage)

        let store = openHistory(keys)
        XCTAssertNotNil(store.loadFailure)
        store.append(entry: entry("new"), forPeer: "ip:1")
        store.save()
        store.flush(timeout: 5)
        XCTAssertEqual(try Data(contentsOf: historyURL), original)
        XCTAssertTrue(kept("history.enc").isEmpty)
    }

    func testFlushWritesTheNewestState() throws {
        let keys = KeyManager(storage: FakeKeyStorage())
        let store = openHistory(keys)
        for i in 1...60 {
            store.append(entry: entry("m\(i)", at: Double(i)), forPeer: "ip:1")
            store.save()
        }
        XCTAssertTrue(store.flush(timeout: 5))
        XCTAssertEqual(openHistory(keys).entries(forPeer: "ip:1").map(\.text), (1...60).map { "m\($0)" })

        // What an older version does with the file.
        let plaintext = try HistoryCrypto.decryptHistory(
            fileJSON: try String(contentsOf: historyURL, encoding: .utf8), privateKey: keys.privateKey)
        XCTAssertEqual(try JSONDecoder().decode([String: [MessageEntry]].self, from: plaintext)["ip:1"]?.count, 60)
    }

    func testAFailedSaveIsTriedAgain() throws {
        let keys = KeyManager(storage: FakeKeyStorage())
        let store = openHistory(keys)
        store.append(entry: entry("kept"), forPeer: "ip:1")
        try FileManager.default.setAttributes([.posixPermissions: 0o555], ofItemAtPath: dir.path)
        store.save()
        XCTAssertFalse(store.flush(timeout: 5))
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: dir.path)
        XCTAssertTrue(store.flush(timeout: 5))
        XCTAssertEqual(openHistory(keys).entries(forPeer: "ip:1").map(\.text), ["kept"])
    }

    // MARK: - Startup

    func testWithoutTheKeyNothingElseIsOpened() {
        let storage = FakeKeyStorage()
        storage.readError = KeyManagerError.keychainRead(errSecAuthFailed)
        func never<T>(_ make: () -> T) -> T { XCTFail("opened without the key"); return make() }
        let keys = KeyManager(storage: storage)
        let problem = StartupCheck.firstProblem(
            keys: keys, config: never { openConfig() }, history: never { openHistory(keys) })
        XCTAssertNotNil(problem)

        storage.readError = nil
        problem?.retry()
        XCTAssertNil(StartupCheck.firstProblem(keys: keys, config: openConfig(), history: openHistory(keys)))
    }

    func testAnUnreadableHistoryStopsTheStart() throws {
        let keys = KeyManager(storage: FakeKeyStorage())
        _ = try writeHistory("{}", keys)
        try FileManager.default.setAttributes([.posixPermissions: 0], ofItemAtPath: historyURL.path)
        let problem = StartupCheck.firstProblem(keys: keys, config: openConfig(), history: openHistory(keys))
        XCTAssertTrue(try XCTUnwrap(problem).text.contains(historyURL.path))
    }

    // MARK: - Import from the Python app

    private func writePython(key: Curve25519.KeyAgreement.PrivateKey) throws {
        let json = """
            {"username":"Old Dave","private_key_b64":"\(key.rawRepresentation.base64EncodedString())","contacts":[\
            {"public_key_b64":"AAAA","username":"Alice","last_ip":"10.0.0.1","photo":null},\
            {"public_key_b64":"BBBB","username":"Bob","last_ip":null}]}
            """
        try Data(json.utf8).write(to: pythonDir.appendingPathComponent("config.json"))
        let history = """
            {"ip:10.0.0.9":[{"sender":"Alice","text":"from python","incoming":true,"timestamp":1,\
            "message_id":"p1","status":"","read_receipt_sent":false}]}
            """
        try Data(try HistoryCrypto.encryptHistory(plaintext: Data(history.utf8), privateKey: key).utf8)
            .write(to: pythonDir.appendingPathComponent("history.enc"))
    }

    func testAnEarlySaveDoesNotHideThePythonApp() throws {
        try writePython(key: Curve25519.KeyAgreement.PrivateKey())
        let store = openConfig()
        store.save()   // the username fallback used to do this first
        XCTAssertTrue(store.needsMigration)
    }

    func testAnExistingUserIsNotAskedToImport() throws {
        try writePython(key: Curve25519.KeyAgreement.PrivateKey())
        try Data(Self.contactsJSON.utf8).write(to: configURL)
        let store = openConfig()
        XCTAssertFalse(store.needsMigration)
        XCTAssertNil(store.config.pythonImportPending)
    }

    func testTheImportQuestionSurvivesAQuit() throws {
        let key = Curve25519.KeyAgreement.PrivateKey()
        try writePython(key: key)
        let first = openConfig()
        first.importPythonConfig()
        XCTAssertFalse(first.needsMigration)
        XCTAssertEqual(first.config.username, "Old Dave")
        XCTAssertEqual(first.config.contacts.map(\.username), ["Alice", "Bob"], "a null field cost every contact")

        let second = openConfig()
        XCTAssertEqual(second.config.pythonImportPending, true)
        XCTAssertEqual(second.pythonPrivateKey(), key.rawRepresentation)
        second.finishPythonImport()
        XCTAssertNil(openConfig().config.pythonImportPending)
        XCTAssertFalse(try String(contentsOf: configURL, encoding: .utf8).contains("python_import_pending"))
    }

    func testThePythonHistoryIsMergedUnderTheImportedKey() throws {
        let key = Curve25519.KeyAgreement.PrivateKey()
        try writePython(key: key)
        let keys = KeyManager(storage: FakeKeyStorage())
        let store = openHistory(keys)
        store.append(entry: entry("new"), forPeer: "ip:10.0.0.8")
        store.save()

        try keys.replaceKey(key)
        XCTAssertTrue(store.importPythonHistory(from: openConfig().pythonHistoryURL, key: keys.privateKey))
        store.save()
        XCTAssertTrue(store.flush(timeout: 5))

        let reopened = openHistory(keys)
        XCTAssertEqual(reopened.entries(forPeer: "ip:10.0.0.9").map(\.text), ["from python"])
        XCTAssertEqual(reopened.entries(forPeer: "ip:10.0.0.8").map(\.text), ["new"])
        XCTAssertTrue(kept("history.enc").isEmpty)
    }
}
