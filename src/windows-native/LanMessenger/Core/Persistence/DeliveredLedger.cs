using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanMessenger.Core.Persistence;

/// <summary>
/// Ids of messages this device has already dealt with but no longer shows.
///
/// Re-delivery is normal: a sender keeps a message until it hears a receipt, and
/// a relay copy can turn up days after the LAN one. Duplicates used to be
/// recognised only by finding the id in history, so a message that had left
/// history (deleted here, its chat deleted, or pushed out by the 200-entry cap)
/// came back as new. An id is noted here at the moment it leaves, and also when
/// a sender withdraws a message that has not arrived yet.
///
/// Not a list of everything received: history is still the first place to look.
/// If an id were written here on receipt and the app died before history was
/// saved, the message would be lost and its re-send refused.
/// </summary>
public sealed class DeliveredLedger
{
    public static DeliveredLedger Shared { get; } = new(TestIsolation.IsActive
        ? TestIsolation.ScratchPath("delivered.json")
        : Path.Combine(ConfigStore.Shared.AppDataDirectory, "delivered.json"));

    /// Per peer, so one contact can only ever push out their own ids.
    public const int MaxPerPeer = 1000;
    public const int MaxPeers   = 500;

    private sealed class Bucket
    {
        [JsonPropertyName("ids")] public List<string> Ids { get; set; } = [];
        /// Last use, so the longest-silent peer goes first past MaxPeers.
        [JsonPropertyName("at")]  public double       At  { get; set; }
    }

    private readonly string _path;
    private readonly Dictionary<string, Bucket> _buckets = [];

    public DeliveredLedger(string path)
    {
        _path = path;
        try
        {
            if (File.Exists(path))
                _buckets = JsonSerializer.Deserialize<Dictionary<string, Bucket>>(File.ReadAllText(path)) ?? [];
        }
        catch (Exception ex) when (ex is IOException or JsonException or UnauthorizedAccessException) { }
    }

    public bool Contains(string messageId, string peer) =>
        _buckets.TryGetValue(peer, out var bucket) && bucket.Ids.Contains(messageId);

    public void Record(IEnumerable<string> messageIds, string peer)
    {
        var bucket = _buckets.GetValueOrDefault(peer) ?? new Bucket();
        var fresh = messageIds.Except(bucket.Ids).ToList();
        if (fresh.Count == 0) return;
        bucket.Ids = bucket.Ids.Concat(fresh).TakeLast(MaxPerPeer).ToList();
        bucket.At  = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
        _buckets[peer] = bucket;
        while (_buckets.Count > MaxPeers) _buckets.Remove(_buckets.MinBy(kv => kv.Value.At).Key);

        // Written before the history it describes is saved: the other way
        // round, a crash in between brings the message back.
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(_buckets));
            File.Move(tmp, _path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
