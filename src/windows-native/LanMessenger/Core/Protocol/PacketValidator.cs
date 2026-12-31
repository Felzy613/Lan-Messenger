using System.Text.Json;
using LanMessenger.Core.Persistence;

namespace LanMessenger.Core.Protocol;

public static class PacketValidator
{
    private static readonly JsonSerializerOptions _opts = new() { PropertyNameCaseInsensitive = false };

    /// Longest sender name accepted. A name is stored with every message and
    /// drawn on one line; nobody has one this long.
    public const int MaxNameLength = 1024;

    // Validate a TCP frame body. Returns a ValidatedPacket or null (silently dropped).
    public static ValidatedPacket? Validate(byte[] data, string senderIP, string ownPublicKeyB64)
    {
        try
        {
            using var doc = JsonDocument.Parse(data);
            var root = doc.RootElement;

            if (!root.TryGetProperty("type", out var typeProp)) return null;
            var typeStr = typeProp.GetString() ?? "";

            // Self-suppression by public key
            if (root.TryGetProperty("sender_public_key_b64", out var keyProp) &&
                keyProp.GetString() == ownPublicKeyB64)
                return null;

            // Every TCP packet carries these. System.Text.Json leaves a missing
            // property at its default and a JSON null as null, whatever the C#
            // type says, and the handlers run on the UI thread, where the
            // NullReferenceException then reached the user as an error dialog.
            if (!HasAll(root, "sender", "sender_public_key_b64", "port")) return null;
            if (!HasUsableSender(root.GetProperty("sender").GetString()!,
                                 root.GetProperty("sender_public_key_b64").GetString()!,
                                 root.GetProperty("port").GetInt32())) return null;

            switch (typeStr)
            {
                case "text":
                {
                    if (!HasAll(root, "message_id", "timestamp", "nonce", "ciphertext")) return null;
                    var pkt = JsonSerializer.Deserialize<TextPacket>(data);
                    if (pkt is null || !WireId.IsValid(pkt.MessageId)) return null;
                    if (!WireTimestamp.IsValid(pkt.Timestamp)) return null;
                    if (!ValidateNonce(pkt.Nonce)) return null;
                    return new ValidatedText(pkt, senderIP);
                }
                case "typing":
                {
                    if (!HasAll(root, "active")) return null;
                    var pkt = JsonSerializer.Deserialize<TypingPacket>(data);
                    if (pkt is null) return null;
                    return new ValidatedTyping(pkt, senderIP);
                }
                case "sent_receipt":
                case "read_receipt":
                {
                    var pkt = JsonSerializer.Deserialize<ReceiptPacket>(data);
                    if (pkt is null || !WireId.IsValid(pkt.MessageId)) return null;
                    return new ValidatedReceipt(pkt, senderIP);
                }
                case "delete_message":
                {
                    var pkt = JsonSerializer.Deserialize<ReceiptPacket>(data);
                    if (pkt is null || !WireId.IsValid(pkt.MessageId)) return null;
                    return new ValidatedDelete(pkt, senderIP);
                }
                case "edit_message":
                {
                    // Same shape as `text` — the payload is the replacement
                    // body, encrypted with the original message_id as AAD.
                    if (!HasAll(root, "message_id", "timestamp", "nonce", "ciphertext")) return null;
                    var pkt = JsonSerializer.Deserialize<TextPacket>(data);
                    if (pkt is null || !WireId.IsValid(pkt.MessageId)) return null;
                    if (!WireTimestamp.IsValid(pkt.Timestamp)) return null;
                    if (!ValidateNonce(pkt.Nonce)) return null;
                    return new ValidatedEdit(pkt, senderIP);
                }
                case "file_start":
                {
                    if (!HasAll(root, "transfer_id", "filename", "size")) return null;
                    var pkt = JsonSerializer.Deserialize<FileStartPacket>(data);
                    if (pkt is null || !WireId.IsValid(pkt.TransferId)) return null;
                    if (pkt.Size < 0 || pkt.Size > 2L * 1024 * 1024 * 1024) return null;
                    return new ValidatedFileStart(pkt, senderIP);
                }
                case "file_chunk":
                {
                    if (!HasAll(root, "transfer_id", "nonce", "ciphertext")) return null;
                    var pkt = JsonSerializer.Deserialize<FileChunkPacket>(data);
                    if (pkt is null || !WireId.IsValid(pkt.TransferId)) return null;
                    if (!ValidateNonce(pkt.Nonce)) return null;
                    return new ValidatedFileChunk(pkt, senderIP);
                }
                case "file_end":
                {
                    var pkt = JsonSerializer.Deserialize<FileEndPacket>(data);
                    if (pkt is null || !WireId.IsValid(pkt.TransferId)) return null;
                    return new ValidatedFileEnd(pkt, senderIP);
                }
                // Remote desktop. Shape only — the policy rules (invite must
                // come from a saved contact, one session in flight per peer,
                // media_attach must match an open accept window) need contact
                // state and a clock, so they live in AppModel and
                // RemoteSessionRegistry. This validator is a pure function over
                // one frame and has neither.
                case "remote_invite":
                case "remote_accept":
                {
                    if (!HasAll(root, "session_id", "nonce", "ciphertext")) return null;
                    var pkt = JsonSerializer.Deserialize<RemoteSessionPacket>(data);
                    if (pkt is null) return null;
                    if (!Core.Crypto.RemoteSessionCrypto.IsSessionId(pkt.SessionId)) return null;
                    if (!ValidateNonce(pkt.Nonce)) return null;
                    return typeStr == "remote_invite"
                        ? new ValidatedRemoteInvite(pkt, senderIP)
                        : new ValidatedRemoteAccept(pkt, senderIP);
                }

                case "remote_decline":
                case "remote_end":
                case "media_attach":
                {
                    var pkt = JsonSerializer.Deserialize<RemoteControlPacket>(data);
                    if (pkt is null) return null;
                    if (!Core.Crypto.RemoteSessionCrypto.IsSessionId(pkt.SessionId)) return null;
                    return typeStr switch
                    {
                        "remote_decline" => new ValidatedRemoteDecline(pkt, senderIP),
                        "remote_end"     => new ValidatedRemoteEnd(pkt, senderIP),
                        _                => new ValidatedMediaAttach(pkt, senderIP),
                    };
                }

                default:
                    return null;
            }
        }
        catch
        {
            return null;
        }
    }

