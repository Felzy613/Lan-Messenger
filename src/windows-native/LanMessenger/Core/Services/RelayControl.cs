using LanMessenger.Core.Crypto;
using LanMessenger.Core.Protocol;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanMessenger.Core.Services;

public enum RelayControlOp { Edit, Delete }

/// <summary>
/// An edit or delete that has to reach a peer who isn't on the LAN.
///
/// edit_message and delete_message are LAN-only, one-shot TCP writes: if the
/// peer is offline when you edit or delete, the change never reaches them. This
/// carries the same two operations through the cloud relay mailbox instead, so
/// the peer applies it the next time they poll.
///
/// Shape on the wire: the envelope is the *plaintext* of an ordinary relay
/// record. The Worker is untouched and still sees nothing but ciphertext — it
/// can't tell a control record from a chat message, and it never learns which
/// message was edited or deleted. Two consequences that matter:
///
///  * The record is stored under its own fresh message_id, never the target's.
///    The Worker answers a repeated id without storing it as a replacement
///    (older ones discard it outright), so re-uploading under the original's id
///    would change nothing while reporting success. A fresh id also means this
///    works whether or not the original is still in the mailbox.
///  * A client older than 1.7 has no idea what this is and renders the marker
///    line as a literal chat message. Both ends need 1.7+ for relayed edits.
/// </summary>
public sealed record RelayControlEnvelope(RelayControlOp Op, string Target, string? Text, double At)
{
    /// Prefix that marks a relay plaintext as a control envelope rather than a
    /// chat body. Same convention as the "__FILE__:" prefix used for
    /// attachments in history.
    public const string Marker = "__CTRL__:";

    private sealed class Payload
    {
        [JsonPropertyName("op")]     public string  Op     { get; set; } = "";
        [JsonPropertyName("target")] public string  Target { get; set; } = "";
        [JsonPropertyName("text")]   public string? Text   { get; set; }
        [JsonPropertyName("at")]     public double  At     { get; set; }
    }

    public string Encoded()
    {
        var payload = new Payload
        {
            Op     = Op == RelayControlOp.Edit ? "edit" : "delete",
            Target = Target,
            Text   = Text,
            At     = At,
        };
        return Marker + JsonSerializer.Serialize(payload);
    }

    /// <summary>
    /// Parses a decrypted relay plaintext. Returns null for ordinary chat text,
    /// which is the overwhelmingly common case, so the check stays a cheap
    /// prefix test before any JSON work.
    /// </summary>
    public static RelayControlEnvelope? Decode(string plaintext)
    {
        if (string.IsNullOrEmpty(plaintext) || !plaintext.StartsWith(Marker, StringComparison.Ordinal))
            return null;

        Payload? payload;
        try
        {
            payload = JsonSerializer.Deserialize<Payload>(plaintext[Marker.Length..]);
        }
        catch (JsonException)
        {
            return null;
        }
        // Swift's decoder refuses a number too large for a double; this one
        // reads it as infinity.
        if (payload is null || !double.IsFinite(payload.At)) return null;

        RelayControlOp op;
        switch (payload.Op)
        {
            case "edit":   op = RelayControlOp.Edit;   break;
            case "delete": op = RelayControlOp.Delete; break;
            default: return null;
        }

        // A target that isn't a message id can't match anything; reject it here
        // rather than letting it reach the history store.
        if (!WireId.IsValid(payload.Target)) return null;
        // An edit with no replacement body would blank the message.
        if (op == RelayControlOp.Edit && string.IsNullOrEmpty(payload.Text)) return null;

        return new RelayControlEnvelope(op, payload.Target, payload.Text, payload.At);
    }

    /// Fresh id for the relay record that carries this envelope. Deliberately
    /// not the target's id — see the type's note on Worker dedup.
    public static string NewRecordId() => Guid.NewGuid().ToString("N").ToLowerInvariant();
}

/// <summary>
/// The quote of a reply that goes through the relay.
///
/// Encrypted like the message, but beside it rather than inside: a client that
/// does not know the two extra fields ignores them and still shows the message,
/// where a marker in the text would be shown to the user as it is.
/// </summary>
public sealed record RelayReply(
    [property: JsonPropertyName("reply_to_message_id")] string  MessageId,
    [property: JsonPropertyName("reply_to_preview")]    string? Preview,
    [property: JsonPropertyName("reply_to_sender")]     string? Sender)
{
    /// Bound to the message it belongs to, and never equal to a message's own
    /// AAD, so neither ciphertext can be passed off as the other.
    public static byte[] AadFor(string messageId) => Encoding.UTF8.GetBytes("reply:" + messageId);

    public (string NonceB64, string CiphertextB64) Sealed(string peer, string messageId) =>
        SessionCrypto.EncryptForPeer(KeyManager.Shared.PrivateKey, peer,
                                     JsonSerializer.SerializeToUtf8Bytes(this), AadFor(messageId));

    /// Null when there is no quote, or none that can be read. The message is
    /// shown either way.
    public static RelayReply? Open(RelayPendingMessage msg)
    {
        if (msg.ReplyB64 is null || msg.ReplyNonceB64 is null) return null;
        try
        {
            var reply = JsonSerializer.Deserialize<RelayReply>(SessionCrypto.DecryptFromPeer(
                KeyManager.Shared.PrivateKey, msg.SenderPublicKeyB64,
                msg.ReplyNonceB64, msg.ReplyB64, AadFor(msg.MessageId)));
            if (reply is null || !WireId.IsValid(reply.MessageId)) return null;
            // Saved with the message, like the quote in a LAN packet.
            return reply with
            {
                Preview = MessageBody.ReceivedPreview(reply.Preview),
                Sender  = MessageBody.ReceivedPreview(reply.Sender),
            };
        }
        catch (Exception) { return null; }
    }
}
