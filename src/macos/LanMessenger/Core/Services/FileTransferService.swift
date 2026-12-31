import CryptoKit
import Foundation

// Handles outgoing file transfers (one at a time per peer) and incoming file reassembly.
// Outgoing: open a fresh TCP connection per file, send file_start / file_chunks / file_end.
// Incoming: receive chunks via the shared TCP listener, write to temp, finalize on file_end.
//
// Threading model
// ───────────────
//  • All public API, callbacks, and queue-management run on @MainActor.
//  • Outgoing I/O (socket connect, Darwin.send loop) runs on `sendQueue` — a dedicated
//    serial DispatchQueue designed for blocking syscalls. This keeps blocking work off
//    Swift's cooperative thread pool so other async work stays responsive.
//  • Incoming chunk decrypt + disk write runs on `chunkQueue` (serial). The serial
//    discipline preserves TCP chunk ordering without a sequence number.
//  • Per-chunk byte counting and throttle checks run on `chunkQueue` via ChunkQueueState.
//    Only throttled progress callbacks hop to the main thread (~12 Hz), eliminating the
//    per-chunk main-thread dispatch that previously caused UI freezes on large transfers.
//  • Progress/complete/error callbacks are always delivered on the main thread via
//    DispatchQueue.main.async — fire-and-forget so they never block the send loop.

@MainActor
final class FileTransferService {

    static let shared = FileTransferService()

    // Every callback names the peer by identity key — the conversation the
    // transfer belongs to — never by the address it travelled over.
    var onProgress:     ((String, String, Int64, Int64) -> Void)?          // peer, label, bytes, total
    /// Nothing is moving for this peer any more, however it went.
    var onTransferEnded: ((String) -> Void)?                               // peer
    /// An outgoing file's bubble has a new status, with a reason if it failed.
    var onOutgoingStatus: ((String, String, String, String?) -> Void)?     // peer, transferId, status, reason
    /// An outgoing file is about to be sent again under a new id.
    var onOutgoingRenamed: ((String, String, String) -> Void)?             // peer, old id, new id
    var onIncomingFile: ((IncomingFile) -> Void)?
    var onIncomingFailed: ((IncomingFailure) -> Void)?

    struct IncomingFile {
        let peer, address, sender, transferId: String
        /// The name it was sent under; `url` may carry a `_1`.
        let filename: String
        let url: URL
    }

    struct IncomingFailure {
        let peer, sender, transferId, filename, reason: String
    }

    /// Whether `key` is known to be at `ip` — set by AppModel. Consulted only
    /// for an empty file: every chunk proves the sender's key by decrypting
    /// under it, and a transfer with no chunks proves nothing, so it is taken
    /// only from an address that key already lives at.
    var isBoundAddress: ((_ key: String, _ ip: String) -> Bool)?

    // Coalesces incoming progress callbacks to ~12 Hz per transfer.
    // Lives on chunkQueue; no main-thread access after init.
    private let chunkState = ChunkQueueState()
    private let progressInterval: TimeInterval = 0.08

    // Wall-clock start time per active incoming transfer, to compute
    // duration_ms and bytes_per_sec for the structured "complete" log event,
    // and the sender's name, for the bubble if it fails.  Cleared on
    // completion / failure.
    private var incomingInfo: [FileTransferStore.TransferKey: (startedAt: Date, sender: String)] = [:]

    // Serial queue: preserves TCP chunk ordering during decrypt + write.
    // handleFileEnd is routed through here too so finalization always
    // happens after the last chunk write completes.
    private let chunkQueue = DispatchQueue(label: "com.dave.lanmessenger.file-chunks", qos: .utility)

    // Dedicated queue for blocking outgoing I/O.  Blocking Darwin.send() here is
    // intentional and safe; it must never be called from the cooperative thread pool.
    private let sendQueue  = DispatchQueue(label: "com.dave.lanmessenger.file-send", qos: .userInitiated)

    // Last failed outgoing attempt per peer. retryQueue is invoked on every
    // discovery heartbeat (~1.5 s) via deliverPendingFiles; without a cooldown,
    // a peer that accepts UDP discovery but rejects/times out TCP would be
    // re-attempted back-to-back with a 10 s connect-timeout each time.
    private var lastSendFailureAt: [String: Date] = [:]
    var sendRetryCooldown: TimeInterval = 15

    // Ids no byte has been sent under. Everything else, including whatever was
    // still queued when the app last quit, may have reached the peer in part
    // and needs a new id to be sent again: a Windows peer up to 2.2.5 keeps an
    // interrupted transfer's temp file open until it is restarted, cannot
    // create a second one of the same name, and drops the retry without a word.
    private var unusedIds: Set<String> = []

    // Files the user deleted from the chat while they were on their way.
    private let cancelled = CancelledTransfers()

    // Replaced by the tests: the real key lives in the user's Keychain, and
    // the real port may be in use by the running app.
    var ownKeys: () -> (Curve25519.KeyAgreement.PrivateKey, String) = {
        (KeyManager.shared.privateKey, KeyManager.shared.publicKeyB64)
    }
    var peerPort = 54232

