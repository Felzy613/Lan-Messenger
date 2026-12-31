import XCTest
@testable import LanMessenger

// An update that fails has to leave the old version in place and running, and
// say why. The helper script is run for real against stand-in apps in a temp
// directory, with a stand-in for `open`.
final class UpdateSafetyTests: XCTestCase {

    private var dir: URL!
    // Unique, because the script ends every process with the app's executable name.
    private let appName = "T" + UUID().uuidString.prefix(8)
    private var installed: URL { dir.appendingPathComponent("\(appName).app") }
    private var staged: URL { UpdateService.stagedURL(for: installed) }
    private var staging: URL { dir.appendingPathComponent("Updates") }
    private var failureFile: URL { staging.appendingPathComponent(UpdateService.failureFileName) }

    override func setUpWithError() throws {
        dir = FileManager.default.temporaryDirectory.appendingPathComponent("update safety \(UUID().uuidString)")
        try FileManager.default.createDirectory(at: staging, withIntermediateDirectories: true)
    }

    override func tearDownWithError() throws {
        try FileManager.default.removeItem(at: dir)
    }

    // MARK: - Checksum

    private func info(tag: String, sidecar: String? = nil) -> UpdateInfo {
        UpdateInfo(version: "2.3.0", notes: "",
                   downloadURL: URL(string: "https://github.com/o/r/releases/download/\(tag)/LanMessenger-macOS-2.3.0.zip")!,
                   sha256URL: sidecar.flatMap(URL.init(string:)), expectedSize: 0)
    }

    func testTheSidecarIsLookedForOnThePerPlatformRelease() {
        let expected = "https://github.com/o/r/releases/download/macos-v2.3.0/LanMessenger-macOS-2.3.0.zip.sha256"
        XCTAssertEqual(UpdateService.sidecarCandidates(for: info(tag: "release-win2.2.0-mac2.3.0"))
            .map(\.absoluteString), [expected])
        XCTAssertEqual(UpdateService.sidecarCandidates(for: info(tag: "macos-v2.3.0", sidecar: expected))
            .map(\.absoluteString), [expected])
    }

    func testSidecarFormats() {
        let hex = String(repeating: "Ab", count: 32)
        for text in ["\(hex)  LanMessenger-macOS-2.3.0.zip\n", "\(hex)\n", "\u{FEFF}\(hex)\r\n", hex] {
            XCTAssertEqual(UpdateService.parseSidecar(Data(text.utf8)), hex.lowercased())
        }
        XCTAssertNil(UpdateService.parseSidecar(Data("<html>Not found</html>".utf8)))
        XCTAssertNil(UpdateService.parseSidecar(Data(String(repeating: "z", count: 64).utf8)))
    }

    func testWithoutAChecksumTheUpdateIsRefused() async throws {
        let urls = [URL(string: "https://a.test/1")!, URL(string: "https://a.test/2")!]
        do {
            _ = try await UpdateService.expectedSHA256(from: urls, retryDelays: [0]) { _ in (Data(), 404) }
            XCTFail("no checksum, no install")
        } catch UpdateError.checksumMissing {}

        var tries = 0
        do {
            _ = try await UpdateService.expectedSHA256(from: urls, retryDelays: [0, 0]) { _ in
                tries += 1
                throw URLError(.timedOut)
            }
            XCTFail("no checksum, no install")
        } catch UpdateError.checksumUnavailable {}
        XCTAssertEqual(tries, 6)
    }

    func testAChecksumIsTriedAgainAndElsewhere() async throws {
        let hex = String(repeating: "0f", count: 32)
        var asked: [String] = []
        let found = try await UpdateService.expectedSHA256(
            from: [URL(string: "https://a.test/1")!, URL(string: "https://a.test/2")!], retryDelays: [0]
        ) { url in
            asked.append(url.lastPathComponent)
            if url.lastPathComponent == "1" { return (Data(), 404) }
            return asked.count < 3 ? (Data(), 503) : (Data(hex.utf8), 200)
        }
        XCTAssertEqual(found, hex)
        XCTAssertEqual(asked, ["1", "2", "2"])
    }

    // MARK: - The helper script

    private func shell(_ tool: String, _ arguments: [String]) throws -> Int32 {
        let task = Process()
        task.executableURL = URL(fileURLWithPath: tool)
        task.arguments = arguments
        task.standardOutput = FileHandle.nullDevice
        task.standardError = FileHandle.nullDevice
        try task.run()
        task.waitUntilExit()
        return task.terminationStatus
    }

    private func makeApp(_ url: URL, version: String, signed: Bool = true) throws {
        let macOS = url.appendingPathComponent("Contents/MacOS")
        try FileManager.default.createDirectory(at: macOS, withIntermediateDirectories: true)
        try FileManager.default.copyItem(at: URL(fileURLWithPath: "/usr/bin/true"),
                                         to: macOS.appendingPathComponent(appName))
        let plist: NSDictionary = ["CFBundleExecutable": appName, "CFBundleIdentifier": "test.\(appName)",
                                   "CFBundleShortVersionString": version, "CFBundlePackageType": "APPL"]
        try plist.write(to: url.appendingPathComponent("Contents/Info.plist"))
        if signed {
            XCTAssertEqual(try shell("/usr/bin/codesign", ["--force", "--sign", "-", url.path]), 0)
        }
    }

    private func version(_ app: URL) -> String? {
        NSDictionary(contentsOf: app.appendingPathComponent("Contents/Info.plist"))?["CFBundleShortVersionString"] as? String
    }

