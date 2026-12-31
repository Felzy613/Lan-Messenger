import Foundation
import CryptoKit

// One history entry — mirrors the Python MessageEntry dataclass.
// Reply metadata is local-only and decoded with defaults so older files load fine.
struct MessageEntry: Codable, Identifiable {
    // Stable per-session identity for entries that have no messageId (file
    // transfers, migrated Python history). Generated once at init/decode time;
    // intentionally NOT persisted — on reload a fresh stable UUID is assigned
    // so SwiftUI ForEach identity is consistent within a session.
    //
    // The previous implementation used `var id: String { messageId ?? UUID().uuidString }`,
    // which called UUID() on every property access. Because ForEach reads `.id` on
    // every layout pass, file entries (messageId == nil) got a new identity each
    // frame, causing MediaBubbleView to be destroyed and recreated at ~20 Hz:
    //   new UUID → ForEach recreates view → .task fires → @State update → re-render → repeat.
    private var _stableId: String
    var id: String { messageId ?? _stableId }

    var sender: String
    var text: String
    var incoming: Bool
    var timestamp: Double
    var messageId: String?
    var status: String
    var readReceiptSent: Bool
    var replyToMessageId: String?
    var replyToPreview: String?
    var replyToSender: String?
    // "relay" when this message transited the cloud relay Worker; nil for direct LAN delivery.
    var deliveryPath: String?
    // True when this entry has been deleted (locally via "delete for me" applied
    // remotely, or "delete for everyone"). When true, `text` and reply preview
    // fields are cleared and the UI renders a "this message was deleted" placeholder.
    var deleted: Bool
    // True when the sender has replaced this message's text after sending it.
    // `timestamp` keeps the ORIGINAL send time so an edit doesn't move the
    // message in the thread; `editedAt` records when the edit happened.
    var edited: Bool
    var editedAt: Double?
    // Why an attachment was not sent or did not arrive, as its bubble says it.
    // nil for every other entry; older versions ignore the field.
    var fileError: String?
    // Set on an incoming message that has been read here while its sender could
    // not be told. `readReceiptSent` really means "read"; this is the part of
    // its name it could not promise. Cleared when the receipt is written.
    var readReceiptOwed: Bool?

    enum CodingKeys: String, CodingKey {
        case sender, text, incoming, timestamp, status
        case messageId = "message_id"
        case readReceiptSent = "read_receipt_sent"
        case replyToMessageId = "reply_to_message_id"
        case replyToPreview = "reply_to_preview"
        case replyToSender = "reply_to_sender"
        case deliveryPath = "delivery_path"
        case deleted
        case edited
        case editedAt = "edited_at"
        case fileError = "file_error"
        case readReceiptOwed = "read_receipt_owed"
        // _stableId is intentionally excluded — it is a session-only value, never persisted.
    }

    init(sender: String, text: String, incoming: Bool, timestamp: Double,
         messageId: String?, status: String, readReceiptSent: Bool,
         replyToMessageId: String? = nil, replyToPreview: String? = nil,
         replyToSender: String? = nil, deliveryPath: String? = nil, deleted: Bool = false,
         edited: Bool = false, editedAt: Double? = nil, fileError: String? = nil) {
        self.sender = sender
        self.text = text
        self.incoming = incoming
        // One date that cannot be encoded fails every save after it.
        self.timestamp = WireTimestamp.usable(timestamp, else: 0)
        self.messageId = messageId
        self.status = status
        self.readReceiptSent = readReceiptSent
        self.replyToMessageId = replyToMessageId
        self.replyToPreview = replyToPreview
        self.replyToSender = replyToSender
        self.deliveryPath = deliveryPath
        self.deleted = deleted
        self.edited = edited
        self.editedAt = editedAt.flatMap { WireTimestamp.isValid($0) ? $0 : nil }
        self.fileError = fileError
        self._stableId = UUID().uuidString  // generated once; stable for lifetime of this instance
    }