    private init() {}

    // MARK: - Receive (called from NetworkCoordinator via AppModel)

    func handlePacket(_ packet: ValidatedPacket) {
        switch packet {
        case .fileStart(let pkt, let ip): handleFileStart(pkt, fromIP: ip)
        case .fileChunk(let pkt, let ip): handleFileChunk(pkt, fromIP: ip)
        case .fileEnd(let pkt, let ip):   handleFileEnd(pkt, fromIP: ip)
        default: break
        }
    }

    private func handleFileStart(_ pkt: FileStartPacket, fromIP ip: String) {
        let inboxDir = ConfigStore.shared.inboxDirectory
        let safe     = PacketValidator.sanitizeFilename(pkt.filename)
        let peer     = pkt.senderPublicKeyB64
        guard PeerID.isKey(peer) else {
            NetLogger.fileTransfer(
                event: "failed", transferId: pkt.transferId, peer: ip,
                direction: "incoming", filename: safe, size: pkt.size,
                reason: "no usable sender key"
            )
            return
        }

        NetLogger.fileTransfer(
            event: "start", transferId: pkt.transferId, peer: ip,
            direction: "incoming", filename: safe, size: pkt.size,
            mime: Self.mimeFromFilename(safe)
        )

        let key = FileTransferStore.TransferKey(ip: ip, transferId: pkt.transferId)
        // A second start would truncate the file the first is still writing.
        guard FileTransferStore.shared.incoming[key] == nil else {
            NetLogger.warn("FileTransfer", "[\(pkt.transferId)] file_start repeated by \(ip) — ignored")
            return
        }
        guard FileTransferStore.shared.beginIncoming(
            transferId:         pkt.transferId,
            filename:           pkt.filename,
            size:               pkt.size,
            senderIP:           ip,
            senderPublicKeyB64: pkt.senderPublicKeyB64,
            inboxDir:           inboxDir
        ) != nil else {
            NetLogger.fileTransfer(
                event: "failed", transferId: pkt.transferId, peer: ip,
                direction: "incoming", filename: safe, size: pkt.size,
                reason: "cannot create temp file — disk full or permission denied"
            )
            reportIncomingFailure(peer: peer, ip: ip, sender: pkt.sender, transferId: pkt.transferId,
                                  filename: safe, reason: FileFailure.notSaved, proven: false)
            return
        }
        incomingInfo[key] = (Date(), pkt.sender)
        onProgress?(peer, "Receiving \(safe)", 0, pkt.size)
    }

    private func handleFileChunk(_ pkt: FileChunkPacket, fromIP ip: String) {
        let key = FileTransferStore.TransferKey(ip: ip, transferId: pkt.transferId)
        guard let transfer   = FileTransferStore.shared.incoming[key],
              let fileHandle = transfer.fileHandle else { return }

        // Capture everything needed before leaving the main actor — including
        // our own private key, so the background queue never touches a
        // main-actor-owned singleton (data race / actor-isolation violation).
        let nonce        = pkt.nonce
        let ciphertext   = pkt.ciphertext
        let transferId   = pkt.transferId
        let senderKey    = transfer.senderPublicKeyB64
        let filename     = transfer.filename
        let totalSize    = transfer.totalSize
        let interval     = progressInterval
        let myPrivateKey = ownKeys().0

        // Decrypt and write on the serial background queue so the main thread stays
        // free. The serial queue preserves TCP chunk ordering.
        // ChunkQueueState is only ever accessed from within chunkQueue.async blocks;
        // serial dispatch provides the required mutual exclusion.
        chunkQueue.async { [weak self] in
            // The first failure ends a transfer. Whatever else was already on
            // its way when it happened is dropped here.
            guard let self, !self.chunkState.hasFailed(key) else { return }
            let aad = Data(transferId.utf8)
            guard let plaintext = try? SessionCrypto.decryptFromPeer(
                myPrivate:          myPrivateKey,
                peerPublicKeyB64:   senderKey,
                nonceB64:           nonce,
                ciphertextB64:      ciphertext,
                aad:                aad
            ) else {
                // A file with a chunk missing is corrupt, and one where no
                // chunk opens was never from the key it named.
                self.failIncoming(key, reason: FileFailure.damaged, log: "chunk decrypt failed")
                return
            }

            let count = Int64(plaintext.count)
            guard self.chunkState.received(key) + count <= totalSize else {
                self.failIncoming(key, reason: FileFailure.damaged, log: "more data than announced")
                return
            }
            do {
                // The throwing call. `write(_:)` raises an Objective-C
                // exception when the disk is full, which ends the app.
                try fileHandle.write(contentsOf: plaintext)
            } catch {
                self.failIncoming(key, reason: FileFailure.notSaved,
                                  log: "write failed: \(error.localizedDescription)")
                return
            }

            // Update byte counter and check throttle entirely on chunkQueue — no
            // main-thread hop per chunk. Only when the throttle fires do we push a
            // single progress event to main. For a 100 MB file (~1600 chunks at LAN
            // speed) this reduces main-thread dispatches from 1600 to ~96.
            let (received, shouldReport) = self.chunkState.addBytes(
                count,
                forKey: key,
                totalSize: totalSize,
                interval: interval
            )

            guard shouldReport else { return }
            let bytes = received  // copy for main-thread capture
            NetLogger.debug("FileTransfer",
                "progress dir=incoming transfer_id=\(transferId) recv=\(bytes) size=\(totalSize)")
            DispatchQueue.main.async { [weak self] in
                guard let self else { return }
                FileTransferStore.shared.setBytesReceived(bytes, forKey: key)
                self.onProgress?(senderKey, "Receiving \(filename)", bytes, totalSize)
            }
        }
    }

