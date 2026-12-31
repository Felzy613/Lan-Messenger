import Foundation

/// An edit or delete that has to reach a peer who isn't on the LAN.
///
/// `edit_message` and `delete_message` are LAN-only, one-shot TCP writes: if the
/// peer is offline when you edit or delete, the change never reaches them. This
/// carries the same two operations through the cloud relay mailbox instead, so
/// the peer applies it the next time they poll.
///
/// Shape on the wire: the envelope is the *plaintext* of an ordinary relay
/// record. The Worker is untouched and still sees nothing but ciphertext — it
/// can't tell a control record from a chat message, and it never learns which
/// message was edited or deleted. Two consequences that matter:
///
///  * The record is stored under its own fresh `message_id`, never the target's.
///    The Worker answers a repeated id without storing it as a replacement
///    (older ones discard it outright), so re-uploading under the original's id
///    would change nothing while reporting success. A fresh id also means this
///    works whether or not the original is still sitting in the mailbox.
///  * A client older than 1.7 has no idea what this is and renders the marker
///    line as a literal chat message. Both ends need 1.7+ for relayed edits.
enum RelayControlOp: String, Codable {
    case edit
    case delete
}

struct RelayControlEnvelope: Equatable {
    let op: RelayControlOp
    /// The `message_id` of the message being edited or deleted.
    let target: String
    /// Replacement body. Present for `.edit`, nil for `.delete`.
    let text: String?
    /// When the edit/delete was made (Unix seconds).
    let at: Double

    /// Prefix that marks a relay plaintext as a control envelope rather than a
    /// chat body. Same convention as the `__FILE__:` prefix used for
    /// attachments in history.
    static let marker = "__CTRL__:"

    private struct Payload: Codable {
        let op: String
        let target: String
        let text: String?
        let at: Double
    }

    func encoded() -> String {
        let payload = Payload(op: op.rawValue, target: target, text: text, at: at)
        guard let data = try? JSONEncoder().encode(payload),
              let json = String(data: data, encoding: .utf8) else {
            return ""
        }
        return Self.marker + json
    }

    /// Parses a decrypted relay plaintext. Returns nil for ordinary chat text,
    /// which is the overwhelmingly common case, so the check stays a cheap
    /// prefix test before any JSON work.
    static func decode(_ plaintext: String) -> RelayControlEnvelope? {
        guard plaintext.hasPrefix(marker) else { return nil }
        let json = String(plaintext.dropFirst(marker.count))
        guard let data = json.data(using: .utf8),
              let payload = try? JSONDecoder().decode(Payload.self, from: data),
              let op = RelayControlOp(rawValue: payload.op) else { return nil }
        // A target that isn't a message id can't match anything; reject it here
        // rather than letting it reach the history store.
        guard WireID.isValid(payload.target) else { return nil }
        // An edit with no replacement body would blank the message.
        if op == .edit, (payload.text ?? "").isEmpty { return nil }
        return RelayControlEnvelope(op: op, target: payload.target,
                                    text: payload.text, at: payload.at)
    }

    /// Fresh id for the relay record that carries this envelope. Deliberately
    /// not the target's id — see the type's note on Worker dedup.
    static func newRecordId() -> String {
        UUID().uuidString.replacingOccurrences(of: "-", with: "").lowercased()
    }
}

/// The quote of a reply that goes through the relay.
///
/// Encrypted like the message, but beside it rather than inside: a client that
/// does not know the two extra fields ignores them and still shows the message,
/// where a marker in the text would be shown to the user as it is.
struct RelayReply: Codable, Equatable {
    var messageId: String
    var preview: String?
    var sender: String?

    enum CodingKeys: String, CodingKey {
        case messageId = "reply_to_message_id"
        case preview = "reply_to_preview"
        case sender = "reply_to_sender"
    }

    /// Bound to the message it belongs to, and never equal to a message's own
    /// AAD, so neither ciphertext can be passed off as the other.
    static func aad(for messageId: String) -> Data { Data("reply:\(messageId)".utf8) }

    func sealed(for peer: String, messageId: String) -> (b64: String, nonceB64: String)? {
        guard let json = try? JSONEncoder().encode(self),
              let (nonce, ciphertext) = try? SessionCrypto.encryptForPeer(
                myPrivate: KeyManager.shared.privateKey, peerPublicKeyB64: peer,
                plaintext: json, aad: Self.aad(for: messageId)) else { return nil }
        return (ciphertext, nonce)
    }

    static func open(_ msg: RelayPendingMessage) -> RelayReply? {
        guard let ciphertext = msg.replyB64, let nonce = msg.replyNonceB64,
              let json = try? SessionCrypto.decryptFromPeer(
                myPrivate: KeyManager.shared.privateKey, peerPublicKeyB64: msg.senderPublicKeyB64,
                nonceB64: nonce, ciphertextB64: ciphertext, aad: aad(for: msg.messageId)) else { return nil }
        guard var quote = try? JSONDecoder().decode(RelayReply.self, from: json),
              WireID.isValid(quote.messageId) else { return nil }
        // Saved with the message, like the quote in a LAN packet.
        quote.preview = MessageBody.receivedPreview(quote.preview)
        quote.sender = MessageBody.receivedPreview(quote.sender)
        return quote
    }
}
