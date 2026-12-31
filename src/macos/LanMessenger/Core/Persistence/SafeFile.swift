import Foundation

/// Reads and writes a file the user cannot get back: `config.json` (contacts,
/// queues) and `history.enc`.
///
/// Both used to be loaded with `try?`, which made "there is no file", "the file
/// could not be opened just now" and "the file is damaged" the same thing: start
/// empty, and let the next save write that emptiness over the original. The
/// three are different outcomes here, and only the first one means a new user.
///
/// Next to the file itself this keeps `<name>.bak`, a copy of the last good
/// save, and at most `maxKept` copies named `<name>.unreadable-<date>` of files
/// that could not be read. Older versions of the app ignore both. Mirrors
/// `SafeFile.cs`.
final class SafeFile {

    enum Outcome<Value> {
        /// Nothing on disk and no backup: a first run.
        case missing
        case loaded(Value)
        /// Loaded except for some entries. The untouched original is in `kept`.
        case partial(Value, kept: URL)
        /// The file was damaged or gone and its backup was used instead.
        case restored(Value, kept: URL?)
        /// Damaged, with no backup that can be read. The original is in `kept`.
        case lost(kept: URL)
        /// It exists but could not be opened. Nothing was changed, and nothing
        /// may be saved over it.
        case blocked(String)
    }

    /// `complete` is false when part of the file had to be left out.
    typealias Decoded<Value> = (value: Value, complete: Bool)

    static let maxKept = 5

    let url: URL
    var backupURL: URL { url.appendingPathExtension("bak") }

    /// Waits between attempts to open a file that exists. A virus scanner, a
    /// sync client or a volume still mounting is gone within a second or two.
    private let retryDelays: [TimeInterval]
    private let lock = NSLock()

    init(url: URL, retryDelays: [TimeInterval] = [0.1, 0.4, 1.0]) {
        self.url = url
        self.retryDelays = retryDelays
    }

    // MARK: - Load

    func load<Value>(_ decode: (Data) throws -> Decoded<Value>) -> Outcome<Value> {
        switch read(url) {
        case .failed(let reason):
            return .blocked(reason)

        case .missing:
            switch read(backupURL) {
            case .missing:
                return .missing
            case .failed(let reason):
                return .blocked(reason)
            case .data(let data):
                if let decoded = attempt(decode, data, backupURL) {
                    write(data)
                    log("\(url.lastPathComponent) was gone; restored from its backup")
                    return .restored(decoded.value, kept: nil)
                }
                guard let kept = keep(backupURL, moving: true) else {
                    return .blocked("its backup is damaged and could not be moved aside")
                }
                return .lost(kept: kept)
            }

        case .data(let data):
            if let decoded = attempt(decode, data, url) {
                guard !decoded.complete else {
                    // Also covers the first launch after an update, and one
                    // after an older version saved without touching the backup.
                    if (try? Data(contentsOf: backupURL)) != data { _ = replace(backupURL, with: data) }
                    return .loaded(decoded.value)
                }
                guard let kept = keep(url, moving: false) else {
                    return .blocked("part of it is damaged and a copy could not be made")
                }
                return .partial(decoded.value, kept: kept)
            }

            let backup = read(backupURL)
            if case .failed(let reason) = backup { return .blocked(reason) }
            guard let kept = keep(url, moving: true) else {
                return .blocked("it is damaged and could not be moved aside")
            }
            if case .data(let data) = backup {
                if let decoded = attempt(decode, data, backupURL) {
                    write(data)
                    log("\(url.lastPathComponent) was damaged; restored from its backup")
                    return .restored(decoded.value, kept: kept)
                }
                _ = keep(backupURL, moving: true)
            }
            return .lost(kept: kept)
        }
    }

    private enum ReadResult {
        case missing
        case data(Data)
        case failed(String)
    }

