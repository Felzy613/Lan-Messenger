import CryptoKit
import Foundation
import AppKit

struct UpdateInfo: Equatable {
    let version: String
    let notes: String
    let downloadURL: URL
    let sha256URL: URL?     // nil when the feed did not list the sidecar
    let expectedSize: Int64
}

enum UpdateCheckResult {
    case upToDate
    case available(UpdateInfo)
    case error(String)
}

enum UpdateError: LocalizedError {
    case noAsset
    case downloadFailed(String)
    case checksumMissing
    case checksumUnavailable(String)
    case sha256Mismatch
    case verifyFailed
    case installFailed(String)
    case alreadyRunning

    var errorDescription: String? {
        switch self {
        case .noAsset:               return "No macOS download was published for this release."
        case .downloadFailed(let m): return "Download failed: \(m)"
        case .checksumMissing:
            return "Not installed: no checksum was published for this version, so the download can’t be checked."
        case .checksumUnavailable(let m):
            return "Not installed: the checksum for this version could not be downloaded (\(m)). Try again later."
        case .sha256Mismatch:        return "Download integrity check failed — file may be corrupt."
        case .verifyFailed:          return "Downloaded update failed verification."
        case .installFailed(let m):  return "Install failed: \(m)"
        case .alreadyRunning:        return "An update is already in progress."
        }
    }
}

// Fetches updates from the project's GitHub Releases page, picks the macOS asset,
// downloads it, verifies its SHA256, and swaps the running app bundle via a
// detached helper script so the relaunch completes after we exit.
//
// Everything that can go wrong is made to go wrong while this version is still
// running: the new bundle is downloaded, checked, extracted, verified and copied
// next to the installed one first. What is left for after the quit is two
// renames, and the helper undoes those and relaunches this version if either
// fails.
//
// Layout assumptions (matching .github/workflows/release.yml):
//   - Combined tag:      release-winX.Y.Z-macA.B.C   ← preferred
//   - Per-platform tag:  macos-vX.Y.Z                ← fallback
//   - Asset filename:    LanMessenger-macOS-X.Y.Z.zip (top-level: LanMessenger.app)
//   - Sidecar filename:  LanMessenger-macOS-X.Y.Z.zip.sha256  (hex SHA256, required;
//                        always on the per-platform release)
final class UpdateService {

    static let shared = UpdateService()
    static let appVersion: String =
        Bundle.main.object(forInfoDictionaryKey: "CFBundleShortVersionString") as? String ?? "1.0.0"

    private var inFlight = false
    private let lock = NSLock()
    private let logFileURL: URL

    private init() {
        let logsDir = ConfigStore.shared.logsDirectory
        try? FileManager.default.createDirectory(at: logsDir, withIntermediateDirectories: true)
        logFileURL = logsDir.appendingPathComponent("update.log")
    }

    // MARK: - Check

    func check(repo: String) async -> UpdateCheckResult {
        let trimmed = repo.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty,
              // per_page=100 rather than GitHub's default 30: every version
              // ships as up to three releases (macos-v, windows-v, combined),
              // so 30 is only ~10 versions of history — not enough to merge
              // the changelog for someone a long way behind.
              let url = URL(string: "https://api.github.com/repos/\(trimmed)/releases?per_page=100") else {
            return .error("Invalid update repo")
        }

        log("Checking \(url.absoluteString)")
        var request = URLRequest(url: url, timeoutInterval: 15)
        request.setValue("application/vnd.github+json", forHTTPHeaderField: "Accept")
        request.setValue("LanMessenger-macOS/\(Self.appVersion)", forHTTPHeaderField: "User-Agent")
        request.setValue("2022-11-28", forHTTPHeaderField: "X-GitHub-Api-Version")
        request.cachePolicy = .reloadIgnoringLocalCacheData

        do {
            let (data, response) = try await URLSession.shared.data(for: request)
            guard let http = response as? HTTPURLResponse, http.statusCode == 200 else {
                let code = (response as? HTTPURLResponse)?.statusCode ?? -1
                log("HTTP \(code) from GitHub")
                return .error("GitHub API returned status \(code)")
            }
            guard let releases = try? JSONSerialization.jsonObject(with: data) as? [[String: Any]] else {
                log("Malformed JSON response")
                return .error("Could not parse release feed")
            }
            guard let (info, latestVer) = pickLatestMac(releases: releases) else {
                log("No macOS release found")
                return .error("No macOS version was found in the release feed")
            }
            if Self.compareVersions(latestVer, Self.appVersion) > 0 {
                log("Update available: \(latestVer) (we're on \(Self.appVersion))")
                return .available(info)
            }
            log("Already on latest (\(Self.appVersion) >= \(latestVer))")
            return .upToDate
        } catch {
            log("Network error: \(error.localizedDescription)")
            return .error(error.localizedDescription)
        }
    }