    private func handleFileEnd(_ pkt: FileEndPacket, fromIP ip: String) {
        let key = FileTransferStore.TransferKey(ip: ip, transferId: pkt.transferId)
        guard let transfer = FileTransferStore.shared.incoming[key] else { return }
        let filename   = transfer.filename
        let sender     = pkt.sender
        let transferId = pkt.transferId
        let peer       = transfer.senderPublicKeyB64
        let totalSize  = transfer.totalSize

        // Route through chunkQueue so finalization runs only after the last
        // chunk write has completed (serial queue drains in arrival order).
        chunkQueue.async { [weak self] in
            guard let self else { return }
            guard !self.chunkState.hasFailed(key) else { return }
            let received = self.chunkState.received(key)
            guard received == totalSize else {
                self.failIncoming(key, reason: FileFailure.incomplete,
                                  log: "ended at \(received) of \(totalSize) bytes")
                return
            }
            self.chunkState.remove(key)  // clean up tracker before main hop
            NetLogger.debug("FileTransfer",
                "all chunks received transfer_id=\(transferId) — finalizing")
            DispatchQueue.main.async { [weak self] in
                guard let self else { return }
                // Chunks that decrypted are what prove the sender's key. An
                // empty file has none, so it is taken only from an address
                // that key is already known at.
                if totalSize == 0, self.isBoundAddress?(peer, ip) == false {
                    self.dropIncoming(key, reason: FileFailure.damaged, proven: false,
                                      log: "empty file from an address \(peer.prefix(8)) is not known at")
                    return
                }
                guard let finalURL = FileTransferStore.shared.finalizeIncoming(
                    key:      key,
                    inboxDir: ConfigStore.shared.inboxDirectory
                ) else {
                    self.incomingInfo.removeValue(forKey: key)
                    NetLogger.fileTransfer(
                        event: "failed", transferId: transferId, peer: ip,
                        direction: "incoming", filename: filename,
                        reason: "finalize failed"
                    )
                    self.reportIncomingFailure(peer: peer, ip: ip, sender: sender, transferId: transferId,
                                               filename: filename, reason: FileFailure.notSaved, proven: true)
                    return
                }
                let startedAt = self.incomingInfo.removeValue(forKey: key)?.startedAt
                let durationMs = startedAt.map { Int(Date().timeIntervalSince($0) * 1000) }
                let bps: Double? = {
                    guard let ms = durationMs, ms > 0 else { return nil }
                    return Double(totalSize) * 1000.0 / Double(ms)
                }()
                NetLogger.fileTransfer(
                    event: "complete", transferId: transferId, peer: ip,
                    direction: "incoming", filename: filename, size: totalSize,
                    mime: Self.mimeFromFilename(filename),
                    durationMs: durationMs, bytesPerSec: bps
                )
                self.onTransferEnded?(peer)
                self.onIncomingFile?(IncomingFile(peer: peer, address: ip, sender: sender,
                                                  transferId: transferId, filename: filename, url: finalURL))
            }
        }
    }

    /// The connection these transfers were arriving on has ended, or stalled
    /// for so long that it was closed. A file still open then has lost its
    /// sender: it will never see a `file_end`.
    func connectionEnded(from ip: String, transferIds: [String]) {
        for id in transferIds {
            let key = FileTransferStore.TransferKey(ip: ip, transferId: id)
            guard FileTransferStore.shared.incoming[key] != nil else { continue }
            // Through chunkQueue like file_end, so that a file whose last
            // chunks and end are still being worked through is finished first.
            chunkQueue.async { [weak self] in
                guard let self, !self.chunkState.hasFailed(key) else { return }
                let proven = self.chunkState.received(key) > 0
                DispatchQueue.main.async { [weak self] in
                    self?.dropIncoming(key, reason: FileFailure.connectionLost, proven: proven,
                                       log: "connection ended before file_end")
                }
            }
        }
    }

    /// Ends an incoming transfer from `chunkQueue`.
    private func failIncoming(_ key: FileTransferStore.TransferKey, reason: String, log: String) {
        let proven = chunkState.received(key) > 0
        chunkState.markFailed(key)
        DispatchQueue.main.async { [weak self] in
            self?.dropIncoming(key, reason: reason, proven: proven, log: log)
        }
    }

