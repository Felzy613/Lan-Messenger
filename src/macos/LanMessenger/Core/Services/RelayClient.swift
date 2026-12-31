import CryptoKit
import Foundation

// MARK: - Relay address

/// The relay address as the user typed it, checked.
///
/// Only an https URL with a host is usable. Anything else used to be saved and
/// then fail on every request with nothing on screen to say so; http would also
/// put `relay_id`, which opens the mailbox, on the wire in the clear. Settings
/// shows `Problem.message` and does not save such an address.
enum RelayEndpoint {

    enum Problem: Error {
        case notHTTPS
        case invalid

        var message: String {
            switch self {
            case .notHTTPS: return "The relay address must start with https://"
            case .invalid:  return "This is not a valid relay address."
            }
        }
    }

    /// nil when the field is empty, which is how the relay is left unset.
    static func parse(_ raw: String) -> Result<URL?, Problem> {
        let trimmed = raw.trimmingCharacters(in: .whitespacesAndNewlines)
        guard !trimmed.isEmpty else { return .success(nil) }
        guard trimmed.lowercased().hasPrefix("https://") else { return .failure(.notHTTPS) }
        guard trimmed.rangeOfCharacter(from: .whitespacesAndNewlines) == nil,
              let parts = URLComponents(string: trimmed), let host = parts.host, !host.isEmpty,
              parts.user == nil, parts.password == nil, parts.query == nil, parts.fragment == nil,
              let url = parts.url else { return .failure(.invalid) }
        return .success(url)
    }

    static func problem(_ raw: String) -> Problem? {
        if case .failure(let problem) = parse(raw) { return problem }
        return nil
    }
}

// MARK: - Data transfer objects

/// Payload sent to POST /store on the cloud relay Worker.
struct RelayStoreRequest: Encodable {
    let relayIdHash: String          // SHA256(relay_id) hex — recipient's mailbox address
    let messageId: String
    let ciphertextB64: String
    let nonceB64: String
    let senderUsername: String
    let senderPublicKeyB64: String
    let timestamp: Double
    let ttlS: Int
    /// The encrypted quote of a reply (`RelayReply`). An older Worker drops
    /// both fields and an older client ignores them; the message still arrives.
    var replyB64: String?
    var replyNonceB64: String?

    enum CodingKeys: String, CodingKey {
        case relayIdHash       = "relay_id_hash"
        case messageId         = "message_id"
        case ciphertextB64     = "ciphertext_b64"
        case nonceB64          = "nonce_b64"
        case senderUsername    = "sender_username"
        case senderPublicKeyB64 = "sender_public_key_b64"
        case timestamp
        case ttlS              = "ttl_s"
        case replyB64          = "reply_b64"
        case replyNonceB64     = "reply_nonce_b64"
    }
}

/// Names one record in our own mailbox. `record` tells apart two records posted
/// under one id; a Worker that does not send it ignores it on the way back.
struct RelayRecordRef: Equatable, Sendable {
    let messageId: String
    var record: String?
}

/// One pending message returned by GET /pending.
struct RelayPendingMessage: Sendable {
    let messageId: String
    let ciphertextB64: String
    let nonceB64: String
    let senderUsername: String
    let senderPublicKeyB64: String
    let timestamp: Double
    var replyB64: String?
    var replyNonceB64: String?
    var record: String?

    var ref: RelayRecordRef { RelayRecordRef(messageId: messageId, record: record) }
}

struct RelayFetch: Sendable {
    var messages: [RelayPendingMessage] = []
    /// Records that can never become a message. To be deleted, or they sit in
    /// the mailbox and are fetched again every 30 seconds for three days.
    var malformed: [RelayRecordRef] = []
}

/// What the Worker said to a /store.
enum RelayStoreOutcome: Equatable, Sendable {
    /// It has the record. `tracked`: it will also remember the recipient
    /// collecting it, so posting again after the record expires is safe.
    case stored(tracked: Bool)
    /// The recipient has already collected this message.
    case collected
    /// It will never take this one (too long, malformed).
    case refused(status: Int)
    /// This mailbox is full.
    case full
    /// Not reached, or not working right now.
    case unavailable
}

/// What `MessagingService` needs from the relay; tests substitute their own.
protocol RelayMailbox: Sendable {
    /// The usable relay address, or nil when the relay is off or not set up.
    var endpoint: String? { get }
    func store(_ request: RelayStoreRequest) async -> RelayStoreOutcome
    /// `readable` is false for a record that was not a message for us at all.
    func delete(_ ref: RelayRecordRef, readable: Bool) async
}

// MARK: - RelayClient