    // MARK: - Download + install

    func downloadAndInstall(info: UpdateInfo, onProgress: @escaping (Double) -> Void) async throws {
        let claimed = lock.withLock { () -> Bool in
            guard !inFlight else { return false }
            inFlight = true
            return true
        }
        guard claimed else { throw UpdateError.alreadyRunning }
        defer { lock.withLock { inFlight = false } }

        let installedApp = Bundle.main.bundleURL
        try Self.checkReplaceable(installedApp)

        // Step 1: the checksum, before anything large is downloaded for nothing.
        let expected = try await Self.expectedSHA256(from: Self.sidecarCandidates(for: info)) { [self] url in
            log("Fetching SHA256 sidecar: \(url.absoluteString)")
            var request = URLRequest(url: url, timeoutInterval: 10)
            request.setValue("LanMessenger-macOS/\(Self.appVersion)", forHTTPHeaderField: "User-Agent")
            let (data, response) = try await URLSession.shared.data(for: request)
            return (data, (response as? HTTPURLResponse)?.statusCode ?? -1)
        }
        log("Expected SHA256: \(expected)")

        // Whatever an earlier update left here is of no use to this one.
        let stagingDir = ConfigStore.shared.updateStagingDirectory
        try? FileManager.default.removeItem(at: stagingDir)
        try FileManager.default.createDirectory(at: stagingDir, withIntermediateDirectories: true)
        let zipURL = stagingDir.appendingPathComponent("update-\(info.version).zip")

        // Step 2: download the zip
        log("Downloading \(info.downloadURL.absoluteString) → \(zipURL.path)")
        try await downloadFile(from: info.downloadURL, to: zipURL, onProgress: { p in
            onProgress(p * 0.9) // reserve last 10% for verify+extract
        })

        // Step 3: verify
        let actual = try sha256HexOf(url: zipURL)
        log("Actual SHA256:   \(actual)")
        guard actual == expected else {
            log("SHA256 mismatch — refusing to install")
            throw UpdateError.sha256Mismatch
        }
        log("SHA256 verified ✓")
        onProgress(0.92)

        // Step 4: extract. ditto rather than unzip: it is what packed the
        // archive, and it restores everything the signature covers.
        let extractDir = stagingDir.appendingPathComponent("extract-\(info.version)")
        log("Extracting → \(extractDir.path)")
        try await run("/usr/bin/ditto", ["-x", "-k", zipURL.path, extractDir.path])
        guard let newApp = locateAppBundle(in: extractDir) else {
            log("No .app bundle found inside zip")
            throw UpdateError.verifyFailed
        }

        // Step 5: copy it next to the installed app, so that the swap is a
        // rename on one volume, and check the copy that will be renamed.
        let staged = Self.stagedURL(for: installedApp)
        try? FileManager.default.removeItem(at: staged)
        var handedOver = false
        defer { if !handedOver { try? FileManager.default.removeItem(at: staged) } }
        log("Copying → \(staged.path)")
        try await run("/usr/bin/ditto", [newApp.path, staged.path])
        _ = try? await run("/usr/bin/xattr", ["-dr", "com.apple.quarantine", staged.path])
        do {
            try await run("/usr/bin/codesign", ["--verify", "--no-strict", staged.path])
        } catch {
            log("codesign verify failed — refusing to install")
            throw UpdateError.verifyFailed
        }
        let plist = NSDictionary(contentsOf: staged.appendingPathComponent("Contents/Info.plist"))
        guard let newVersion = plist?["CFBundleShortVersionString"] as? String,
              plist?["CFBundleIdentifier"] as? String == Bundle.main.bundleIdentifier else {
            log("The new bundle is not this app")
            throw UpdateError.verifyFailed
        }
        onProgress(0.97)

        // Step 6: launch the helper that swaps the two once we are gone.
        let scriptURL = stagingDir.appendingPathComponent("apply-\(info.version).sh")
        try Self.applyScript.write(to: scriptURL, atomically: true, encoding: .utf8)
        try JSONEncoder().encode(PendingUpdate(from: Self.appVersion, to: newVersion))
            .write(to: stagingDir.appendingPathComponent(Self.pendingFileName), options: .atomic)

        let pid = ProcessInfo.processInfo.processIdentifier
        log("Spawning apply helper \(scriptURL.path) (pid=\(pid))")
        let task = Process()
        task.launchPath = "/bin/bash"
        task.arguments = [scriptURL.path, "\(pid)", staged.path, installedApp.path, logFileURL.path,
                          stagingDir.appendingPathComponent(Self.failureFileName).path]
        task.standardOutput = FileHandle.nullDevice
        task.standardError  = FileHandle.nullDevice
        try task.run()
        handedOver = true

        onProgress(1.0)
        // Quit ourselves so the helper can move the new bundle into place.
        // NSApp.terminate alone is unreliable for SwiftUI apps that own a
        // MenuBarExtra — the menu bar scene can keep the run loop alive and
        // swallow the terminate request. We:
        //   1. Hop to main and ask AppKit to terminate immediately.
        //   2. If we're still alive 2 s later, hard-exit so the apply script
        //      stops waiting on our pid.
        // The apply script also SIGTERM/KILLs us after 60 s as a last resort,
        // but users should never have to wait that long.
        await MainActor.run {
            NSApp.terminate(nil)
        }
        let logPath = self.logFileURL.path
        DispatchQueue.main.asyncAfter(deadline: .now() + 2.0) {
            // applicationWillTerminate, which normally does this, never ran.
            HistoryStore.shared.flush(timeout: 3)
            let line = "[UpdateService \(ISO8601DateFormatter().string(from: Date()))] " +
                "graceful terminate did not exit — hard-exiting (exit 0)\n"
            if let data = line.data(using: .utf8),
               let handle = try? FileHandle(forWritingTo: URL(fileURLWithPath: logPath)) {
                _ = try? handle.seekToEnd()
                try? handle.write(contentsOf: data)
                try? handle.close()
            }
            exit(0)
        }
    }

