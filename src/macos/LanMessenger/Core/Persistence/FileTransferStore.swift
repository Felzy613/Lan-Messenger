import Foundation

// Tracks in-progress incoming file transfers.
// Each transfer is identified by (senderIP, transferId) — the connection it is
// arriving on. Which conversation it belongs to is `senderPublicKeyB64`.

struct IncomingTransfer {
    let transferId: String
    let filename: String
    let totalSize: Int64
    let senderPublicKeyB64: String
    let tempURL: URL
    var fileHandle: FileHandle?
    var bytesReceived: Int64 = 0
}

final class FileTransferStore {

    static let shared = FileTransferStore()

    private(set) var activeOutgoing: Set<String> = []   // peer keys with an active transfer

    // Incoming transfers in progress: (senderIP, transferId) → state
    private(set) var incoming: [TransferKey: IncomingTransfer] = [:]

    private init() {}

    // MARK: - Incoming

    struct TransferKey: Hashable {
        let ip: String
        let transferId: String
    }

    func beginIncoming(
        transferId: String,
        filename: String,
        size: Int64,
        senderIP: String,
        senderPublicKeyB64: String,
        inboxDir: URL
    ) -> IncomingTransfer? {
        let safe = PacketValidator.sanitizeFilename(filename)
        let tempName = "\(transferId)_\(safe).part"
        // Both halves came from the peer. One path component, or nothing: a
        // separator in either would create or empty a file outside the inbox.
        // Bytes, because a "/" with a combining accent is a different Character.
        guard !tempName.utf8.contains(UInt8(ascii: "/")) else { return nil }
        let tempURL = inboxDir.appendingPathComponent(tempName)

        try? FileManager.default.createDirectory(at: inboxDir, withIntermediateDirectories: true)
        FileManager.default.createFile(atPath: tempURL.path, contents: nil)
        guard let handle = try? FileHandle(forWritingTo: tempURL) else { return nil }

        let transfer = IncomingTransfer(
            transferId: transferId,
            filename: safe,
            totalSize: size,
            senderPublicKeyB64: senderPublicKeyB64,
            tempURL: tempURL,
            fileHandle: handle
        )
        incoming[TransferKey(ip: senderIP, transferId: transferId)] = transfer
        return transfer
    }

    // Called from the main actor with the coalesced byte count from ChunkQueueState.
    // Sets an absolute value (not an increment) so that throttled updates don't drift.
    func setBytesReceived(_ bytes: Int64, forKey key: TransferKey) {
        guard var transfer = incoming[key] else { return }
        transfer.bytesReceived = bytes
        incoming[key] = transfer
    }

    // Finalizes the transfer: closes the handle, moves temp to final name (deduped).
    // Returns the URL where the file now lives (final path on success, temp path
    // as a fallback when the move fails so the caller always gets a real file),
    // or nil when the last of it could not be written, with nothing left behind.
    func finalizeIncoming(key: TransferKey, inboxDir: URL) -> URL? {
        guard let transfer = incoming.removeValue(forKey: key) else { return nil }
        do {
            // Not closeFile(): a full network volume can report it only here.
            try transfer.fileHandle?.close()
        } catch {
            NetLogger.error("FileTransfer",
                "finalizeIncoming: closing '\(transfer.tempURL.lastPathComponent)' failed: \(error.localizedDescription)")
            try? FileManager.default.removeItem(at: transfer.tempURL)
            return nil
        }
        Self.markQuarantined(transfer.tempURL)

        let finalURL = uniqueURL(inboxDir: inboxDir, filename: transfer.filename)
        do {
            try FileManager.default.moveItem(at: transfer.tempURL, to: finalURL)
            return finalURL
        } catch {
            // The received data is intact at the temp path. Return it so the
            // message bubble at least points to a real file instead of a
            // missing one. Log the failure so it can be diagnosed.
            NetLogger.error("FileTransfer",
                "finalizeIncoming: move '\(transfer.tempURL.lastPathComponent)'" +
                " → '\(finalURL.lastPathComponent)' failed: \(error.localizedDescription)")
            return transfer.tempURL
        }
    }

    func cancelIncoming(key: TransferKey) {
        guard let transfer = incoming.removeValue(forKey: key) else { return }
        try? transfer.fileHandle?.close()
        try? FileManager.default.removeItem(at: transfer.tempURL)
    }