/// Thin async HTTP client that speaks to the Cloudflare cloud relay Worker.
///
/// All methods are no-ops when `relayWorkerURL` is empty or the network is
/// unavailable; failures are swallowed so they never affect the critical
/// LAN path.
actor RelayClient: RelayMailbox {

    static let shared = RelayClient()

    static let ttlSeconds = 72 * 3600

    private let session: URLSession

    init(configuration: URLSessionConfiguration = .ephemeral) {
        configuration.timeoutIntervalForRequest = 6   // fail fast — don't block startup
        configuration.timeoutIntervalForResource = 10
        session = URLSession(configuration: configuration)
    }

    private nonisolated var workerURL: URL? {
        guard ConfigStore.shared.config.relayEnabled else { return nil }
        guard case .success(let url) = RelayEndpoint.parse(ConfigStore.shared.config.relayWorkerURL) else { return nil }
        return url
    }

    nonisolated var endpoint: String? { workerURL?.absoluteString }

    // MARK: - relay_id derivation

    /// Derives the private relay_id from the device's X25519 private key.
    /// relay_id = SHA256(private_key_bytes || "relay-v1")
    /// This is deterministic and never transmitted — only SHA256(relay_id) is.
    nonisolated func deriveRelayId() -> Data {
        let privateKeyBytes = KeyManager.shared.privateKey.rawRepresentation
        let info = Data("relay-v1".utf8)
        return Data(SHA256.hash(data: privateKeyBytes + info))
    }

    /// Returns the hex string of SHA256(relay_id) — this is what goes in
    /// discovery packets and is used as the mailbox address on the Worker.
    nonisolated func relayIdHash() -> String {
        let relayId = deriveRelayId()
        return Data(SHA256.hash(data: relayId)).map { String(format: "%02x", $0) }.joined()
    }

    // MARK: - Store a message for an offline peer

    /// Posts an encrypted record to the recipient's mailbox. Only a 2xx with
    /// `{"ok":true}` in the body counts as stored: callers show "via relay" and
    /// stop retrying on the strength of it.
    func store(_ request: RelayStoreRequest) async -> RelayStoreOutcome {
        guard let base = workerURL, !request.relayIdHash.isEmpty,
              let data = try? JSONEncoder().encode(request) else { return .unavailable }
        let messageId = request.messageId
        var req = URLRequest(url: base.appendingPathComponent("store"))
        req.httpMethod = "POST"
        req.setValue("application/json", forHTTPHeaderField: "Content-Type")
        req.httpBody = data

        let started = Date()
        do {
            let (respData, resp) = try await session.data(for: req)
            let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
            let outcome = Self.outcome(status: code, body: respData)
            var confirmed = false
            switch outcome {
            case .stored, .collected: confirmed = true
            default: break
            }
            NetLogger.backend(
                event: confirmed ? "response" : "failed",
                service: "relay", operation: "store",
                httpStatus: code, durationMs: Self.elapsedMs(since: started),
                reason: confirmed ? nil : "server did not confirm"
            )
            NetLogger.info("Relay", "store msgId=\(messageId) → HTTP \(code) confirmed=\(confirmed)")
            return outcome
        } catch {
            NetLogger.backend(
                event: "failed", service: "relay", operation: "store",
                durationMs: Self.elapsedMs(since: started),
                reason: error.localizedDescription
            )
            NetLogger.warn("Relay", "store msgId=\(messageId) failed: \(error.localizedDescription)")
            return .unavailable
        }
    }

    static func outcome(status: Int, body: Data) -> RelayStoreOutcome {
        switch status {
        case 200...299:
            guard let obj = try? JSONSerialization.jsonObject(with: body) as? [String: Any],
                  obj["ok"] as? Bool == true else { return .unavailable }
            if obj["collected"] as? Bool == true { return .collected }
            return .stored(tracked: obj["tracked"] as? Bool == true)
        case 429:
            return .full
        case 400, 413:
            return .refused(status: status)
        default:
            return .unavailable
        }
    }

    private static func elapsedMs(since start: Date) -> Int {
        Int(Date().timeIntervalSince(start) * 1000)
    }

    // MARK: - Fetch pending messages for this device

    /// Fetches all messages waiting in the cloud relay inbox for this device.
    /// Returns decoded relay messages ready to be dispatched through MessagingService.
    func fetchPending() async -> RelayFetch {
        guard let base = workerURL,
              let url = mailboxURL(base.appendingPathComponent("pending")) else { return RelayFetch() }

        let started = Date()
        do {
            let (data, resp) = try await session.data(from: url)
            let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
            guard code == 200, let fetched = Self.decodePending(data) else {
                NetLogger.backend(
                    event: "failed", service: "relay", operation: "pending",
                    httpStatus: code, durationMs: Self.elapsedMs(since: started),
                    reason: code == 200 ? "not a JSON list" : "non-200 response"
                )
                NetLogger.warn("Relay", "fetchPending → HTTP \(code)")
                return RelayFetch()
            }
            NetLogger.backend(
                event: "response", service: "relay", operation: "pending",
                httpStatus: code, durationMs: Self.elapsedMs(since: started),
                count: fetched.messages.count
            )
            NetLogger.info("Relay", "fetchPending → \(fetched.messages.count) message(s), \(fetched.malformed.count) malformed")
            return fetched
        } catch {
            NetLogger.backend(
                event: "failed", service: "relay", operation: "pending",
                durationMs: Self.elapsedMs(since: started),
                reason: error.localizedDescription
            )
            NetLogger.warn("Relay", "fetchPending failed: \(error.localizedDescription)")
            return RelayFetch()
        }
    }

    /// Reads the reply one record at a time. Anybody can post to a mailbox, so
    /// one bad record must cost that record and not everybody's messages: the
    /// list used to be decoded as a whole, and a single null timestamp hid the
    /// entire mailbox until it expired.
    static func decodePending(_ data: Data) -> RelayFetch? {
        let parsed = (try? JSONSerialization.jsonObject(with: data))
            ?? (try? JSONSerialization.jsonObject(with: repairingSurrogates(in: data)))
        guard let list = parsed as? [Any] else { return nil }

        var result = RelayFetch()
        for case let item as [String: Any] in list {
            guard let id = item["message_id"] as? String,
                  RelayControlEnvelope.isMessageId(id) else { continue }
            let record = item["record"] as? String
            guard let ciphertext = item["ciphertext_b64"] as? String,
                  let nonce = item["nonce_b64"] as? String,
                  let key = item["sender_public_key_b64"] as? String, PeerID.isKey(key) else {
                result.malformed.append(RelayRecordRef(messageId: id, record: record))
                continue
            }
            // The clock is decoration; a message is not lost over a bad one.
            var timestamp = item["timestamp"] as? Double ?? .nan
            if !(0...253_402_300_799).contains(timestamp) { timestamp = Date().timeIntervalSince1970 }
            result.messages.append(RelayPendingMessage(
                messageId: id, ciphertextB64: ciphertext, nonceB64: nonce,
                senderUsername: item["sender_username"] as? String ?? "",
                senderPublicKeyB64: key, timestamp: timestamp,
                replyB64: item["reply_b64"] as? String,
                replyNonceB64: item["reply_nonce_b64"] as? String,
                record: record))
        }
        return result
    }

    /// Replaces half of a `\ud83d\ude00` pair standing on its own with U+FFFD.
    /// Older Workers cut names at 64 units, which can split an emoji, and
    /// JSONSerialization refuses the whole document over it.
    static func repairingSurrogates(in data: Data) -> Data {
        let bytes = [UInt8](data)
        func escape(at i: Int) -> UInt16? {
            guard i + 6 <= bytes.count, bytes[i] == UInt8(ascii: "\\"), bytes[i + 1] == UInt8(ascii: "u") else { return nil }
            return UInt16(String(decoding: bytes[(i + 2)..<(i + 6)], as: UTF8.self), radix: 16)
        }
        var out: [UInt8] = []
        out.reserveCapacity(bytes.count)
        var i = 0
        while i < bytes.count {
            guard bytes[i] == UInt8(ascii: "\\") else { out.append(bytes[i]); i += 1; continue }
            guard let unit = escape(at: i) else {
                out.append(contentsOf: bytes[i..<min(i + 2, bytes.count)]); i += 2; continue
            }
            if (0xD800...0xDBFF).contains(unit), let low = escape(at: i + 6), (0xDC00...0xDFFF).contains(low) {
                out.append(contentsOf: bytes[i..<(i + 12)]); i += 12; continue
            }
            out.append(contentsOf: (0xD800...0xDFFF).contains(unit) ? Array("\\ufffd".utf8) : Array(bytes[i..<(i + 6)]))
            i += 6
        }
        return Data(out)
    }

    /// Our own mailbox: `relay_id` is the proof of ownership.
    private nonisolated func mailboxURL(_ url: URL, _ extra: [URLQueryItem] = []) -> URL? {
        let relayIdHex = deriveRelayId().map { String(format: "%02x", $0) }.joined()
        var comps = URLComponents(url: url, resolvingAgainstBaseURL: false)
        comps?.queryItems = [URLQueryItem(name: "relay_id", value: relayIdHex)] + extra
        return comps?.url
    }

    // MARK: - Delete a delivered message

    /// Deletes a record from our own mailbox once it has been dealt with.
    func delete(_ ref: RelayRecordRef, readable: Bool = true) async {
        guard let base = workerURL else { return }
        var extra: [URLQueryItem] = []
        if let record = ref.record { extra.append(URLQueryItem(name: "record", value: record)) }
        if !readable { extra.append(URLQueryItem(name: "reject", value: "1")) }
        guard let url = mailboxURL(base.appendingPathComponent("message/\(ref.messageId)"), extra) else { return }

        var req = URLRequest(url: url)
        req.httpMethod = "DELETE"

        do {
            let (_, resp) = try await session.data(for: req)
            let code = (resp as? HTTPURLResponse)?.statusCode ?? 0
            NetLogger.info("Relay", "delete msgId=\(ref.messageId) → HTTP \(code)")
        } catch {
            NetLogger.warn("Relay", "delete msgId=\(ref.messageId) failed: \(error.localizedDescription)")
        }
    }
}