    // MARK: - Before and after the swap

    /// Refuses, while this version is still running, to start an update whose
    /// last step cannot work.
    static func checkReplaceable(_ app: URL) throws {
        guard app.pathExtension == "app" else {
            throw UpdateError.installFailed("this copy of LAN Messenger is not an installed app.")
        }
        guard !app.path.contains("/AppTranslocation/") else {
            throw UpdateError.installFailed("move LAN Messenger to the Applications folder, reopen it, and try again.")
        }
        let folder = app.deletingLastPathComponent()
        guard FileManager.default.isWritableFile(atPath: folder.path) else {
            throw UpdateError.installFailed("you don’t have permission to change \(folder.path). "
                + "Ask an administrator to install the new version.")
        }
    }

    /// Hidden, and without the .app ending, so that nothing lists it as a
    /// second copy of the app while it waits.
    static func stagedURL(for app: URL) -> URL {
        app.deletingLastPathComponent()
            .appendingPathComponent(".\(app.deletingPathExtension().lastPathComponent).update")
    }

    struct PendingUpdate: Codable {
        let from: String
        let to: String
    }
    static let pendingFileName = "pending.json"
    static let failureFileName = "failure.txt"

    /// What to tell the user about the update this launch follows: nil when
    /// there was none or it worked. Clears the staging folder either way.
    func finishPreviousUpdate() -> String? {
        Self.finishPreviousUpdate(in: ConfigStore.shared.updateStagingDirectory, running: Self.appVersion)
    }