    // Validate a UDP datagram as a discovery packet.
    public static DiscoveryPacket? ValidateDiscovery(
        byte[] data, string senderIP, string ownPublicKeyB64, HashSet<string> ownIPs)
    {
        // Drop own-sourced packets by IP
        if (ownIPs.Contains(senderIP)) return null;

        try
        {
            using var doc = JsonDocument.Parse(data);
            if (!HasAll(doc.RootElement, "type", "username", "port", "public_key_b64", "ips")) return null;
            var pkt = JsonSerializer.Deserialize<DiscoveryPacket>(data);
            if (pkt is null || pkt.Ips.Any(ip => ip is null)) return null;
            if (pkt.Type != "discovery" && pkt.Type != "discovery_reply" && pkt.Type != "goodbye") return null;
            if (pkt.PublicKeyB64 == ownPublicKeyB64) return null;
            if (!HasUsableSender(pkt.Username, pkt.PublicKeyB64, pkt.Port)) return null;
            return pkt;
        }
        catch
        {
            return null;
        }
    }

    // Present and not null. Swift's decoder refuses a packet that fails this, so
    // a check missing here is a packet only Windows accepts.
    private static bool HasAll(JsonElement root, params string[] names) =>
        names.All(n => root.TryGetProperty(n, out var v) && v.ValueKind != JsonValueKind.Null);

    // The key names the peer everywhere from here on: the peer table, the saved
    // contact, the history bucket. One that is not a key never leaves this file.
    private static bool HasUsableSender(string name, string key, int port) =>
        name.Length <= MaxNameLength && PeerId.IsKey(key) && port is >= 0 and <= 65535;

    // Nonce must be exactly 12 bytes when base64-decoded.
    public static bool ValidateNonce(string b64)
    {
        try
        {
            var bytes = Convert.FromBase64String(b64);
            return bytes.Length == 12;
        }
        catch { return false; }
    }

    // Windows-aware filename sanitization.
    // Path.GetFileName handles both '/' and '\' separators on Windows.
    public static string SanitizeFilename(string name)
    {
        var component = Path.GetFileName(name.Replace('/', Path.DirectorySeparatorChar));
        var stripped = component.Trim().Replace("\0", "");
        return stripped.Length == 0 ? "file" : stripped;
    }
}