    private func read(_ url: URL) -> ReadResult {
        var reason = ""
        for delay in [0] + retryDelays {
            if delay > 0 { Thread.sleep(forTimeInterval: delay) }
            do {
                return .data(try Data(contentsOf: url))
            } catch let error as CocoaError where error.code == .fileReadNoSuchFile {
                // attributesOfItem does not follow links, so a link to a disk
                // that is not mounted is told apart from no file at all.
                guard (try? FileManager.default.attributesOfItem(atPath: url.path)) != nil else {
                    return .missing
                }
                reason = "it is a link to something that is not there"
            } catch {
                reason = error.localizedDescription
            }
        }
        log("\(url.lastPathComponent) exists but could not be read: \(reason)")
        return .failed(reason)
    }

    private func attempt<Value>(_ decode: (Data) throws -> Decoded<Value>,
                                _ data: Data, _ source: URL) -> Decoded<Value>? {
        do {
            return try decode(data)
        } catch {
            log("\(source.lastPathComponent) (\(data.count) bytes) could not be decoded: \(error)")
            return nil
        }
    }

    // MARK: - Save

    /// Replaces the file, then its backup with the same bytes. Each is written
    /// beside its target and renamed over it, so a crash or a full disk leaves
    /// the previous version. False, and a log line, when the file itself could
    /// not be replaced.
    @discardableResult
    func write(_ data: Data) -> Bool {
        lock.lock()
        defer { lock.unlock() }
        guard replace(url, with: data) else { return false }
        _ = replace(backupURL, with: data)
        return true
    }

    private func replace(_ target: URL, with data: Data) -> Bool {
        let fm = FileManager.default
        // Renaming over a link would replace the link, not the file.
        let target = target.resolvingSymlinksInPath()
        let temp = target.appendingPathExtension("tmp")
        do {
            try data.write(to: temp)
            if let mode = try? fm.attributesOfItem(atPath: target.path)[.posixPermissions] {
                try? fm.setAttributes([.posixPermissions: mode], ofItemAtPath: temp.path)
            }
            // The contents have to reach the disk before the rename does, or a
            // power cut can leave the new name on an empty file.
            let handle = try FileHandle(forWritingTo: temp)
            try handle.synchronize()
            try handle.close()
            guard rename(temp.path, target.path) == 0 else {
                throw POSIXError(POSIXErrorCode(rawValue: errno) ?? .EIO)
            }
            return true
        } catch {
            try? fm.removeItem(at: temp)
            NetLogger.error("Storage", "could not write \(target.lastPathComponent): \(error.localizedDescription)")
            return false
        }
    }

    // MARK: - Copies of unreadable files

    private func keep(_ source: URL, moving: Bool) -> URL? {
        let fm = FileManager.default
        let formatter = DateFormatter()
        formatter.locale = Locale(identifier: "en_US_POSIX")
        formatter.dateFormat = "yyyyMMdd-HHmmss"
        let prefix = source.lastPathComponent + ".unreadable-"
        let folder = source.deletingLastPathComponent()
        let stem = prefix + formatter.string(from: Date())
        var target = folder.appendingPathComponent(stem)
        for n in 2..<100 where fm.fileExists(atPath: target.path) {
            target = folder.appendingPathComponent("\(stem)-\(n)")
        }
        do {
            if moving {
                try fm.moveItem(at: source, to: target)
            } else {
                try fm.copyItem(at: source, to: target)
            }
        } catch {
            log("could not keep \(source.lastPathComponent) as \(target.lastPathComponent): \(error.localizedDescription)")
            return nil
        }
        log("kept the original as \(target.lastPathComponent)")

        // The oldest copy is the likeliest to hold what the user is missing, so
        // it stays, and so does the one just made; those in between go first.
        var others = ((try? fm.contentsOfDirectory(atPath: folder.path)) ?? [])
            .filter { $0.hasPrefix(prefix) && $0 != target.lastPathComponent }
            .sorted()
        while others.count >= Self.maxKept {
            try? fm.removeItem(at: folder.appendingPathComponent(others.remove(at: 1)))
        }
        return target
    }

    private func log(_ message: String) {
        NetLogger.warn("Storage", message)
    }
}