    /// Marks a received file the way a browser marks a download, so macOS
    /// checks an app or a script in it before running it the first time.
    ///
    /// The attribute is written directly. The `URLResourceValues` route would
    /// also enter every received file in the user's system-wide download log.
    /// Best effort: a volume without extended attributes still gets its file.
    static func markQuarantined(_ url: URL) {
        let value = "0081;" + String(Int(Date().timeIntervalSince1970), radix: 16) + ";LAN Messenger;"
        if setxattr(url.path, "com.apple.quarantine", value, value.utf8.count, 0, 0) != 0 {
            NetLogger.warn("FileTransfer",
                "could not quarantine '\(url.lastPathComponent)': \(String(cString: strerror(errno)))")
        }
    }

    /// Whether `name` is one this app gives a file it is still receiving.
    static func isPartName(_ name: String) -> Bool {
        name.range(of: #"\A[0-9a-f]{32}_.+\.part\z"#, options: .regularExpression) != nil
    }

    /// What interrupted transfers may have left in the inbox. Off the main
    /// thread: the inbox can be a slow network folder, or one macOS asks the
    /// user about before it lets an app look inside.
    ///
    /// It can also be any folder the user picked, Downloads included, so only
    /// ordinary files with our own temp name, directly inside it, are listed.
    static func unfinishedFiles(in inboxDir: URL) -> [URL] {
        let files = (try? FileManager.default.contentsOfDirectory(
            at: inboxDir, includingPropertiesForKeys: [.isRegularFileKey])) ?? []
        return files.filter {
            isPartName($0.lastPathComponent)
                && (try? $0.resourceValues(forKeys: [.isRegularFileKey]))?.isRegularFile == true
        }
    }

    /// Deletes those files, except any that is arriving right now and any
    /// named in `keeping`: when the final rename fails, the temp file *is* the
    /// received file, and history points at it.
    func removeUnfinished(_ files: [URL], keeping: Set<String>) {
        let arriving = Set(incoming.values.map { $0.tempURL.lastPathComponent })
        let removed = files.filter {
            let name = $0.lastPathComponent
            return !arriving.contains(name) && !keeping.contains(name)
                && (try? FileManager.default.removeItem(at: $0)) != nil
        }
        if !removed.isEmpty {
            NetLogger.info("FileTransfer", "removed \(removed.count) unfinished file(s) from the inbox")
        }
    }

    // MARK: - Outgoing
    //
    // The queue is `pending_files` in the config, and nothing else. It used to
    // be moved into memory when the peer appeared, so quitting before a file
    // had gone out lost it without a word. Keyed by the peer's identity key,
    // never by address: a file waits for that device, and the address it will
    // be sent to is looked up when it is sent.

    static func newTransferID() -> String {
        UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
    }

    func enqueue(_ item: PendingFileConfig) {
        ConfigStore.shared.config.pendingFiles.append(item)
        ConfigStore.shared.save()
    }

    func nextOutgoing(forPeer peer: String) -> PendingFileConfig? {
        ConfigStore.shared.config.pendingFiles.first { $0.peerPublicKeyB64 == peer && $0.transferId != nil }
    }

    func removeOutgoing(id: String) {
        ConfigStore.shared.config.pendingFiles.removeAll { $0.transferId == id }
        ConfigStore.shared.save()
    }

    func renameOutgoing(from old: String, to new: String) {
        guard let i = ConfigStore.shared.config.pendingFiles.firstIndex(where: { $0.transferId == old }) else { return }
        ConfigStore.shared.config.pendingFiles[i].transferId = new
        ConfigStore.shared.save()
    }

    /// Lets the peer's other files go first.
    func moveOutgoingToBack(id: String) {
        guard let i = ConfigStore.shared.config.pendingFiles.firstIndex(where: { $0.transferId == id }) else { return }
        ConfigStore.shared.config.pendingFiles.append(ConfigStore.shared.config.pendingFiles.remove(at: i))
        ConfigStore.shared.save()
    }

    func markTransferStarted(peer: String) {
        activeOutgoing.insert(peer)
    }

    func markTransferFinished(peer: String) {
        activeOutgoing.remove(peer)
    }

    // MARK: - Helpers

    private func uniqueURL(inboxDir: URL, filename: String) -> URL {
        let base = inboxDir.appendingPathComponent(filename)
        if !FileManager.default.fileExists(atPath: base.path) { return base }
        let stem = base.deletingPathExtension().lastPathComponent
        let ext = base.pathExtension
        for i in 1...999 {
            let candidate = inboxDir.appendingPathComponent(ext.isEmpty ? "\(stem)_\(i)" : "\(stem)_\(i).\(ext)")
            if !FileManager.default.fileExists(atPath: candidate.path) { return candidate }
        }
        let fallback = stem + "_" + UUID().uuidString.prefix(8)
        return inboxDir.appendingPathComponent(ext.isEmpty ? fallback : "\(fallback).\(ext)")
    }
}