    static func finishPreviousUpdate(in stagingDir: URL, running version: String) -> String? {
        guard let data = try? Data(contentsOf: stagingDir.appendingPathComponent(pendingFileName)),
              let pending = try? JSONDecoder().decode(PendingUpdate.self, from: data) else { return nil }
        let reason = (try? String(contentsOf: stagingDir.appendingPathComponent(failureFileName), encoding: .utf8))?
            .trimmingCharacters(in: .whitespacesAndNewlines)
        try? FileManager.default.removeItem(at: stagingDir)
        guard compareVersions(version, pending.to) < 0 else {
            NetLogger.update(event: "log", reason: "Updated \(pending.from) → \(version)")
            return nil
        }
        let message = "The update to version \(pending.to) was not installed"
            + (reason.map { ": \($0)" } ?? "") + ". You still have version \(version)."
        NetLogger.update(event: "log", reason: message)
        return message
    }

    // MARK: - Checksum

    /// Where the sidecar for `info` can be. A combined release carries only the
    /// installers, so after the one the feed listed comes the address it always
    /// has on the per-platform release.
    static func sidecarCandidates(for info: UpdateInfo) -> [URL] {
        let perPlatform = info.downloadURL
            .deletingLastPathComponent().deletingLastPathComponent()
            .appendingPathComponent("macos-v\(info.version)")
            .appendingPathComponent(info.downloadURL.lastPathComponent + ".sha256")
        return [info.sha256URL, perPlatform].compactMap { $0 }
            .reduce(into: []) { if !$0.contains($1) { $0.append($1) } }
    }

    /// The hex SHA256 the download has to match. Throws rather than returning
    /// nothing: installing with only a size check is what this replaced.
    static func expectedSHA256(
        from candidates: [URL],
        retryDelays: [TimeInterval] = [1, 3],
        fetch: (URL) async throws -> (Data, Int)
    ) async throws -> String {
        var problem: String?
        for url in candidates {
            for delay in [0] + retryDelays {
                if delay > 0 { try await Task.sleep(nanoseconds: UInt64(delay * 1_000_000_000)) }
                do {
                    let (data, status) = try await fetch(url)
                    if status == 200 {
                        if let hex = parseSidecar(data) { return hex }
                        problem = "it is not a checksum file"
                        break
                    }
                    if status == 404 { break }
                    problem = "HTTP \(status)"
                } catch {
                    problem = error.localizedDescription
                }
            }
        }
        if let problem { throw UpdateError.checksumUnavailable(problem) }
        throw UpdateError.checksumMissing
    }

    /// "<hex>  <filename>" (sha256sum format) or just "<hex>".
    static func parseSidecar(_ data: Data) -> String? {
        String(decoding: data, as: UTF8.self)
            .components(separatedBy: CharacterSet.alphanumerics.inverted)
            .first { $0.count == 64 && $0.allSatisfy(\.isHexDigit) }?
            .lowercased()
    }

    // MARK: - Release picker