    init(from decoder: Decoder) throws {
        let c = try decoder.container(keyedBy: CodingKeys.self)
        sender = try c.decode(String.self, forKey: .sender)
        text = try c.decode(String.self, forKey: .text)
        incoming = try c.decode(Bool.self, forKey: .incoming)
        timestamp = WireTimestamp.usable(try c.decode(Double.self, forKey: .timestamp), else: 0)
        messageId = try c.decodeIfPresent(String.self, forKey: .messageId)
        status = try c.decode(String.self, forKey: .status)
        readReceiptSent = try c.decode(Bool.self, forKey: .readReceiptSent)
        replyToMessageId = try c.decodeIfPresent(String.self, forKey: .replyToMessageId)
        replyToPreview = try c.decodeIfPresent(String.self, forKey: .replyToPreview)
        replyToSender = try c.decodeIfPresent(String.self, forKey: .replyToSender)
        deliveryPath = try c.decodeIfPresent(String.self, forKey: .deliveryPath)
        deleted = try c.decodeIfPresent(Bool.self, forKey: .deleted) ?? false
        edited = try c.decodeIfPresent(Bool.self, forKey: .edited) ?? false
        editedAt = try c.decodeIfPresent(Double.self, forKey: .editedAt)
            .flatMap { WireTimestamp.isValid($0) ? $0 : nil }
        fileError = try c.decodeIfPresent(String.self, forKey: .fileError)
        readReceiptOwed = try c.decodeIfPresent(Bool.self, forKey: .readReceiptOwed)
        _stableId = UUID().uuidString  // generated once at decode time; stable for the session
        if isForgedRecord { text = MessageBody.plain(text) }
    }

    /// A marked text this app cannot have written, so it came from a peer (or the
    /// keyboard) through a version that stored text as it arrived. Shown as the
    /// ordinary message it is. A forged attachment sent as a plain LAN message
    /// looks exactly like a real one and is not caught here.
    private var isForgedRecord: Bool {
        if RemoteAuditEntry.isAudit(text) {
            // See `RemoteAuditEntry.historyEntry(at:)`: never incoming, never an id.
            return incoming || messageId != nil
        }
        // Attachments are never edited, relayed, or sent as a reply.
        return edited || (incoming && (deliveryPath != nil || replyToMessageId != nil || replyToPreview != nil))
    }

    // Matches entries without relying on messageId equality alone — useful for
    // "delete for me" on entries that might lack a stable id (e.g. very old
    // file-transfer entries migrated from Python history).
    static func sameEntry(_ a: MessageEntry, _ b: MessageEntry) -> Bool {
        if let aId = a.messageId, let bId = b.messageId {
            return aId == bId
        }
        return a.timestamp == b.timestamp
            && a.sender == b.sender
            && a.text == b.text
            && a.incoming == b.incoming
    }
}

// Manages reading and writing the encrypted history file.
// Format and key derivation are identical to the Python app so files are portable.
//
// Inner JSON structure: { "<conversation id>": [MessageEntry, ...] }
//
// Keyed by conversation id — the peer's identity key (see `PeerID`). It used to
// be the peer's LAN address, which DHCP recycles between machines, so a thread
// could be filed under a name later given to somebody else. The file shape is
// unchanged; only what the names mean is, and history written under addresses
// is re-filed once, at load. Max 200 entries per peer.
final class HistoryStore {

    static let shared = HistoryStore()
    static let maxEntriesPerPeer = 200

    private let file: SafeFile
    private let keys: KeyManager
    private let contacts: () -> [PeerID.Contact]

    /// Why the history could not be opened, or nil. While it is set nothing is
    /// saved, because the empty history in memory is not the user's.
    private(set) var loadFailure: String?

    // Serial queue that owns all encrypt-and-write work. Keeping saves serial
    // means rapid back-to-back calls (receive file + mark read, etc.) never
    // interleave on disk — the last-dispatched snapshot always wins. Background
    // QoS so the OS can defer the write during heavy UI activity.
    private let saveQueue = DispatchQueue(
        label: "com.dave.lanmessenger.history-save",
        qos: .background
    )

    // The newest state not yet on disk, and the key it belongs under. A save
    // replaces it rather than queueing behind it, and one that fails puts it
    // back, so the next save or `flush` tries again.
    private struct Snapshot {
        let plaintext: Data
        let key: Curve25519.KeyAgreement.PrivateKey
    }
    private var pending: Snapshot?
    private let pendingLock = NSLock()

    // All loaded conversations, keyed by conversation id (`PeerID`).
    private(set) var history: [String: [MessageEntry]] = [:]

    private convenience init() {
        // Explicit rather than inherited from ConfigStore's own guard: this
        // file is the one that must never be the real one. See TestIsolation.
        self.init(
            file: SafeFile(url: TestIsolation.isActive
                ? TestIsolation.scratchURL("history.enc")
                : ConfigStore.shared.historyFileURL),
            keys: .shared,
            contacts: {
                ConfigStore.shared.config.contacts.map {
                    PeerID.Contact(publicKeyB64: $0.publicKeyB64, lastIP: $0.lastIP)
                }
            })
    }

