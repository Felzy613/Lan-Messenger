import Foundation

enum ValidationError: Error, CustomStringConvertible {
    case missingType
    case unknownType(String)
    case selfPacket
    case invalidNonce
    case invalidFileSize
    case missingRequiredField(String)
    case invalidTimestamp
    case invalidIdentifier(String)
    case invalidSender

    var description: String {
        switch self {
        case .missingType:               return "Packet missing 'type' field"
        case .unknownType(let t):        return "Unknown packet type: \(t)"
        case .selfPacket:                return "Packet originated from self"
        case .invalidNonce:              return "Nonce is not exactly 12 bytes"
        case .invalidFileSize:           return "File size out of range"
        case .missingRequiredField(let f): return "Missing required field: \(f)"
        case .invalidTimestamp:          return "Timestamp is not a usable date"
        case .invalidIdentifier(let f):  return "\(f) is not 32 lowercase hex characters"
        case .invalidSender:             return "Sender name, key or port is not usable"
        }
    }
}

enum PacketValidator {

    static let maxFrameSize: Int = 50 * 1024 * 1024   // 50 MiB

    /// Longest sender name accepted. A name is stored with every message and
    /// drawn on one line; nobody has one this long.
    static let maxNameLength = 1024

    // The fields every TCP packet shares, read before its type is known. Lenient
    // on purpose: whether a field is required is for each packet to say.
    private struct Spine: Decodable {
        let type: String?
        let sender: String?
        let senderPublicKeyB64: String?
        let port: Int?

        enum CodingKeys: String, CodingKey {
            case type, sender, port
            case senderPublicKeyB64 = "sender_public_key_b64"
        }

        init(from decoder: Decoder) throws {
            let c = try decoder.container(keyedBy: CodingKeys.self)
            type               = try? c.decode(String.self, forKey: .type)
            sender             = try? c.decode(String.self, forKey: .sender)
            senderPublicKeyB64 = try? c.decode(String.self, forKey: .senderPublicKeyB64)
            port               = try? c.decode(Int.self, forKey: .port)
        }

        var isUsable: Bool {
            guard let sender, let senderPublicKeyB64, let port else { return false }
            return sender.utf16.count <= PacketValidator.maxNameLength
                && PeerID.isKey(senderPublicKeyB64)
                && (0...65535).contains(port)
        }
    }

    // Validate a parsed JSON dict. `isValidJSONObject` is what makes this safe:
    // `JSONSerialization.data` answers an infinite number with an NSException,
    // which `try?` cannot catch.
    static func validate(
        json: [String: Any],
        senderIP: String,
        ownPublicKeyB64: String
    ) -> Result<ValidatedPacket, ValidationError> {
        guard JSONSerialization.isValidJSONObject(json),
              let data = try? JSONSerialization.data(withJSONObject: json) else {
            return .failure(.missingType)
        }
        return validate(data: data, senderIP: senderIP, ownPublicKeyB64: ownPublicKeyB64)
    }