    private func pickLatestMac(releases: [[String: Any]]) -> (UpdateInfo, String)? {
        let nonDraft = releases.filter { ($0["draft"] as? Bool) != true }
        // Sort by Mac semantic version descending so newer versions are always
        // preferred over older ones, regardless of publish date or tag style.
        // This prevents old combined releases (which still carry a .zip) from
        // being picked over a newer per-platform pre-release whose combined
        // counterpart only ships a .pkg.
        let sorted = nonDraft.sorted { a, b in
            let av = Self.extractVersion(fromTag: (a["tag_name"] as? String) ?? "")
            let bv = Self.extractVersion(fromTag: (b["tag_name"] as? String) ?? "")
            let cmp = Self.compareVersions(av, bv)
            if cmp != 0 { return cmp > 0 }
            return ((a["published_at"] as? String) ?? "") > ((b["published_at"] as? String) ?? "")
        }
        for release in sorted {
            let tag = (release["tag_name"] as? String) ?? ""
            guard let assets = release["assets"] as? [[String: Any]] else { continue }
            let version = Self.extractVersion(fromTag: tag)
            guard !version.isEmpty else { continue }

            let macAsset = assets.first { asset in
                let name = ((asset["name"] as? String) ?? "").lowercased()
                return name.contains("macos") && name.hasSuffix(".zip")
            } ?? assets.first { asset in
                let name = ((asset["name"] as? String) ?? "").lowercased()
                return name.contains("mac") && name.hasSuffix(".zip")
            }
            guard let asset = macAsset,
                  let urlStr = asset["browser_download_url"] as? String,
                  let url = URL(string: urlStr) else { continue }

            let assetName = (asset["name"] as? String) ?? ""
            // Sidecars live on the per-platform pre-release; search all releases.
            let sha256URL = Self.findSidecarAcrossReleases(
                releases: sorted,
                sidecarFileName: "\(assetName).sha256"
            )

            let size = (asset["size"] as? Int64) ?? (asset["size"] as? Int).map(Int64.init) ?? 0
            // Every release between what is installed and what is being
            // offered, not just the newest one's body — see
            // `mergedReleaseNotes`.
            let notes = Self.mergedReleaseNotes(
                from: sorted.map { candidate in
                    (version: Self.extractVersion(fromTag: (candidate["tag_name"] as? String) ?? ""),
                     body: (candidate["body"] as? String) ?? "")
                },
                after: Self.appVersion,
                through: version
            )
            return (UpdateInfo(
                version: version,
                notes: notes,
                downloadURL: url,
                sha256URL: sha256URL,
                expectedSize: size
            ), version)
        }
        return nil
    }

    private static func findSidecarAcrossReleases(
        releases: [[String: Any]],
        sidecarFileName: String
    ) -> URL? {
        for release in releases {
            guard let assets = release["assets"] as? [[String: Any]] else { continue }
            for asset in assets {
                let name = (asset["name"] as? String) ?? ""
                if name != sidecarFileName { continue }
                if let urlStr = asset["browser_download_url"] as? String,
                   let url = URL(string: urlStr) {
                    return url
                }
            }
        }
        return nil
    }

    // MARK: - Release notes

    /// Strips the parts of a GitHub release body that belong on the release
    /// page rather than in an in-app changelog: everything from the first
    /// `---` rule or a `## Downloads` / `## Install` heading, plus a leading
    /// `## What's New` heading (combined releases carry one, per-platform
    /// pre-releases do not, and the panel already names the version).
    static func stripReleasePageSections(_ raw: String) -> String {
        var result: [String] = []
        for line in raw.components(separatedBy: "\n") {
            let t = line.trimmingCharacters(in: .whitespaces)
            if t == "---" || t.hasPrefix("## Downloads") || t.hasPrefix("## Install") {
                break
            }
            if result.isEmpty {
                if t.isEmpty { continue }
                if t.lowercased().hasPrefix("## what's new") { continue }
            }
            result.append(line)
        }
        while result.last?.trimmingCharacters(in: .whitespaces).isEmpty == true {
            result.removeLast()
        }
        return result.joined(separator: "\n")
    }