    /// Abandons an incoming transfer: deletes what arrived, clears the banner
    /// and says so in the conversation. No receipt goes out, so the sender's
    /// ticks never claim that it was delivered.
    private func dropIncoming(_ key: FileTransferStore.TransferKey, reason: String, proven: Bool, log: String) {
        guard let transfer = FileTransferStore.shared.incoming[key] else { return }
        FileTransferStore.shared.cancelIncoming(key: key)
        let sender = incomingInfo.removeValue(forKey: key)?.sender ?? ""
        // Behind any chunk queued before the transfer was forgotten above.
        chunkQueue.async { [weak self] in self?.chunkState.remove(key) }
        NetLogger.fileTransfer(
            event: "failed", transferId: key.transferId, peer: key.ip,
            direction: "incoming", filename: transfer.filename, size: transfer.totalSize, reason: log
        )
        reportIncomingFailure(peer: transfer.senderPublicKeyB64, ip: key.ip, sender: sender,
                              transferId: key.transferId, filename: transfer.filename,
                              reason: reason, proven: proven)
    }

    /// `file_start` only claims a key. A failure is written into that key's
    /// conversation once a chunk has decrypted under it, or when it comes from
    /// where that key is known to be; otherwise any host on the network could
    /// fill anybody's thread with files that never existed.
    private func reportIncomingFailure(peer: String, ip: String, sender: String, transferId: String,
                                       filename: String, reason: String, proven: Bool) {
        onTransferEnded?(peer)
        guard proven || isBoundAddress?(peer, ip) == true else { return }
        onIncomingFailed?(IncomingFailure(peer: peer, sender: sender, transferId: transferId,
                                          filename: filename, reason: reason))
    }

    // MARK: - Send

    /// Queues a file for the peer with identity key `peer`, and starts it if
    /// nothing else is going to them. `address` is where that device is right
    /// now, or empty when it is not on the LAN; the queue itself belongs to the
    /// key, so a file waiting out a DHCP change goes to the same device at its
    /// new address, not to whoever inherited the old one.
    ///
    /// `id` names the file from here on: in the queue, on the wire, in the
    /// receipts that come back, and on its bubble.
    func enqueue(filePath: String, id: String, toPeer peer: String, peerName: String, address: String) {
        let url = URL(fileURLWithPath: filePath)
        NetLogger.fileTransfer(
            event: "queued", transferId: id, peer: address, direction: "outgoing",
            filename: url.lastPathComponent, size: Self.fileSize(atPath: filePath),
            mime: Self.mimeFromFilename(url.lastPathComponent)
        )
        unusedIds.insert(id)
        FileTransferStore.shared.enqueue(PendingFileConfig(
            filePath: filePath, peerPublicKeyB64: peer, peerUsername: peerName,
            timestamp: Date().timeIntervalSince1970, transferId: id))
        startNextIfIdle(peer: peer, address: address)
    }

    /// Forgets a file that has not been sent yet, and breaks it off if it is
    /// on its way.
    func cancelOutgoing(id: String) {
        guard ConfigStore.shared.config.pendingFiles.contains(where: { $0.transferId == id }) else { return }
        cancelled.insert(id)
        unusedIds.remove(id)
        FileTransferStore.shared.removeOutgoing(id: id)
    }

    // Best-effort file size lookup for log enrichment.  Returns nil when the
    // file has been deleted between enqueue and send.
    nonisolated static func fileSize(atPath path: String) -> Int64? {
        guard let attrs = try? FileManager.default.attributesOfItem(atPath: path),
              let size = attrs[.size] as? Int64 else { return nil }
        return size
    }

    // Re-trigger the queue for a peer that has just come back online — covers
    // the case where a previous attempt failed and the file is still queued.
    func retryQueue(toPeer peer: String, address: String) {
        startNextIfIdle(peer: peer, address: address)
    }