    init(file: SafeFile, keys: KeyManager, contacts: @escaping () -> [PeerID.Contact]) {
        self.file = file
        self.keys = keys
        self.contacts = contacts
        load()
    }

    // MARK: - Load

    /// Safe to call again after a failure.
    func load() {
        // Without the right key every history file looks damaged.
        if let failure = keys.failure {
            loadFailure = failure
            return
        }
        loadFailure = nil
        let key = keys.privateKey
        switch file.load({ try Self.decode($0, key: key) }) {
        case .missing:
            break
        case .loaded(let value):
            adopt(value)
        case .partial(let value, let kept):
            adopt(value)
            save()
            StartupNotices.add("Some messages in your history could not be read and were left out. "
                + "The original file was kept as \(kept.path).")
        case .restored(let value, let kept):
            adopt(value)
            StartupNotices.add("Your message history file was missing or damaged, so the last good copy was restored. "
                + "The most recent messages may be missing."
                + (kept.map { " The damaged file was kept as \($0.path)." } ?? ""))
        case .lost(let kept):
            StartupNotices.add("Your message history could not be opened: the file is damaged, or it belongs to a "
                + "different identity key. LAN Messenger started a new history and kept the old file as \(kept.path).")
        case .blocked(let reason):
            loadFailure = reason
        }
    }

    /// Decrypts a history file. An entry that does not decode is left out alone:
    /// decoding the whole file in one go made one bad entry cost every message.
    private static func decode(
        _ data: Data, key: Curve25519.KeyAgreement.PrivateKey
    ) throws -> SafeFile.Decoded<[String: [MessageEntry]]> {
        let plaintext = try HistoryCrypto.decryptHistory(
            fileJSON: String(decoding: data, as: UTF8.self), privateKey: key)
        if let all = try? JSONDecoder().decode([String: [MessageEntry]].self, from: plaintext) {
            return (all, true)
        }
        let buckets = try JSONDecoder().decode([String: Readable<[Readable<MessageEntry>]>].self, from: plaintext)
        let entries = buckets.compactMapValues { $0.value?.compactMap(\.value) }
        let dropped = buckets.values.reduce(0) { $0 + ($1.value.map { $0.filter { $0.value == nil }.count } ?? 1) }
        NetLogger.warn("History", "\(dropped) unreadable item(s) left out")
        return (entries, false)
    }

    /// Decodes to nil instead of failing the array or dictionary it sits in.
    private struct Readable<Value: Decodable>: Decodable {
        let value: Value?
        init(from decoder: Decoder) throws { value = try? Value(from: decoder) }
    }

    /// Takes over a freshly decoded history.
    private func adopt(_ raw: [String: [MessageEntry]]) {
        let capped = raw.mapValues { Array($0.suffix(Self.maxEntriesPerPeer)) }

        // Re-file anything still named by address. Idempotent: a key is
        // already an id, so a history that has been migrated passes
        // through untouched and nothing is written.
        let (rekeyed, moved) = PeerID.rekey(history: capped, contacts: contacts(),
                                            cap: Self.maxEntriesPerPeer)
        history = rekeyed
        if !moved.isEmpty {
            let unattributed = moved.values.filter(PeerID.isLegacy).count
            NetLogger.info("History",
                "re-filed \(moved.count) conversation(s) from address to identity key"
                + (unattributed > 0 ? " (\(unattributed) kept under their address: no single contact owned it)" : ""))
            save()
        }
    }

    /// Adds the Python app's history, encrypted under `key`, to this one. False
    /// when there is a file and it could not be read. The caller saves.
    func importPythonHistory(from url: URL, key: Curve25519.KeyAgreement.PrivateKey) -> Bool {
        guard FileManager.default.fileExists(atPath: url.path) else { return true }
        do {
            let old = try Self.decode(try Data(contentsOf: url), key: key).value
            let (rekeyed, _) = PeerID.rekey(history: old, contacts: contacts(), cap: Self.maxEntriesPerPeer)
            for (peer, entries) in rekeyed {
                history[peer] = PeerID.merge([history[peer] ?? [], entries], cap: Self.maxEntriesPerPeer)
            }
            NetLogger.info("History", "imported \(rekeyed.count) conversation(s) from the Python app")
            return true
        } catch {
            NetLogger.error("History", "the Python app's history could not be read: \(error)")
            return false
        }
    }