    /// Changelog for an update, covering *every* release between the running
    /// version and the one being offered — newest first, each under its own
    /// `## Version X.Y.Z` heading.
    ///
    /// Skipping releases is the ordinary case: anyone who has not opened the
    /// app for a week is several versions behind. Showing only the newest
    /// release's body hid every change made in between, so "what am I about to
    /// install" was only ever answered for the last hop.
    ///
    /// `releases` may list the same version twice — a per-platform pre-release
    /// and the combined release carry the same build — so versions are
    /// de-duplicated and the caller's ordering decides which body wins. A
    /// release whose body is empty after stripping loses to the duplicate that
    /// still has content.
    static func mergedReleaseNotes(
        from releases: [(version: String, body: String)],
        after currentVersion: String,
        through targetVersion: String
    ) -> String {
        // Stable version-descending order. `sorted(by:)` is not guaranteed
        // stable in Swift, so the original index is the explicit tiebreak.
        let candidates = releases.enumerated()
            .filter { _, release in
                !release.version.isEmpty
                    && compareVersions(release.version, currentVersion) > 0
                    && compareVersions(release.version, targetVersion) <= 0
            }
            .sorted { a, b in
                let cmp = compareVersions(a.element.version, b.element.version)
                return cmp != 0 ? cmp > 0 : a.offset < b.offset
            }

        var sections: [(version: String, body: String)] = []
        var seen = Set<String>()
        for (_, release) in candidates {
            guard !seen.contains(release.version) else { continue }
            let body = stripReleasePageSections(release.body)
            guard !body.trimmingCharacters(in: .whitespacesAndNewlines).isEmpty else { continue }
            seen.insert(release.version)
            sections.append((release.version, body))
        }

        // One hop reads better without a heading repeating what the panel
        // already says; two or more need to be told apart.
        if sections.count <= 1 { return sections.first?.body ?? "" }
        return sections
            .map { "## Version \($0.version)\n\n\($0.body)" }
            .joined(separator: "\n\n")
    }

    // MARK: - Helpers

    // Extracts the macOS X.Y.Z from "macos-vX.Y.Z" or
    // "release-winA.B.C-macX.Y.Z", and "" from a tag that names only Windows.
    //
    // The Windows-only rejection matters because the two platforms version
    // independently: without it "windows-v1.9.0" reads as macOS 1.9.0, and
    // that release's changelog lands in the macOS update panel under a version
    // macOS never had.
    static func extractVersion(fromTag tag: String) -> String {
        if let r = tag.range(of: "mac", options: [.caseInsensitive]) {
            let after = String(tag[r.upperBound...]).drop(while: { !$0.isNumber })
            let chars = after.prefix { $0.isNumber || $0 == "." }
            if !chars.isEmpty { return String(chars) }
        } else if tag.range(of: "win", options: [.caseInsensitive]) != nil {
            return ""
        }
        let chars = tag.drop(while: { !$0.isNumber }).prefix { $0.isNumber || $0 == "." }
        return String(chars)
    }

    // Returns >0 if a > b, <0 if a < b, 0 if equal.
    static func compareVersions(_ a: String, _ b: String) -> Int {
        let parse: (String) -> [Int] = { s in s.split(separator: ".").compactMap { Int($0) } }
        let av = parse(a), bv = parse(b)
        for i in 0..<max(av.count, bv.count) {
            let ai = i < av.count ? av[i] : 0
            let bi = i < bv.count ? bv[i] : 0
            if ai != bi { return ai - bi }
        }
        return 0
    }

    // Compute the lowercase hex SHA256 of a local file.
    private func sha256HexOf(url: URL) throws -> String {
        var hasher = SHA256()
        let handle = try FileHandle(forReadingFrom: url)
        defer { try? handle.close() }
        let chunkSize = 1024 * 1024
        while case let chunk = handle.readData(ofLength: chunkSize), !chunk.isEmpty {
            hasher.update(data: chunk)
        }
        return hasher.finalize().map { String(format: "%02x", $0) }.joined()
    }