    private func startNextIfIdle(peer peerPublicKeyB64: String, address peerIP: String) {
        // No address means the device is not on the LAN; the queue waits for it.
        guard !peerIP.isEmpty,
              !FileTransferStore.shared.activeOutgoing.contains(peerPublicKeyB64),
              let item = FileTransferStore.shared.nextOutgoing(forPeer: peerPublicKeyB64),
              let queuedId = item.transferId else { return }
        if let lastFail = lastSendFailureAt[peerPublicKeyB64],
           Date().timeIntervalSince(lastFail) < sendRetryCooldown { return }

        // The connection can be lost after the peer has the whole file. Its
        // receipt then says so, and sending again would deliver it twice.
        if HistoryStore.shared.entries(forPeer: peerPublicKeyB64).contains(where: {
            $0.messageId == queuedId && !$0.incoming
                && MessageStatus.rank($0.status) >= MessageStatus.rank(MessageStatus.delivered)
        }) {
            FileTransferStore.shared.removeOutgoing(id: queuedId)
            startNextIfIdle(peer: peerPublicKeyB64, address: peerIP)
            return
        }

        FileTransferStore.shared.markTransferStarted(peer: peerPublicKeyB64)
        let path     = item.filePath
        let filename = URL(fileURLWithPath: path).lastPathComponent

        var transferId = queuedId
        if unusedIds.remove(queuedId) == nil {
            // Renamed before anything is sent, so the receipt finds the bubble.
            transferId = FileTransferStore.newTransferID()
            FileTransferStore.shared.renameOutgoing(from: queuedId, to: transferId)
            onOutgoingRenamed?(peerPublicKeyB64, queuedId, transferId)
        }
        onOutgoingStatus?(peerPublicKeyB64, transferId, MessageStatus.sending, nil)

        // Capture all main-actor-isolated values here, before the sendQueue
        // dispatch.  sendFileBlocking is nonisolated and runs on a background
        // serial queue; accessing KeyManager / ConfigStore singletons from that
        // queue without first capturing their values on the main actor is a data
        // race that can corrupt the chunk-encrypt loop and manifest as a sender
        // freeze or crash for large files.
        let (myPrivateKey, myPublicKeyB64) = ownKeys()
        let myName    = ConfigStore.shared.config.username
        let port      = peerPort
        let cancelled = cancelled

        let outgoingStartedAt = Date()
        let outgoingSize = Self.fileSize(atPath: path)
        NetLogger.fileTransfer(
            event: "start", transferId: transferId, peer: peerIP, direction: "outgoing",
            filename: filename, size: outgoingSize,
            mime: Self.mimeFromFilename(filename)
        )

        // Dispatch blocking I/O to sendQueue so Swift's cooperative thread pool stays
        // free for other async work. Progress and completion callbacks are delivered
        // back to main via DispatchQueue.main.async (fire-and-forget).
        sendQueue.async { [weak self] in
            let outcome = Self.sendFileBlocking(
                path:             path,
                peerIP:           peerIP,
                peerPublicKeyB64: peerPublicKeyB64,
                filename:         filename,
                transferId:       transferId,
                myPrivateKey:     myPrivateKey,
                myPublicKeyB64:   myPublicKeyB64,
                myName:           myName,
                chunkSize:        65536,
                tcpPort:          port,
                isCancelled:      { cancelled.contains(transferId) },
                onProgress: { bytes, total in
                    DispatchQueue.main.async { [weak self] in
                        self?.onProgress?(peerPublicKeyB64, "Sending \(filename)", bytes, total)
                    }
                }
            )

            DispatchQueue.main.async { [weak self] in
                guard let self else { return }
                FileTransferStore.shared.markTransferFinished(peer: peerPublicKeyB64)
                self.cancelled.remove(transferId)
                self.onTransferEnded?(peerPublicKeyB64)
                let durationMs = Int(Date().timeIntervalSince(outgoingStartedAt) * 1000)
                func log(_ event: String, reason: String? = nil) {
                    let sent = event == "complete" ? outgoingSize : nil
                    NetLogger.fileTransfer(
                        event: event, transferId: transferId, peer: peerIP, direction: "outgoing",
                        filename: filename, size: outgoingSize,
                        mime: Self.mimeFromFilename(filename),
                        bytesSent: sent, durationMs: durationMs,
                        bytesPerSec: sent.flatMap { durationMs > 0 ? Double($0) * 1000.0 / Double(durationMs) : nil },
                        reason: reason
                    )
                }

                switch outcome {
                case .sent:
                    self.lastSendFailureAt.removeValue(forKey: peerPublicKeyB64)
                    FileTransferStore.shared.removeOutgoing(id: transferId)
                    self.onOutgoingStatus?(peerPublicKeyB64, transferId, MessageStatus.sent, nil)
                    log("complete")
                case .unsendable(let reason):
                    // Off the queue, so the files behind it still go.
                    FileTransferStore.shared.removeOutgoing(id: transferId)
                    self.onOutgoingStatus?(peerPublicKeyB64, transferId, MessageStatus.failed, reason)
                    log("failed", reason: reason)
                case .cancelled:
                    log("failed", reason: "deleted by the user")
                case .unreachable, .interrupted:
                    self.lastSendFailureAt[peerPublicKeyB64] = Date()
                    if outcome == .unreachable {
                        self.unusedIds.insert(transferId)
                    } else {
                        // Should this one file be what breaks the connection,
                        // the others must not wait behind it for ever.
                        FileTransferStore.shared.moveOutgoingToBack(id: transferId)
                    }
                    self.onOutgoingStatus?(peerPublicKeyB64, transferId, MessageStatus.queued, nil)
                    log("failed", reason: "will retry on reconnect")
                    return
                }
                self.startNextIfIdle(peer: peerPublicKeyB64, address: peerIP)
            }
        }
    }