    // MARK: - Save

    // Non-blocking save: JSON-encode on the calling thread (always main, fast —
    // typically < 5 ms for the full 200-message-per-peer cap), then hand the
    // opaque Data blob to a serial background queue for AES-GCM encryption and
    // the atomic file writes.  Both of those operations can take 50–300 ms on a
    // loaded system; keeping them off the main thread prevents the spinning
    // beachball that previously appeared whenever a file transfer completed or
    // a message was received.
    //
    // The encode step stays on the calling thread so `history` (a value type
    // dict) is never accessed from multiple threads.  The resulting Data object
    // is an independent heap allocation safe to pass across the thread boundary.
    func save() {
        guard loadFailure == nil else {
            NetLogger.error("Storage", "history.enc not saved: it was never loaded")
            return
        }
        let trimmed = history.mapValues { Array($0.suffix(Self.maxEntriesPerPeer)) }
        do {
            // The key is a CryptoKit value type, so it is copied here with the
            // entries it belongs to.
            let snapshot = Snapshot(plaintext: try JSONEncoder().encode(trimmed), key: keys.privateKey)
            pendingLock.withLock { pending = snapshot }
        } catch {
            NetLogger.error("Storage", "history.enc could not be encoded: \(error)")
            return
        }
        saveQueue.async { self.writePending() }
    }

    // Runs on saveQueue only, which is what keeps saves in order. False when what
    // was waiting could not be written; it is still waiting then.
    @discardableResult
    private func writePending() -> Bool {
        let next = pendingLock.withLock { () -> Snapshot? in
            defer { pending = nil }
            return pending
        }
        guard let snapshot = next else { return true }   // a later save took it along
        do {
            let fileJSON = try HistoryCrypto.encryptHistory(plaintext: snapshot.plaintext, privateKey: snapshot.key)
            if file.write(Data(fileJSON.utf8)) { return true }   // SafeFile logged why not
        } catch {
            NetLogger.error("Storage", "history.enc could not be encrypted: \(error)")
        }
        pendingLock.withLock { if pending == nil { pending = snapshot } }
        return false
    }

    /// Writes what has not reached the disk yet, waiting at most `timeout`.
    /// Saves run at background priority, so without this, quitting right after a
    /// message arrived could end the process before it was written. False when
    /// it ran out of time or the write failed.
    @discardableResult
    func flush(timeout: TimeInterval) -> Bool {
        let done = DispatchSemaphore(value: 0)
        // The higher priority also carries the saves queued ahead of it.
        saveQueue.async(qos: .userInitiated, flags: .enforceQoS) {
            self.writePending()
            done.signal()
        }
        let finished = done.wait(timeout: .now() + timeout) == .success
        if !finished { NetLogger.error("Storage", "history.enc was not written within \(timeout)s") }
        return finished && pendingLock.withLock { pending == nil }
    }

    // MARK: - Mutations

    func append(entry: MessageEntry, forPeer peer: String) {
        var entries = history[peer] ?? []
        entries.append(entry)
        rememberDelivered(entries.dropLast(Self.maxEntriesPerPeer), peer: peer)
        history[peer] = Array(entries.suffix(Self.maxEntriesPerPeer))
    }

    /// Entries about to leave history: a copy that arrives later must still be
    /// recognised as one we have had. See `DeliveredLedger`.
    private func rememberDelivered<S: Sequence>(_ entries: S, peer: String) where S.Element == MessageEntry {
        let ids = entries.filter(\.incoming).compactMap(\.messageId)
        if !ids.isEmpty { DeliveredLedger.shared.record(ids, peer: peer) }
    }

    /// Runs `work` once every save requested so far has been tried, with whether
    /// everything is on the disk.
    func afterPendingSaves(_ work: @escaping @Sendable (_ saved: Bool) -> Void) {
        saveQueue.async { work(self.writePending()) }
    }

    /// Puts right what an earlier run left as "Sending" when it stopped. A
    /// message still queued is just that. One that is not was never saved for
    /// a retry (versions before the outbox kept it first), so nothing will
    /// ever send it, and saying "Sending" for good hides that. Attachments have
    /// a queue of their own.
    func settleInterruptedSends(queued: Set<String>) {
        var changed = false
        for (peer, entries) in history {
            var updated = entries
            for i in updated.indices where !updated[i].incoming && updated[i].status == MessageStatus.sending
                && !updated[i].text.hasPrefix("__FILE__:") {
                let isQueued = updated[i].messageId.map(queued.contains) ?? false
                updated[i].status = isQueued ? MessageStatus.queued : MessageStatus.failed
                changed = true
            }
            history[peer] = updated
        }
        if changed { save() }
    }

