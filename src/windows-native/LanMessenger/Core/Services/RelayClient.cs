using LanMessenger.Core.Crypto;
using LanMessenger.Core.Persistence;
using LanMessenger.Core.Protocol;
using NSec.Cryptography;
using System.Net.Http;
using System.Net.Http.Json;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace LanMessenger.Core.Services;

// MARK: - Relay address

/// <summary>
/// The relay address as the user typed it, checked.
///
/// Only an https URL with a host is usable. One without a scheme used to be
/// saved and then throw on every request, outside the try, which left the
/// message it was sending marked as in flight until a restart; http would put
/// relay_id, which opens the mailbox, on the wire in the clear. Settings shows
/// the problem and does not save such an address.
/// </summary>
public static class RelayEndpoint
{
    public const string NotHttps = "The relay address must start with https://";
    public const string Invalid  = "This is not a valid relay address.";

    /// What to tell the user, or null when the address is usable or empty.
    public static string? Problem(string? raw) => Parse(raw).Problem;

    /// Both null when the field is empty, which is how the relay is left unset.
    public static (Uri? Url, string? Problem) Parse(string? raw)
    {
        var text = (raw ?? "").Trim();
        if (text.Length == 0) return (null, null);
        if (!text.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return (null, NotHttps);
        if (text.Any(char.IsWhiteSpace) || text.StartsWith("https:///", StringComparison.OrdinalIgnoreCase)
            || !Uri.TryCreate(text, UriKind.Absolute, out var url) || url.Host.Length == 0
            || url.UserInfo.Length > 0 || url.Query.Length > 0 || url.Fragment.Length > 0)
            return (null, Invalid);
        return (url, null);
    }

    /// Below the address, keeping any path it has. `new Uri(baseUri, path)`
    /// would replace the last part of that path instead.
    public static Uri Below(Uri address, string path) => new(address.AbsoluteUri.TrimEnd('/') + "/" + path);
}

// MARK: - Data transfer objects

public sealed class RelayStoreRequest
{
    [JsonPropertyName("relay_id_hash")]       public string RelayIdHash        { get; set; } = "";
    [JsonPropertyName("message_id")]          public string MessageId          { get; set; } = "";
    [JsonPropertyName("ciphertext_b64")]      public string CiphertextB64      { get; set; } = "";
    [JsonPropertyName("nonce_b64")]           public string NonceB64           { get; set; } = "";
    [JsonPropertyName("sender_username")]     public string SenderUsername     { get; set; } = "";
    [JsonPropertyName("sender_public_key_b64")] public string SenderPublicKeyB64 { get; set; } = "";
    [JsonPropertyName("timestamp")]           public double Timestamp          { get; set; }
    [JsonPropertyName("ttl_s")]               public int    TtlS               { get; set; }
    // The encrypted quote of a reply (RelayReply). An older Worker drops both
    // fields and an older client ignores them; the message still arrives.
    [JsonPropertyName("reply_b64")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReplyB64 { get; set; }
    [JsonPropertyName("reply_nonce_b64")]
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? ReplyNonceB64 { get; set; }
}

/// <summary>
/// Names one record in our own mailbox. <paramref name="Record"/> tells apart two
/// records posted under one id; a Worker that does not send it ignores it on the
/// way back.
/// </summary>
public readonly record struct RelayRecordRef(string MessageId, string? Record);

/// One pending message returned by GET /pending.
public sealed class RelayPendingMessage
{
    public string  MessageId          { get; init; } = "";
    public string  CiphertextB64      { get; init; } = "";
    public string  NonceB64           { get; init; } = "";
    public string  SenderUsername     { get; init; } = "";
    public string  SenderPublicKeyB64 { get; init; } = "";
    public double  Timestamp          { get; init; }
    public string? ReplyB64           { get; init; }
    public string? ReplyNonceB64      { get; init; }
    public string? Record             { get; init; }

    public RelayRecordRef Ref => new(MessageId, Record);
}

/// <param name="Malformed">
/// Records that can never become a message. To be deleted, or they sit in the
/// mailbox and are fetched again every 30 seconds for three days.
/// </param>
public sealed record RelayFetch(List<RelayPendingMessage> Messages, List<RelayRecordRef> Malformed)
{
    public static RelayFetch Empty => new([], []);
}

public enum RelayStoreResult
{
    /// It has the record.
    Stored,
    /// The recipient has already collected this message.
    Collected,
    /// It will never take this one (too long, malformed).
    Refused,
    /// This mailbox is full.
    Full,
    /// Not reached, or not working right now.
    Unavailable,
}

/// <summary>What the Worker said to a /store.</summary>
/// <param name="Tracked">
/// It will also remember the recipient collecting the record, so posting again
/// after it expires is safe.
/// </param>
public readonly record struct RelayStoreOutcome(RelayStoreResult Result, bool Tracked = false);

/// What MessagingService needs from the relay; tests substitute their own.
public interface IRelayMailbox
{
    /// The usable relay address, or null when the relay is off or not set up.
    string? Endpoint { get; }
    Task<RelayStoreOutcome> StoreAsync(RelayStoreRequest request);
    /// `readable` is false for a record that was not a message for us at all.
    Task DeleteAsync(RelayRecordRef record, bool readable);
}

// MARK: - RelayClient

/// Thin async HTTP client that speaks to the Cloudflare cloud relay Worker.
///
/// All public methods are no-ops when RelayWorkerUrl is empty or the network
/// is unavailable; failures are silently swallowed so they never impact the
/// critical LAN path.
public sealed class RelayClient : IRelayMailbox
{
    public static RelayClient Shared { get; } = new();