    // Downloads a file using URLSession.download (efficient, OS-managed buffering)
    // with synthesized progress from content-length.
    private func downloadFile(from url: URL, to destination: URL, onProgress: @escaping (Double) -> Void) async throws {
        var request = URLRequest(url: url, timeoutInterval: 120)
        request.setValue("LanMessenger-macOS/\(Self.appVersion)", forHTTPHeaderField: "User-Agent")

        // Use bytes API so we get both a stream and content-length for progress.
        let (asyncBytes, response) = try await URLSession.shared.bytes(for: request)
        guard let http = response as? HTTPURLResponse, (200..<300).contains(http.statusCode) else {
            let code = (response as? HTTPURLResponse)?.statusCode ?? -1
            throw UpdateError.downloadFailed("HTTP \(code)")
        }

        let total = response.expectedContentLength
        FileManager.default.createFile(atPath: destination.path, contents: nil)
        let handle = try FileHandle(forWritingTo: destination)
        defer { try? handle.close() }

        var received: Int64 = 0
        var buf = Data(capacity: 65_536)
        var lastReport = Date()

        for try await byte in asyncBytes {
            buf.append(byte)
            if buf.count >= 65_536 {
                try handle.write(contentsOf: buf)
                received += Int64(buf.count)
                buf.removeAll(keepingCapacity: true)
                let now = Date()
                if total > 0, now.timeIntervalSince(lastReport) > 0.15 {
                    onProgress(min(0.99, Double(received) / Double(total)))
                    lastReport = now
                }
            }
        }
        if !buf.isEmpty {
            try handle.write(contentsOf: buf)
        }
        onProgress(1.0)
    }

    private func run(_ tool: String, _ arguments: [String]) async throws {
        try await withCheckedThrowingContinuation { (cont: CheckedContinuation<Void, Error>) in
            let task = Process()
            task.launchPath = tool
            task.arguments = arguments
            task.standardOutput = FileHandle.nullDevice
            task.standardError  = FileHandle.nullDevice
            task.terminationHandler = { proc in
                if proc.terminationStatus == 0 {
                    cont.resume()
                } else {
                    cont.resume(throwing: UpdateError.installFailed(
                        "\((tool as NSString).lastPathComponent) exited with \(proc.terminationStatus)"))
                }
            }
            do { try task.run() } catch { cont.resume(throwing: error) }
        }
    }

    private func locateAppBundle(in directory: URL) -> URL? {
        let fm = FileManager.default
        if let contents = try? fm.contentsOfDirectory(at: directory, includingPropertiesForKeys: nil) {
            if let app = contents.first(where: { $0.pathExtension == "app" }) { return app }
            for child in contents where child.hasDirectoryPath {
                if let nested = try? fm.contentsOfDirectory(at: child, includingPropertiesForKeys: nil)
                    .first(where: { $0.pathExtension == "app" }) { return nested }
            }
        }
        return nil
    }

    /// Waits for the old version to quit, renames the staged bundle into its
    /// place and opens it. Every other way out puts the old version back, opens
    /// that, and leaves the reason in the failure file for it to show.
    ///
    /// Arguments: pid, staged bundle, installed bundle, log, failure file, and
    /// the command that opens an app (tests pass their own).
    static let applyScript = #"""
        #!/bin/bash
        set -u

        PID="$1"
        NEW_APP="$2"
        DST="$3"
        LOG="$4"
        FAILURE="$5"
        OPEN="${6:-/usr/bin/open}"
        BACKUP="${DST}.backup.$$"

        log() { echo "[apply $$ $(date -u +%FT%TZ)] $*" >> "$LOG" 2>/dev/null || true; }