    // MARK: - Read receipts still to be sent

    func markReadReceiptsOwed(_ messageIds: [String], peer: String) {
        guard var entries = history[peer] else { return }
        let ids = Set(messageIds)
        for i in entries.indices where entries[i].incoming && entries[i].messageId.map(ids.contains) == true {
            entries[i].readReceiptOwed = true
        }
        history[peer] = entries
    }

    /// Oldest first. Bounded by the history cap.
    func firstOwedReadReceipt(peer: String) -> String? {
        history[peer]?.first { $0.readReceiptOwed == true && $0.messageId != nil }?.messageId
    }

    func clearOwedReadReceipt(_ messageId: String, peer: String) {
        guard var entries = history[peer] else { return }
        for i in entries.indices where entries[i].messageId == messageId { entries[i].readReceiptOwed = nil }
        history[peer] = entries
    }

    /// Moves everything filed under `source` into `target`, merged as
    /// `PeerID.merge` does. Returns false when there was nothing to move.
    @discardableResult
    func merge(from source: String, into target: String) -> Bool {
        guard source != target, let moving = history.removeValue(forKey: source) else { return false }
        history[target] = PeerID.merge([history[target] ?? [], moving], cap: Self.maxEntriesPerPeer)
        return true
    }

    func markReadReceiptSent(messageId: String, peer: String) {
        guard var entries = history[peer] else { return }
        for i in entries.indices where entries[i].messageId == messageId {
            entries[i].readReceiptSent = true
        }
        history[peer] = entries
    }

    // Marks every incoming entry for a peer as read, regardless of whether it has
    // a messageId.  File-transfer entries (messageId == nil) are not handled by
    // markReadReceiptSent and would otherwise remain unread after an app restart.
    func markAllIncomingRead(forPeer peer: String) {
        guard var entries = history[peer] else { return }
        var changed = false
        for i in entries.indices where entries[i].incoming && !entries[i].readReceiptSent {
            entries[i].readReceiptSent = true
            changed = true
        }
        if changed { history[peer] = entries }
    }

    // Marks a message entry as having transited the cloud relay. Called once
    // the Worker has *confirmed* an outgoing message was stored (see
    // MessagingService.showOnRelay). Scans every bucket rather than
    // taking a conversation id — an outgoing message's bucket is known at send time,
    // but retries of a failed store (fired from the relay-outbox retry loop,
    // which only knows the messageId) need to find it without re-resolving
    // the conversation from state that may have changed since it was queued.
    //
    // `stored` is false once that copy has expired unconfirmed: the message is
    // simply queued again, and must not go on saying "via relay".
    func markRelayDelivery(messageId: String, stored: Bool = true) {
        let path = stored ? "relay" : nil
        for (ip, entries) in history {
            guard let idx = entries.firstIndex(where: { $0.messageId == messageId }) else { continue }
            if entries[idx].deliveryPath != path {
                var updated = entries
                updated[idx].deliveryPath = path
                history[ip] = updated
            }
            return
        }
    }

    // Rank-aware status update — never downgrades a delivered/read message back
    // to "Sent". Without this guard, the late "Sent" dispatch from the sender's
    // TCP-write completion would frequently overwrite the "Delivered" status
    // set by the receiver's sent_receipt, leaving the user with a single
    // check mark forever on cross-platform exchanges. Returns true iff the
    // status was actually applied.
    @discardableResult
    func updateStatus(_ status: String, forMessageId messageId: String, peer: String) -> Bool {
        guard var entries = history[peer] else { return false }
        var applied = false
        for i in entries.indices where entries[i].messageId == messageId {
            if MessageStatus.shouldApply(status, over: entries[i].status) {
                entries[i].status = status
                applied = true
            }
        }
        if applied { history[peer] = entries }
        return applied
    }

    func entries(forPeer peer: String) -> [MessageEntry] {
        history[peer] ?? []
    }

    /// Applies one of the `FileBubbles` changes to a thread. Caller persists
    /// via save().
    @discardableResult
    func updateFiles(forPeer peer: String, _ change: (inout [MessageEntry]) -> Bool) -> Bool {
        guard var entries = history[peer], change(&entries) else { return false }
        history[peer] = entries
        return true
    }