    public const int TtlSeconds = 72 * 3600;

    private static readonly HttpClient _http = new(new SocketsHttpHandler
    {
        ConnectTimeout = TimeSpan.FromSeconds(6),
    })
    {
        Timeout = TimeSpan.FromSeconds(10),
    };

    private static Uri? WorkerBaseUri =>
        ConfigStore.Shared.Config.RelayEnabled
            ? RelayEndpoint.Parse(ConfigStore.Shared.Config.RelayWorkerUrl).Url
            : null;

    public string? Endpoint => WorkerBaseUri?.AbsoluteUri;

    private RelayClient() { }

    // MARK: - relay_id derivation

    /// Derives the private relay_id from the device's X25519 private key.
    /// relay_id = SHA256(private_key_bytes || "relay-v1")
    /// This is deterministic and never transmitted — only SHA256(relay_id) is.
    public byte[] DeriveRelayId()
    {
        var privateKeyBytes = KeyManager.Shared.PrivateKey.Export(NSec.Cryptography.KeyBlobFormat.RawPrivateKey);
        var info = Encoding.UTF8.GetBytes("relay-v1");
        var input = new byte[privateKeyBytes.Length + info.Length];
        Buffer.BlockCopy(privateKeyBytes, 0, input, 0, privateKeyBytes.Length);
        Buffer.BlockCopy(info, 0, input, privateKeyBytes.Length, info.Length);
        return SHA256.HashData(input);
    }

    /// Returns SHA256(relay_id) as lowercase hex.
    /// This is the value published in discovery packets as the mailbox address.
    public string RelayIdHash()
    {
        var relayId = DeriveRelayId();
        return Convert.ToHexString(SHA256.HashData(relayId)).ToLowerInvariant();
    }

    // MARK: - Store a message for an offline peer

    /// Posts an encrypted record to the recipient's mailbox. Only a 2xx with
    /// `{"ok":true}` in the body counts as stored: callers show "via relay" and
    /// stop retrying on the strength of it. Never throws.
    public async Task<RelayStoreOutcome> StoreAsync(RelayStoreRequest request)
    {
        try
        {
            if (WorkerBaseUri is not { } address || request.RelayIdHash.Length == 0)
                return new(RelayStoreResult.Unavailable);
            using var resp = await _http.PostAsJsonAsync(RelayEndpoint.Below(address, "store"), request);
            var outcome = Outcome((int)resp.StatusCode, await resp.Content.ReadAsStringAsync());
            LanLogger.Info("Relay", $"store msgId={request.MessageId} → HTTP {(int)resp.StatusCode} {outcome.Result}");
            return outcome;
        }
        catch (Exception ex)
        {
            LanLogger.Warn("Relay", $"store msgId={request.MessageId} failed: {ex.Message}");
            return new(RelayStoreResult.Unavailable);
        }
    }

    public static RelayStoreOutcome Outcome(int status, string body)
    {
        switch (status)
        {
            case >= 200 and < 300:
                try
                {
                    using var doc = JsonDocument.Parse(body);
                    bool Says(string name) => doc.RootElement.ValueKind == JsonValueKind.Object
                        && doc.RootElement.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.True;
                    if (!Says("ok")) return new(RelayStoreResult.Unavailable);
                    return Says("collected") ? new(RelayStoreResult.Collected)
                                             : new(RelayStoreResult.Stored, Says("tracked"));
                }
                catch (JsonException) { return new(RelayStoreResult.Unavailable); }
            case 429:
                return new(RelayStoreResult.Full);
            case 400 or 413:
                return new(RelayStoreResult.Refused);
            default:
                return new(RelayStoreResult.Unavailable);
        }
    }

    // MARK: - Fetch pending messages for this device