    /// Runs the script; returns the versions it opened, in order.
    private func apply(refusingToOpen refused: String = "none") throws -> [String] {
        let opened = dir.appendingPathComponent("opened")
        let open = dir.appendingPathComponent("open.sh")
        try """
            #!/bin/bash
            v=$(/usr/libexec/PlistBuddy -c "Print :CFBundleShortVersionString" "$1/Contents/Info.plist") || exit 1
            echo "$v" >> "\(opened.path)"
            [ "$v" != "\(refused)" ]
            """.write(to: open, atomically: true, encoding: .utf8)
        try FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: open.path)

        let gone = Process()
        gone.executableURL = URL(fileURLWithPath: "/usr/bin/true")
        try gone.run()
        gone.waitUntilExit()

        let script = staging.appendingPathComponent("apply.sh")
        try UpdateService.applyScript.write(to: script, atomically: true, encoding: .utf8)
        _ = try shell("/bin/bash", [script.path, "\(gone.processIdentifier)", staged.path, installed.path,
                                    dir.appendingPathComponent("log").path, failureFile.path, open.path])
        return try String(contentsOf: opened, encoding: .utf8).split(separator: "\n").map(String.init)
    }

    private func leftovers() throws -> [String] {
        try FileManager.default.contentsOfDirectory(atPath: dir.path)
            .filter { $0.contains(".backup.") || $0.hasSuffix(".update") }
    }

    func testTheNewVersionReplacesTheOldOne() throws {
        try makeApp(installed, version: "1.0.0")
        try makeApp(staged, version: "2.0.0")
        XCTAssertEqual(try apply(), ["2.0.0"])
        XCTAssertEqual(version(installed), "2.0.0")
        XCTAssertFalse(FileManager.default.fileExists(atPath: failureFile.path))
        XCTAssertEqual(try leftovers(), [])
    }

    func testAMissingUpdateReopensTheOldVersion() throws {
        try makeApp(installed, version: "1.0.0")
        XCTAssertEqual(try apply(), ["1.0.0"])
        XCTAssertEqual(version(installed), "1.0.0")
        XCTAssertTrue(FileManager.default.fileExists(atPath: failureFile.path))
    }

    func testABadSignaturePutsTheOldVersionBack() throws {
        try makeApp(installed, version: "1.0.0")
        try makeApp(staged, version: "2.0.0")
        // Still an app that opens, so only the signature gives it away.
        let plist = staged.appendingPathComponent("Contents/Info.plist")
        let info = try XCTUnwrap(NSMutableDictionary(contentsOf: plist))
        info["Changed"] = true
        try info.write(to: plist)
        XCTAssertEqual(try apply(), ["1.0.0"])
        XCTAssertEqual(version(installed), "1.0.0")
        XCTAssertEqual(try leftovers(), [])
    }

    func testAVersionThatWillNotOpenIsRolledBack() throws {
        try makeApp(installed, version: "1.0.0")
        try makeApp(staged, version: "2.0.0")
        XCTAssertEqual(try apply(refusingToOpen: "2.0.0"), ["2.0.0", "2.0.0", "2.0.0", "1.0.0"])
        XCTAssertEqual(version(installed), "1.0.0")
        XCTAssertEqual(try leftovers(), [])

        // And the old version, now running again, has something to say.
        try JSONEncoder().encode(UpdateService.PendingUpdate(from: "1.0.0", to: "2.0.0"))
            .write(to: staging.appendingPathComponent(UpdateService.pendingFileName))
        let message = try XCTUnwrap(UpdateService.finishPreviousUpdate(in: staging, running: "1.0.0"))
        XCTAssertTrue(message.contains("could not open the new version"), message)
        XCTAssertNil(UpdateService.finishPreviousUpdate(in: staging, running: "1.0.0"), "said once")
    }

    // MARK: - The launch after

    func testAFinishedUpdateIsSilentAndCleansUp() throws {
        try JSONEncoder().encode(UpdateService.PendingUpdate(from: "1.0.0", to: "2.0.0"))
            .write(to: staging.appendingPathComponent(UpdateService.pendingFileName))
        XCTAssertNil(UpdateService.finishPreviousUpdate(in: staging, running: "2.0.0"))
        XCTAssertFalse(FileManager.default.fileExists(atPath: staging.path))
    }

    func testAnUpdateOvertakenByANewerInstallIsNotReported() throws {
        try JSONEncoder().encode(UpdateService.PendingUpdate(from: "1.0.0", to: "2.0.0"))
            .write(to: staging.appendingPathComponent(UpdateService.pendingFileName))
        XCTAssertNil(UpdateService.finishPreviousUpdate(in: staging, running: "2.1.0"))
    }

    func testAnUpdateThatCannotWorkIsRefusedBeforeItStarts() throws {
        XCTAssertNoThrow(try UpdateService.checkReplaceable(installed))
        XCTAssertThrowsError(try UpdateService.checkReplaceable(dir.appendingPathComponent("LanMessenger")))
        XCTAssertThrowsError(try UpdateService.checkReplaceable(
            URL(fileURLWithPath: "/private/var/folders/x/AppTranslocation/y/d/A.app")))
        try FileManager.default.setAttributes([.posixPermissions: 0o555], ofItemAtPath: dir.path)
        defer { try? FileManager.default.setAttributes([.posixPermissions: 0o755], ofItemAtPath: dir.path) }
        XCTAssertThrowsError(try UpdateService.checkReplaceable(installed))
    }
}