    // Scans every peer bucket, not just one IP. Relay messages are dispatched
    // through an `ip` that's re-resolved from ephemeral state (live peers,
    // contacts, session cache) on every poll and can legitimately point at a
    // different bucket than where an earlier delivery of the same message_id
    // landed (e.g. macOS purges offline peers from `peers`). A per-IP dedup
    // check misses that case and re-appends the message; this doesn't.
    func containsMessageId(_ messageId: String) -> Bool {
        history.values.contains { entries in
            entries.contains { $0.messageId == messageId }
        }
    }

    // Marks the entry identified by messageId as deleted: clears text and reply
    // preview fields, leaving a "this message was deleted" placeholder. Used for
    // both "delete for everyone" (our own outgoing message) and inbound
    // delete_message notices from a peer.
    //
    // `requireIncoming` is the same security gate applyEdit uses, and for the
    // same reason: a peer knows the message_id of everything we sent them, so
    // an inbound delete naming one of OUR outgoing messages must be refused
    // rather than allowed to blank what we said. Inbound notices pass true; our
    // own "delete for everyone" passes false.
    @discardableResult
    func markDeleted(messageId: String, peer: String, requireIncoming: Bool) -> Bool {
        guard var entries = history[peer] else { return false }
        var changed = false
        for i in entries.indices where entries[i].messageId == messageId {
            if entries[i].incoming != requireIncoming { continue }
            entries[i].deleted = true
            entries[i].text = ""
            entries[i].replyToMessageId = nil
            entries[i].replyToPreview = nil
            entries[i].replyToSender = nil
            changed = true
        }
        if changed {
            history[peer] = entries
            save()
        }
        return changed
    }

    /// Replaces the text of the entry identified by `messageId`, marking it
    /// edited. Returns true when an entry was actually changed.
    ///
    /// `requireIncoming` is the security gate, and it is not optional: a peer
    /// knows the `message_id` of every message we ever sent them, so an inbound
    /// `edit_message` naming one of OUR outgoing messages must be refused
    /// rather than allowed to rewrite what we said. Inbound edits pass true;
    /// our own edits of our own messages pass false.
    ///
    /// Attachments and already-deleted messages are never editable —
    /// `__FILE__:` text is a local path, not a body the peer can replace.
    ///
    /// Edits can arrive out of order: one waits in the relay mailbox while a
    /// later one is written over the LAN. Only a newer edit replaces an older.
    @discardableResult
    func applyEdit(messageId: String,
                   peer: String,
                   newText: String,
                   editedAt: Double,
                   requireIncoming: Bool) -> Bool {
        guard var entries = history[peer] else { return false }
        // Nor may an edit turn a message into one of those records.
        let newText = MessageBody.plain(newText)
        var changed = false
        for i in entries.indices where entries[i].messageId == messageId {
            let e = entries[i]
            if e.incoming != requireIncoming { continue }
            if e.deleted { continue }
            if e.text.hasPrefix("__FILE__:") { continue }
            guard editedAt.isFinite, editedAt > (e.editedAt ?? -.infinity) else { continue }
            entries[i].text = newText
            entries[i].edited = true
            entries[i].editedAt = editedAt
            changed = true
        }
        if changed {
            history[peer] = entries
            save()
        }
        return changed
    }

    // Removes the first entry matching `entry` via sameEntry — used for
    // "delete for me", a local-only operation that never sends a packet.
    func removeEntry(matching entry: MessageEntry, peer: String) {
        guard var entries = history[peer] else { return }
        guard let idx = entries.firstIndex(where: { MessageEntry.sameEntry($0, entry) }) else { return }
        rememberDelivered([entries.remove(at: idx)], peer: peer)
        history[peer] = entries
        save()
    }

    // Drops all messages for a conversation. Caller persists via save().
    func delete(peer: String) {
        guard let removed = history.removeValue(forKey: peer) else { return }
        rememberDelivered(removed, peer: peer)
    }

    // Keeps the first occurrence of each messageId; entries with no messageId
    // (file transfers, legacy migrated history) are never considered
    // duplicates of each other and are all kept.
    private static func dedupByMessageId(_ entries: [MessageEntry]) -> [MessageEntry] {
        var seen = Set<String>()
        return entries.filter { entry in
            guard let id = entry.messageId else { return true }
            return seen.insert(id).inserted
        }
    }
}