    // Lightweight MIME inference for log enrichment.  Not exhaustive — only
    // returns the common categories the support workflow cares about so the
    // log line stays readable.  Returns nil for unknown extensions.
    nonisolated static func mimeFromFilename(_ filename: String) -> String? {
        let lower = filename.lowercased()
        guard let dot = lower.lastIndex(of: ".") else { return nil }
        let ext = String(lower[lower.index(after: dot)...])
        switch ext {
        case "png":  return "image/png"
        case "jpg", "jpeg": return "image/jpeg"
        case "gif":  return "image/gif"
        case "heic": return "image/heic"
        case "webp": return "image/webp"
        case "mp4":  return "video/mp4"
        case "mov":  return "video/quicktime"
        case "mkv":  return "video/x-matroska"
        case "webm": return "video/webm"
        case "pdf":  return "application/pdf"
        case "zip":  return "application/zip"
        case "txt":  return "text/plain"
        case "md":   return "text/markdown"
        case "json": return "application/json"
        case "csv":  return "text/csv"
        case "doc", "docx": return "application/msword"
        case "xls", "xlsx": return "application/vnd.ms-excel"
        case "ppt", "pptx": return "application/vnd.ms-powerpoint"
        case "mp3":  return "audio/mpeg"
        case "wav":  return "audio/wav"
        case "m4a":  return "audio/mp4"
        default:     return nil
        }
    }

    enum SendOutcome: Equatable {
        /// The peer read the whole file and closed the connection.
        case sent
        /// The file itself cannot be sent, and trying again would not help.
        case unsendable(String)
        /// No connection; nothing was sent.
        case unreachable
        /// The connection was lost after `file_start`.
        case interrupted
        case cancelled
    }