    // Validate and parse a frame body received over TCP.
    // ownPublicKeyB64: base64 of our X25519 public key (used for self-suppression).
    //
    // Always decode from the bytes that arrived. This used to parse them, write
    // them out again and decode the copy; `JSONSerialization` reads `-1e999` as
    // -infinity and raises an Objective-C exception when asked to write it, so
    // one packet from anybody on the LAN ended the app.
    static func validate(
        data: Data,
        senderIP: String,
        ownPublicKeyB64: String
    ) -> Result<ValidatedPacket, ValidationError> {

        guard let spine = try? JSONDecoder().decode(Spine.self, from: data),
              let typeStr = spine.type else {
            return .failure(.missingType)
        }
        guard let packetType = PacketType(rawValue: typeStr) else {
            return .failure(.unknownType(typeStr))
        }

        // Self-suppression: drop if the sender_public_key_b64 equals our own
        if spine.senderPublicKeyB64 == ownPublicKeyB64 {
            return .failure(.selfPacket)
        }
        // Discovery names its key differently and is checked in its own case.
        if packetType != .discovery, packetType != .discoveryReply, !spine.isUsable {
            return .failure(.invalidSender)
        }

        switch packetType {
        case .discovery, .discoveryReply:
            guard let pkt = try? JSONDecoder().decode(DiscoveryPacket.self, from: data) else {
                return .failure(.missingRequiredField("discovery fields"))
            }
            if pkt.publicKeyB64 == ownPublicKeyB64 { return .failure(.selfPacket) }
            guard hasUsableSender(pkt) else { return .failure(.invalidSender) }
            return .success(.discovery(pkt, senderIP: senderIP))

        case .text:
            guard let pkt = try? JSONDecoder().decode(TextPacket.self, from: data) else {
                return .failure(.missingRequiredField("text fields"))
            }
            guard WireID.isValid(pkt.messageId) else { return .failure(.invalidIdentifier("message_id")) }
            guard WireTimestamp.isValid(pkt.timestamp) else { return .failure(.invalidTimestamp) }
            guard validateNonce(pkt.nonce) else { return .failure(.invalidNonce) }
            return .success(.text(pkt, senderIP: senderIP))

        case .typing:
            guard let pkt = try? JSONDecoder().decode(TypingPacket.self, from: data) else {
                return .failure(.missingRequiredField("typing fields"))
            }
            return .success(.typing(pkt, senderIP: senderIP))

        case .sentReceipt, .readReceipt:
            guard let pkt = try? JSONDecoder().decode(ReceiptPacket.self, from: data) else {
                return .failure(.missingRequiredField("receipt fields"))
            }
            guard WireID.isValid(pkt.messageId) else { return .failure(.invalidIdentifier("message_id")) }
            return .success(.receipt(pkt, senderIP: senderIP))

        case .deleteMessage:
            guard let pkt = try? JSONDecoder().decode(ReceiptPacket.self, from: data) else {
                return .failure(.missingRequiredField("delete_message fields"))
            }
            guard WireID.isValid(pkt.messageId) else { return .failure(.invalidIdentifier("message_id")) }
            return .success(.delete(pkt, senderIP: senderIP))

        case .editMessage:
            // Same shape as `text` — the payload is the replacement body,
            // encrypted with the original message_id as AAD.
            guard let pkt = try? JSONDecoder().decode(TextPacket.self, from: data) else {
                return .failure(.missingRequiredField("edit_message fields"))
            }
            guard WireID.isValid(pkt.messageId) else { return .failure(.invalidIdentifier("message_id")) }
            guard WireTimestamp.isValid(pkt.timestamp) else { return .failure(.invalidTimestamp) }
            guard validateNonce(pkt.nonce) else { return .failure(.invalidNonce) }
            return .success(.edit(pkt, senderIP: senderIP))

        case .fileStart:
            guard let pkt = try? JSONDecoder().decode(FileStartPacket.self, from: data) else {
                return .failure(.missingRequiredField("file_start fields"))
            }
            guard WireID.isValid(pkt.transferId) else { return .failure(.invalidIdentifier("transfer_id")) }
            guard pkt.size >= 0 && pkt.size <= 2 * 1024 * 1024 * 1024 else {
                return .failure(.invalidFileSize)
            }
            return .success(.fileStart(pkt, senderIP: senderIP))

        case .fileChunk:
            guard let pkt = try? JSONDecoder().decode(FileChunkPacket.self, from: data) else {
                return .failure(.missingRequiredField("file_chunk fields"))
            }
            guard WireID.isValid(pkt.transferId) else { return .failure(.invalidIdentifier("transfer_id")) }
            guard validateNonce(pkt.nonce) else { return .failure(.invalidNonce) }
            return .success(.fileChunk(pkt, senderIP: senderIP))

        case .fileEnd:
            guard let pkt = try? JSONDecoder().decode(FileEndPacket.self, from: data) else {
                return .failure(.missingRequiredField("file_end fields"))
            }
            guard WireID.isValid(pkt.transferId) else { return .failure(.invalidIdentifier("transfer_id")) }
            return .success(.fileEnd(pkt, senderIP: senderIP))

        // Remote desktop. Shape only — the policy rules (invite must come from a
        // saved contact, only one session in flight per peer, media_attach must
        // match an open accept window) need contact state and a clock, so they
        // live in AppModel and RemoteSessionRegistry rather than here. This
        // validator is a pure function over one frame and has neither.
        case .remoteInvite, .remoteAccept:
            guard let pkt = try? JSONDecoder().decode(RemoteSessionPacket.self, from: data) else {
                return .failure(.missingRequiredField("\(typeStr) fields"))
            }
            guard WireID.isValid(pkt.sessionId) else { return .failure(.invalidIdentifier("session_id")) }
            guard validateNonce(pkt.nonce) else { return .failure(.invalidNonce) }
            return .success(packetType == .remoteInvite
                            ? .remoteInvite(pkt, senderIP: senderIP)
                            : .remoteAccept(pkt, senderIP: senderIP))

        case .remoteDecline, .remoteEnd, .mediaAttach:
            guard let pkt = try? JSONDecoder().decode(RemoteControlPacket.self, from: data) else {
                return .failure(.missingRequiredField("\(typeStr) fields"))
            }
            guard WireID.isValid(pkt.sessionId) else { return .failure(.invalidIdentifier("session_id")) }
            switch packetType {
            case .remoteDecline: return .success(.remoteDecline(pkt, senderIP: senderIP))
            case .remoteEnd:     return .success(.remoteEnd(pkt, senderIP: senderIP))
            default:             return .success(.mediaAttach(pkt, senderIP: senderIP))
            }
        }
    }

    // Validate and parse a UDP datagram (discovery only).
    static func validateDiscovery(
        data: Data,
        senderIP: String,
        ownPublicKeyB64: String,
        ownIPs: Set<String>
    ) -> DiscoveryPacket? {
        guard !ownIPs.contains(senderIP) else { return nil }
        guard let pkt = try? JSONDecoder().decode(DiscoveryPacket.self, from: data),
              pkt.type == "discovery" || pkt.type == "discovery_reply" || pkt.type == "goodbye" else {
            return nil
        }
        guard pkt.publicKeyB64 != ownPublicKeyB64, hasUsableSender(pkt) else { return nil }
        return pkt
    }

    // MARK: - Helpers

    // The key names the peer everywhere from here on: the peer table, the saved
    // contact, the history bucket. One that is not a key never leaves this file.
    private static func hasUsableSender(_ pkt: DiscoveryPacket) -> Bool {
        PeerID.isKey(pkt.publicKeyB64)
            && pkt.username.utf16.count <= maxNameLength
            && (0...65535).contains(pkt.port)
    }

    static func validateNonce(_ b64: String) -> Bool {
        guard let data = Data(base64Encoded: b64) else { return false }
        return data.count == 12
    }

    // Sanitize a filename from a file_start packet.
    // Mirrors Python: Path(name).name.strip() or "file", then remove null bytes.
    // On POSIX, backslashes are NOT path separators, so they are preserved (same as Python on macOS).
    static func sanitizeFilename(_ name: String) -> String {
        // Split on "/" and take the last component — equivalent to Path(name).name on POSIX
        let component = name.components(separatedBy: "/").last ?? ""
        let stripped = component
            .trimmingCharacters(in: .whitespaces)
            .replacingOccurrences(of: "\0", with: "")
        return stripped.isEmpty ? "file" : stripped
    }
}