    /// Fetches all messages waiting in the cloud relay inbox for this device.
    public async Task<RelayFetch> FetchPendingAsync()
    {
        try
        {
            if (WorkerBaseUri is not { } address) return RelayFetch.Empty;
            using var resp = await _http.GetAsync(MailboxUri(address, "pending"));
            var fetched = resp.IsSuccessStatusCode ? DecodePending(await resp.Content.ReadAsStringAsync()) : null;
            if (fetched is null)
            {
                LanLogger.Warn("Relay", $"fetchPending → HTTP {(int)resp.StatusCode}");
                return RelayFetch.Empty;
            }
            LanLogger.Info("Relay", $"fetchPending → {fetched.Messages.Count} message(s), {fetched.Malformed.Count} malformed");
            return fetched;
        }
        catch (Exception ex)
        {
            LanLogger.Warn("Relay", $"fetchPending failed: {ex.Message}");
            return RelayFetch.Empty;
        }
    }

    /// <summary>
    /// Reads the reply one record at a time. Anybody can post to a mailbox, so
    /// one bad record must cost that record and not everybody's messages: the
    /// list used to be decoded as a whole, and a single null timestamp hid the
    /// entire mailbox until it expired. Null when it is not a JSON list.
    /// </summary>
    public static RelayFetch? DecodePending(string json)
    {
        JsonDocument doc;
        try { doc = JsonDocument.Parse(RepairSurrogates(json)); }
        catch (JsonException) { return null; }
        using (doc)
        {
            if (doc.RootElement.ValueKind != JsonValueKind.Array) return null;
            var result = RelayFetch.Empty;
            foreach (var item in doc.RootElement.EnumerateArray())
            {
                if (item.ValueKind != JsonValueKind.Object) continue;
                string? Str(string name) =>
                    item.TryGetProperty(name, out var v) && v.ValueKind == JsonValueKind.String ? v.GetString() : null;

                if (Str("message_id") is not { } id || !WireId.IsValid(id)) continue;
                var record = Str("record");
                if (Str("ciphertext_b64") is not { } ciphertext || Str("nonce_b64") is not { } nonce
                    || Str("sender_public_key_b64") is not { } key || !PeerId.IsKey(key))
                {
                    result.Malformed.Add(new RelayRecordRef(id, record));
                    continue;
                }
                // The clock is decoration; a message is not lost over a bad one.
                var timestamp = WireTimestamp.Usable(
                    item.TryGetProperty("timestamp", out var t) && t.ValueKind == JsonValueKind.Number
                        && t.TryGetDouble(out var at) ? at : double.NaN,
                    DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0);
                result.Messages.Add(new RelayPendingMessage
                {
                    MessageId = id, CiphertextB64 = ciphertext, NonceB64 = nonce,
                    SenderUsername = Str("sender_username") ?? "", SenderPublicKeyB64 = key, Timestamp = timestamp,
                    ReplyB64 = Str("reply_b64"), ReplyNonceB64 = Str("reply_nonce_b64"), Record = record,
                });
            }
            return result;
        }
    }

    // A pair, half of one, or any other escape, which must be stepped over
    // whole so that `\\ud83d` is not read as an escape.
    private static readonly Regex Escapes = new(
        @"\\u[dD][89abAB][0-9a-fA-F]{2}\\u[dD][c-fC-F][0-9a-fA-F]{2}|(?<half>\\u[dD][89a-fA-F][0-9a-fA-F]{2})|\\.",
        RegexOptions.CultureInvariant | RegexOptions.Singleline);

    /// Replaces half of a `\ud83d\ude00` pair standing on its own with U+FFFD.
    /// Older Workers cut names at 64 units, which can split an emoji, and
    /// reading such a string throws.
    private static string RepairSurrogates(string json) =>
        Escapes.Replace(json, m => m.Groups["half"].Success ? @"\ufffd" : m.Value);

    /// Our own mailbox: relay_id is the proof of ownership.
    private Uri MailboxUri(Uri address, string path) =>
        RelayEndpoint.Below(address, $"{path}?relay_id={Convert.ToHexString(DeriveRelayId()).ToLowerInvariant()}");

    // MARK: - Delete a delivered message

    /// Deletes a record from our own mailbox once it has been dealt with. Never throws.
    public async Task DeleteAsync(RelayRecordRef record, bool readable)
    {
        try
        {
            if (WorkerBaseUri is not { } address) return;
            var url = MailboxUri(address, $"message/{record.MessageId}").AbsoluteUri
                      + (record.Record is { } name ? $"&record={Uri.EscapeDataString(name)}" : "")
                      + (readable ? "" : "&reject=1");
            using var resp = await _http.DeleteAsync(url);
            LanLogger.Info("Relay", $"delete msgId={record.MessageId} → HTTP {(int)resp.StatusCode}");
        }
        catch (Exception ex)
        {
            LanLogger.Warn("Relay", $"delete msgId={record.MessageId} failed: {ex.Message}");
        }
    }
}