    // Blocking send — must only be called from sendQueue, never from the main actor.
    // `nonisolated` removes the implicit @MainActor inheritance so the method can be
    // called safely from the background sendQueue without a concurrency warning.
    //
    // `myPrivateKey`, `myPublicKeyB64`, and `myName` must be captured from the main
    // actor BEFORE this method is called (see startNextIfIdle).  Accessing
    // KeyManager / ConfigStore directly from the sendQueue is a data race.
    nonisolated private static func sendFileBlocking(
        path:             String,
        peerIP:           String,
        peerPublicKeyB64: String,
        filename:         String,
        transferId:       String,
        myPrivateKey:     Curve25519.KeyAgreement.PrivateKey,
        myPublicKeyB64:   String,
        myName:           String,
        chunkSize:        Int,
        tcpPort:          Int,
        isCancelled:      () -> Bool,
        onProgress:       @escaping (Int64, Int64) -> Void
    ) -> SendOutcome {
        // Before connecting: once file_start is out, the peer is waiting for a
        // file, and a peer that gets nothing more shows it arriving for ever.
        let file: OutgoingFile
        switch OutgoingFile.open(path) {
        case .success(let opened):
            file = opened
        case .failure(let problem):
            NetLogger.error("FileTransfer", "outgoing \"\(filename)\": \(problem.reason)")
            return .unsendable(problem.reason)
        }
        let handle    = file.handle
        let totalSize = file.size
        defer { try? handle.close() }

        let fd = socket(AF_INET, SOCK_STREAM, IPPROTO_TCP)
        guard fd >= 0 else {
            NetLogger.error("FileTransfer", "outgoing \"\(filename)\": socket() failed errno=\(errno)")
            return .unreachable
        }
        defer { Darwin.close(fd) }
        SocketOptions.suppressSigpipe(fd)

        // Disable Nagle's algorithm — reduces latency for the final small frame.
        var noDelay: Int32 = 1
        setsockopt(fd, IPPROTO_TCP, TCP_NODELAY, &noDelay, socklen_t(MemoryLayout<Int32>.size))

        // 10-second send timeout — generous for a loaded LAN, still surfaces a
        // stalled or disappeared peer much faster than the OS default (~75 s).
        var tv = timeval(tv_sec: 10, tv_usec: 0)
        setsockopt(fd, SOL_SOCKET, SO_SNDTIMEO, &tv, socklen_t(MemoryLayout<timeval>.size))

        var addr = sockaddr_in()
        addr.sin_family      = sa_family_t(AF_INET)
        addr.sin_port        = UInt16(tcpPort).bigEndian
        addr.sin_addr.s_addr = inet_addr(peerIP)

        // Non-blocking connect with a 10-second poll timeout so an unreachable peer
        // doesn't tie up the send queue for the OS default (~75 s).
        let sockFlags = fcntl(fd, F_GETFL, 0)
        _ = fcntl(fd, F_SETFL, sockFlags | O_NONBLOCK)
        let connectResult = withUnsafePointer(to: &addr) { ptr in
            ptr.withMemoryRebound(to: sockaddr.self, capacity: 1) {
                Darwin.connect(fd, $0, socklen_t(MemoryLayout<sockaddr_in>.size))
            }
        }
        if connectResult != 0 {
            guard errno == EINPROGRESS else {
                NetLogger.error("FileTransfer", "outgoing \"\(filename)\": connect() failed errno=\(errno) to \(peerIP):\(tcpPort)")
                return .unreachable
            }
            var pfd = pollfd()
            pfd.fd     = fd
            pfd.events = Int16(POLLOUT)
            guard Darwin.poll(&pfd, 1, 10_000) > 0 else {
                NetLogger.error("FileTransfer", "outgoing \"\(filename)\": connect timed out to \(peerIP):\(tcpPort)")
                return .unreachable
            }
            var sockErr: Int32 = 0
            var errLen = socklen_t(MemoryLayout<Int32>.size)
            getsockopt(fd, SOL_SOCKET, SO_ERROR, &sockErr, &errLen)
            guard sockErr == 0 else {
                NetLogger.error("FileTransfer", "outgoing \"\(filename)\": connect refused/reset to \(peerIP):\(tcpPort) err=\(sockErr)")
                return .unreachable
            }
        }
        _ = fcntl(fd, F_SETFL, sockFlags)  // restore blocking mode for send()

        NetLogger.verbose("FileTransfer", "outgoing \"\(filename)\": connected to \(peerIP):\(tcpPort)")

        let myKey = myPublicKeyB64

        // ── file_start ────────────────────────────────────────────────────────────
        let startPkt: [String: Any] = [
            "type": "file_start", "transfer_id": transferId,
            "filename": filename, "size": totalSize,
            "sender": myName, "sender_public_key_b64": myKey, "port": tcpPort,
        ]
        guard let startFrame = try? FrameCodec.encodeDict(startPkt),
              rawSend(fd: fd, data: startFrame) else {
            NetLogger.error("FileTransfer", "[\(transferId)] failed to send file_start")
            return .interrupted
        }

        NetLogger.info("FileTransfer", "[\(transferId)] sending \"\(filename)\" \(totalSize) bytes to \(peerIP)")
        onProgress(0, totalSize)

        // ── file_chunks ───────────────────────────────────────────────────────────
        // Throttle progress updates to ~12 Hz so we don't flood the main thread.
        var sent: Int64           = 0
        var lastReportAt          = Date.distantPast
        let minInterval: TimeInterval = 0.08

        // One read past the end, so that a file that has grown since it was
        // measured is noticed: it is still being written, and the size the peer
        // was told is not the size of the file.
        while true {
            if isCancelled() { return .cancelled }
            let chunk: Data
            do {
                chunk = try handle.read(upToCount: chunkSize) ?? Data()
            } catch {
                NetLogger.error("FileTransfer",
                    "[\(transferId)] reading \"\(filename)\" failed: \(error.localizedDescription)")
                return .unsendable(FileFailure.unreadable)
            }
            if sent + Int64(chunk.count) > totalSize || (chunk.isEmpty && sent < totalSize) {
                return .unsendable(FileFailure.changed)
            }
            if chunk.isEmpty { break }

            let aad = Data(transferId.utf8)
            guard let (nonceB64, ctB64) = try? SessionCrypto.encryptForPeer(
                myPrivate:        myPrivateKey,
                peerPublicKeyB64: peerPublicKeyB64,
                plaintext:        chunk,
                aad:              aad
            ) else {
                NetLogger.error("FileTransfer", "[\(transferId)] chunk encrypt failed")
                return .interrupted
            }

            let chunkPkt: [String: Any] = [
                "type": "file_chunk", "transfer_id": transferId,
                "sender": myName, "sender_public_key_b64": myKey, "port": tcpPort,
                "nonce": nonceB64, "ciphertext": ctB64,
            ]
            guard let chunkFrame = try? FrameCodec.encodeDict(chunkPkt),
                  rawSend(fd: fd, data: chunkFrame) else {
                NetLogger.error("FileTransfer", "[\(transferId)] send failed at \(sent)/\(totalSize) bytes")
                return .interrupted
            }

            sent += Int64(chunk.count)
            let now = Date()
            if now.timeIntervalSince(lastReportAt) >= minInterval {
                lastReportAt = now
                NetLogger.verbose("FileTransfer", "[\(transferId)] sent \(sent)/\(totalSize)")
                onProgress(sent, totalSize)
            }
        }

        // ── file_end ──────────────────────────────────────────────────────────────
        let endPkt: [String: Any] = [
            "type": "file_end", "transfer_id": transferId,
            "sender": myName, "sender_public_key_b64": myKey, "port": tcpPort,
        ]
        guard let endFrame = try? FrameCodec.encodeDict(endPkt),
              rawSend(fd: fd, data: endFrame) else {
            NetLogger.error("FileTransfer", "[\(transferId)] failed to send file_end")
            return .interrupted
        }

        onProgress(totalSize, totalSize)

        guard peerReadEverything(fd: fd) else {
            NetLogger.error("FileTransfer", "[\(transferId)] peer went away before reading the end of the file")
            return .interrupted
        }
        return .sent
    }