        fail() {
            log "ERROR: $1"
            echo "$1" > "$FAILURE"
            if [ -d "$BACKUP" ]; then
                log "putting the previous version back"
                [ -e "$DST" ] && rm -rf "$DST"
                mv "$BACKUP" "$DST" || log "ERROR: it is still at $BACKUP"
            fi
            rm -rf "$NEW_APP"
            log "relaunching the previous version"
            "$OPEN" "$DST" || log "WARN: open failed"
            exit 1
        }

        log "waiting for pid $PID to exit"
        # Swift caller asks AppKit to terminate immediately and then exit(0)s
        # after 2 s, so 10 s here is comfortably more than the happy path while
        # still being short enough that a stuck app doesn't make the user wait.
        for i in $(seq 1 20); do
            if ! kill -0 "$PID" 2>/dev/null; then break; fi
            sleep 0.5
        done
        if kill -0 "$PID" 2>/dev/null; then
            log "process $PID still running after 10s — sending SIGTERM"
            kill -TERM "$PID" 2>/dev/null || true
            sleep 2
            if kill -0 "$PID" 2>/dev/null; then
                log "process $PID still alive — sending SIGKILL"
                kill -9 "$PID" 2>/dev/null || true
                sleep 1
            fi
        fi

        # Determine the on-disk executable name from Info.plist so we handle
        # bundles whose folder is "LAN Messenger.app" (display name) but whose
        # executable is "LanMessenger" (target name). Falls back to filename.
        APP_EXEC=""
        if [ -f "$DST/Contents/Info.plist" ]; then
            APP_EXEC=$(/usr/libexec/PlistBuddy -c "Print :CFBundleExecutable" \
                "$DST/Contents/Info.plist" 2>/dev/null || true)
        fi
        [ -z "$APP_EXEC" ] && APP_EXEC="$(basename "$DST" .app)"

        OTHERS=$(pgrep -x "$APP_EXEC" 2>/dev/null || true)
        if [ -n "$OTHERS" ]; then
            log "killing remaining $APP_EXEC instances: $OTHERS"
            pkill -TERM -x "$APP_EXEC" 2>/dev/null || true
            sleep 1
            pkill -9 -x "$APP_EXEC" 2>/dev/null || true
            sleep 0.5
        fi

        [ -d "$NEW_APP" ] || fail "the new version is missing"

        if [ -d "$DST" ]; then
            log "moving the current app to: $BACKUP"
            mv "$DST" "$BACKUP" || fail "the current version could not be moved aside"
        fi

        log "moving the new version into place: $NEW_APP → $DST"
        mv "$NEW_APP" "$DST" || fail "the new version could not be put in place"

        if /usr/bin/codesign --verify --no-strict "$DST" >> "$LOG" 2>&1; then
            log "codesign verify ok"
        else
            fail "the new version did not pass its signature check"
        fi

        # Re-register with Launch Services so Spotlight/Finder/Dock pick up
        # the new bundle metadata (icon, version, capabilities) without
        # waiting for the periodic Launch Services rebuild. Not for a test's
        # stand-in app, which has no business in that database.
        if [ $# -lt 6 ]; then
            /System/Library/Frameworks/CoreServices.framework/Frameworks/LaunchServices.framework/Support/lsregister \
                -f -R "$DST" >/dev/null 2>&1 || true
        fi

        # open answers with an error when macOS will not run the app at all, but
        # sometimes also for a moment after a swap, so one refusal is not final.
        log "relaunching $DST"
        "$OPEN" "$DST" || { sleep 1; "$OPEN" "$DST"; } || { sleep 2; "$OPEN" "$DST"; } \
            || fail "macOS could not open the new version"

        rm -rf "$BACKUP"
        log "done"
        """#

    private func log(_ message: String) {
        // Route through NetLogger's `update` channel rather than writing the
        // file by hand. The hand-rolled path had no rotation (it grew forever)
        // and, because `update.log` was not a known channel, "Export Logs" left
        // it out of the bundle entirely — update failures were invisible in
        // every support report.
        NetLogger.update(event: "log", reason: message)
    }
}