    // Waits for the peer to close the connection, and returns whether it did so
    // cleanly.
    //
    // A successful send() only means the kernel has the bytes; a small file is
    // gone from here before the peer has seen any of it. Every version of both
    // apps reads until our end of the stream and then closes, so its close is
    // the proof that all of it was read. A peer that crashed resets the
    // connection, and one that dropped off the network never answers.
    nonisolated private static func peerReadEverything(fd: Int32, timeoutMs: Int32 = 30_000) -> Bool {
        guard Darwin.shutdown(fd, SHUT_WR) == 0 else { return false }
        var byte: UInt8 = 0
        while true {
            var pfd = pollfd(fd: fd, events: Int16(POLLIN), revents: 0)
            guard Darwin.poll(&pfd, 1, timeoutMs) > 0 else { return false }
            let n = Darwin.recv(fd, &byte, 1, 0)
            if n <= 0 { return n == 0 }
        }
    }

    // Blocking byte-exact send loop with a per-write poll timeout.
    // Returns false if the socket errors, the peer disconnects, or the
    // writability poll times out.
    //
    // Why poll() instead of SO_SNDTIMEO
    // ------------------------------------
    // SO_SNDTIMEO is unreliable on macOS/Darwin for blocking TCP send() when
    // the remote receive window reaches zero (TCP flow-control / zero-window).
    // In that state the kernel's TCP persist timer keeps the connection alive
    // indefinitely and the socket-level SO_SNDTIMEO is silently ignored,
    // causing Darwin.send() to block forever.  poll() is not subject to that
    // limitation: it measures wall-clock time and returns 0 (timeout) whenever
    // the socket has not become writable within `timeoutMs`, regardless of TCP
    // layer state.  This guarantees that a stalled or slow-draining peer can
    // never freeze the send queue indefinitely.
    nonisolated private static func rawSend(fd: Int32, data: Data, timeoutMs: Int32 = 10_000) -> Bool {
        var offset = 0
        while offset < data.count {
            // Wait for writability before attempting send().  On timeout (0)
            // or error (< 0) bail out immediately so sendQueue is unblocked.
            var pfd = pollfd()
            pfd.fd     = fd
            pfd.events = Int16(POLLOUT)
            let ready  = Darwin.poll(&pfd, 1, timeoutMs)
            guard ready > 0 else { return false }   // 0 = timeout, < 0 = error

            // Bail if the peer closed or reset the connection.
            let errMask = Int16(bitPattern: UInt16(POLLERR) | UInt16(POLLHUP) | UInt16(POLLNVAL))
            guard pfd.revents & errMask == 0 else { return false }

            let n = data.withUnsafeBytes { ptr in
                Darwin.send(fd, ptr.baseAddress!.advanced(by: offset), data.count - offset, 0)
            }
            if n <= 0 { return false }
            offset += n
        }
        return true
    }
}

// MARK: - ChunkQueueState

// Tracks per-chunk byte counts and throttle timestamps for incoming transfers.
// Accessed exclusively from FileTransferService's serial chunkQueue; the
// serial-dispatch discipline provides the required mutual exclusion.
// @unchecked Sendable suppresses the Swift concurrency checker — safety is
// enforced manually via the serial queue.
private final class ChunkQueueState: @unchecked Sendable {
    private var bytesReceived: [FileTransferStore.TransferKey: Int64] = [:]
    private var lastProgressAt: [FileTransferStore.TransferKey: Date] = [:]
    private var failed: Set<FileTransferStore.TransferKey> = []

    func markFailed(_ key: FileTransferStore.TransferKey) {
        failed.insert(key)
    }

    func hasFailed(_ key: FileTransferStore.TransferKey) -> Bool {
        failed.contains(key)
    }

    /// Plaintext bytes that decrypted so far.
    func received(_ key: FileTransferStore.TransferKey) -> Int64 {
        bytesReceived[key] ?? 0
    }

    // Called from chunkQueue. Updates byte counter and decides whether to
    // fire a progress event. Returns (totalReceived, shouldReportToMain).
    func addBytes(
        _ count: Int64,
        forKey key: FileTransferStore.TransferKey,
        totalSize: Int64,
        interval: TimeInterval
    ) -> (Int64, Bool) {
        let received = (bytesReceived[key] ?? 0) + count
        bytesReceived[key] = received

        let now      = Date()
        let lastAt   = lastProgressAt[key] ?? .distantPast
        let finished = totalSize > 0 && received >= totalSize
        let fire     = finished || now.timeIntervalSince(lastAt) >= interval
        if fire { lastProgressAt[key] = now }
        return (received, fire)
    }

    func remove(_ key: FileTransferStore.TransferKey) {
        lastProgressAt.removeValue(forKey: key)
        bytesReceived.removeValue(forKey: key)
        failed.remove(key)
    }
}

// Written on the main actor, asked by the send loop between chunks.
private final class CancelledTransfers: @unchecked Sendable {
    private let lock = NSLock()
    private var ids: Set<String> = []

    func insert(_ id: String) { lock.lock(); defer { lock.unlock() }; ids.insert(id) }
    func remove(_ id: String) { lock.lock(); defer { lock.unlock() }; ids.remove(id) }
    func contains(_ id: String) -> Bool { lock.lock(); defer { lock.unlock() }; return ids.contains(id) }
}
