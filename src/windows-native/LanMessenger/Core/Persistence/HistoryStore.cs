using LanMessenger.Core.Crypto;
using LanMessenger.Core.Networking.Media;
using LanMessenger.Core.Protocol;
using LanMessenger.Core.Services;
using NSec.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace LanMessenger.Core.Persistence;

public sealed class MessageEntry : IJsonOnDeserialized
{
    [JsonPropertyName("sender")]            public string Sender           { get; set; } = "";
    [JsonPropertyName("text")]              public string Text             { get; set; } = "";
    [JsonPropertyName("incoming")]          public bool   Incoming         { get; set; }
    // One date that cannot be formatted breaks the conversation list, and one
    // that cannot be serialized fails every save after it, so neither gets in.
    [JsonPropertyName("timestamp")]
    public double Timestamp
    {
        get => _timestamp;
        set => _timestamp = WireTimestamp.Usable(value, 0);
    }
    private double _timestamp;
    [JsonPropertyName("message_id")]        public string? MessageId       { get; set; }
    [JsonPropertyName("status")]            public string Status           { get; set; } = "";
    [JsonPropertyName("read_receipt_sent")] public bool   ReadReceiptSent  { get; set; }
    // Local-only reply metadata. Optional — older history files load fine.
    [JsonPropertyName("reply_to_message_id")] public string? ReplyToMessageId { get; set; }
    [JsonPropertyName("reply_to_preview")]    public string? ReplyToPreview   { get; set; }
    [JsonPropertyName("reply_to_sender")]     public string? ReplyToSender    { get; set; }
    // "relay" when this message transited the cloud relay Worker; null for direct LAN delivery.
    [JsonPropertyName("delivery_path")]     public string? DeliveryPath    { get; set; }
    // True when this message was deleted (locally or via delete_message). Text and
    // reply preview fields are cleared; the UI renders a "deleted" placeholder.
    [JsonPropertyName("deleted")]           public bool   Deleted          { get; set; }
    // True when the sender replaced this message's text after sending it.
    // Timestamp keeps the ORIGINAL send time so an edit doesn't move the
    // message in the thread; EditedAt records when the edit happened.
    [JsonPropertyName("edited")]            public bool   Edited           { get; set; }
    [JsonPropertyName("edited_at")]
    public double? EditedAt
    {
        get => _editedAt;
        set => _editedAt = value is { } at && WireTimestamp.IsValid(at) ? at : null;
    }
    private double? _editedAt;

    void IJsonOnDeserialized.OnDeserialized()
    {
        Text ??= "";
        if (IsForgedRecord) Text = MessageBody.Plain(Text);
    }

    // A marked text this app cannot have written, so it came from a peer (or the
    // keyboard) through a version that stored text as it arrived. Shown as the
    // ordinary message it is. A forged attachment sent as a plain LAN message
    // looks exactly like a real one; AttachmentPath is what limits that one.
    // Private, so System.Text.Json does not write it into the file.
    private bool IsForgedRecord =>
        RemoteAuditRecord.IsAudit(Text)
            // See RemoteAuditRecord.HistoryEntry: never incoming, never an id.
            ? Incoming || MessageId is not null
            // Attachments are never edited, relayed, or sent as a reply.
            : Edited || (Incoming && (DeliveryPath is not null || ReplyToMessageId is not null
                                      || ReplyToPreview is not null));
    // Why an attachment was not sent or did not arrive, as its bubble says it.
    // null for every other entry; older versions ignore the field.
    [JsonPropertyName("file_error")]        public string? FileError       { get; set; }
    // Set on an incoming message that has been read here while its sender could
    // not be told. ReadReceiptSent really means "read"; this is the part of its
    // name it could not promise. Cleared when the receipt is written.
    [JsonPropertyName("read_receipt_owed")] public bool   ReadReceiptOwed  { get; set; }

    // Identity comparison used by deletion/removal — prefer MessageId when both
    // entries have one, otherwise fall back to timestamp+sender+text+direction.
    public static bool SameEntry(MessageEntry a, MessageEntry b)
    {
        if (!string.IsNullOrEmpty(a.MessageId) && !string.IsNullOrEmpty(b.MessageId))
            return a.MessageId == b.MessageId;
        return a.Timestamp == b.Timestamp && a.Sender == b.Sender
            && a.Text == b.Text && a.Incoming == b.Incoming;
    }
}

// Manages reading/writing the encrypted history file.
// Inner JSON structure: { "<conversation id>": [MessageEntry, ...] }
//
// Keyed by conversation id — the peer's identity key (see PeerId). It used to be
// the peer's LAN address, which DHCP recycles between machines, so a thread could
// be filed under a name later given to somebody else. The file shape is
// unchanged; only what the names mean is, and history written under addresses
// is re-filed once, at load. Max 200 entries per peer.
public sealed class HistoryStore
{
    // The path is explicit rather than inherited from ConfigStore's own guard:
    // this file is the one that must never be the real one. See TestIsolation.
    public static HistoryStore Shared { get; } = new(
        new SafeFile(TestIsolation.IsActive
            ? TestIsolation.ScratchPath("history.enc")
            : ConfigStore.Shared.HistoryFilePath),
        KeyManager.Shared,
        () => ConfigStore.Shared.Config.Contacts
            .Select(c => new PeerId.Contact(c.PublicKeyB64, c.LastIP)).ToList());

    public const int MaxEntriesPerPeer = 200;

    private readonly SemaphoreSlim _lock = new(1, 1);
    private Dictionary<string, List<MessageEntry>> _history = [];

    // Snapshot of loaded history (shallow copy — do not mutate keys).
    public IReadOnlyDictionary<string, List<MessageEntry>> History => _history;

    private readonly SafeFile _file;
    private readonly KeyManager _keys;
    private readonly Func<List<PeerId.Contact>> _contacts;

    /// <summary>
    /// Why the history could not be opened, or null. While it is set nothing is
    /// saved, because the empty history in memory is not the user's.
    /// </summary>
    public string? LoadFailure { get; private set; }

    public HistoryStore(SafeFile file, KeyManager keys, Func<List<PeerId.Contact>> contacts)
    {
        _file = file;
        _keys = keys;
        _contacts = contacts;
        Load();
    }

    // MARK: - Load

    /// <summary>Safe to call again after a failure.</summary>
    public void Load()
    {
        // Without the right key every history file looks damaged.
        LoadFailure = _keys.Failure;
        if (LoadFailure is not null) return;

        var outcome = _file.Load(data => Decode(data, _keys.PrivateKey));
        if (outcome.Value is not null) Adopt(outcome.Value);
        switch (outcome.Result)
        {
            case SafeFile.Result.Partial:
                Save();
                StartupNotices.Add("Some messages in your history could not be read and were left out. " +
                    $"The original file was kept as {outcome.Kept}.");
                break;
            case SafeFile.Result.Restored:
                StartupNotices.Add("Your message history file was missing or damaged, so the last good copy was restored. " +
                    "The most recent messages may be missing." +
                    (outcome.Kept is null ? "" : $" The damaged file was kept as {outcome.Kept}."));
                break;
            case SafeFile.Result.Lost:
                StartupNotices.Add("Your message history could not be opened: the file is damaged, or it belongs to a " +
                    $"different identity key. LAN Messenger started a new history and kept the old file as {outcome.Kept}.");
                break;
            case SafeFile.Result.Blocked:
                LoadFailure = outcome.Reason ?? "unknown error";
                break;
        }
    }

    /// <summary>
    /// Decrypts a history file. An entry that does not decode is left out alone:
    /// decoding the whole file in one go made one bad entry cost every message.
    /// </summary>
    private static SafeFile.Decoded<Dictionary<string, List<MessageEntry>>> Decode(byte[] data, Key key)
    {
        var plaintext = HistoryCrypto.DecryptHistory(SafeFile.Text(data), key);
        try
        {
            var all = JsonSerializer.Deserialize<Dictionary<string, List<MessageEntry>>>(plaintext);
            if (all is not null && all.Values.All(list => list is not null && list.All(IsUsable)))
                return new(all, Complete: true);
        }
        catch (JsonException) { }

        using var doc = JsonDocument.Parse(plaintext);
        var history = new Dictionary<string, List<MessageEntry>>();
        var dropped = 0;
        foreach (var bucket in doc.RootElement.EnumerateObject())
        {
            if (bucket.Value.ValueKind != JsonValueKind.Array) { dropped++; continue; }
            var list = history[bucket.Name] = [];
            foreach (var item in bucket.Value.EnumerateArray())
            {
                MessageEntry? entry = null;
                try { entry = item.Deserialize<MessageEntry>(); } catch (JsonException) { }
                if (IsUsable(entry)) list.Add(entry!);
                else dropped++;
            }
        }
        LanLogger.Warn("History", $"{dropped} unreadable item(s) left out");
        return new(history, Complete: false);
    }

    // An explicit null is not an error to the serializer, only to whatever
    // reads the text later.
    private static bool IsUsable(MessageEntry? entry) =>
        entry is { Sender: not null, Text: not null, Status: not null };

    /// <summary>Takes over a freshly decoded history.</summary>
    private void Adopt(Dictionary<string, List<MessageEntry>> raw)
    {
        var capped = raw.ToDictionary(kv => kv.Key, kv => kv.Value.TakeLast(MaxEntriesPerPeer).ToList());

        // Re-file anything still named by address. Idempotent: a key is
        // already an id, so a history that has been migrated passes through
        // untouched and nothing is written.
        var (rekeyed, moved) = PeerId.Rekey(capped, _contacts(), MaxEntriesPerPeer);
        _history = rekeyed;
        if (moved.Count > 0)
        {
            var unattributed = moved.Values.Count(PeerId.IsLegacy);
            LanLogger.Info("History",
                $"re-filed {moved.Count} conversation(s) from address to identity key"
                + (unattributed > 0 ? $" ({unattributed} kept under their address: no single contact owned it)" : ""));
            Save();
        }
    }

    /// <summary>
    /// Adds the Python app's history, encrypted under the current key, to this
    /// one. False when there is a file and it could not be read. Caller persists.
    /// </summary>
    public bool ImportPythonHistory(string path)
    {
        if (!File.Exists(path)) return true;
        try
        {
            var old = Decode(File.ReadAllBytes(path), _keys.PrivateKey).Value;
            var (rekeyed, _) = PeerId.Rekey(old, _contacts(), MaxEntriesPerPeer);
            foreach (var (peer, entries) in rekeyed)
                _history[peer] = PeerId.Merge([Entries(peer), entries], MaxEntriesPerPeer);
            LanLogger.Info("History", $"imported {rekeyed.Count} conversation(s) from the Python app");
            return true;
        }
        catch (Exception ex)
        {
            LanLogger.Error("History", $"the Python app's history could not be read: {ex.Message}");
            return false;
        }
    }

    // MARK: - Save

    // Latest un-flushed snapshot, exchanged atomically. The snapshot is taken
    // on the CALLING thread (the same thread that mutates _history), then
    // encrypted and written in the background. The previous implementation
    // serialized the live lists on a background thread — any message appended
    // mid-serialization threw "Collection was modified", the catch swallowed
    // it, and the save was silently lost.
    private byte[]? _dirtySnapshot;

    public Task SaveAsync()
    {
        Save();
        return FlushAsync();
    }

    // Snapshot on the caller's thread, flush in the background. Concurrent
    // Save() bursts (a receipt storm) coalesce: each flush writes only the
    // newest snapshot and earlier ones are skipped.
    public void Save()
    {
        if (LoadFailure is not null)
        {
            LanLogger.Error("Storage", "history.enc not saved: it was never loaded");
            return;
        }
        byte[] snapshot;
        try
        {
            var trimmed = _history.ToDictionary(
                kv => kv.Key,
                kv => kv.Value.TakeLast(MaxEntriesPerPeer).ToList()
            );
            snapshot = JsonSerializer.SerializeToUtf8Bytes(trimmed);
        }
        catch (Exception ex)
        {
            LanLogger.Error("Storage", $"history.enc could not be encoded: {ex.GetType().Name}: {ex.Message}");
            return;
        }
        Interlocked.Exchange(ref _dirtySnapshot, snapshot);
        Task.Run(FlushAsync);
    }

    private async Task<bool> FlushAsync()
    {
        await _lock.WaitAsync().ConfigureAwait(false);
        try
        {
            var snapshot = Interlocked.Exchange(ref _dirtySnapshot, null);
            if (snapshot is null) return true;   // a newer flush already wrote it
            try
            {
                var fileJson = HistoryCrypto.EncryptHistory(snapshot, _keys.PrivateKey);
                if (_file.Write(Encoding.UTF8.GetBytes(fileJson))) return true;   // SafeFile logged why not
            }
            catch (Exception ex)
            {
                LanLogger.Error("Storage", $"history.enc could not be encrypted: {ex.Message}");
            }
            // Put it back, unless something newer is waiting, so that the next
            // save or Flush tries again.
            Interlocked.CompareExchange(ref _dirtySnapshot, snapshot, null);
            return false;
        }
        finally { _lock.Release(); }
    }

    /// <summary>
    /// Writes what has not reached the disk yet, waiting at most
    /// <paramref name="timeout"/>. Saves finish in the background, so without
    /// this, quitting right after a message arrived could end the process before
    /// it was written. False when it ran out of time or the write failed.
    /// </summary>
    public bool Flush(TimeSpan timeout)
    {
        var flush = Task.Run(FlushAsync);
        if (flush.Wait(timeout)) return flush.Result;
        LanLogger.Error("Storage", $"history.enc was not written within {timeout.TotalSeconds}s");
        return false;
    }

    // MARK: - Mutations (call from UI thread)

    // Every `peer` below is a conversation id (PeerId) — the peer's identity key.

    public void Append(MessageEntry entry, string peer)
    {
        if (!_history.TryGetValue(peer, out var list))
            list = _history[peer] = [];
        list.Add(entry);
        if (list.Count <= MaxEntriesPerPeer) return;
        RememberDelivered(list.SkipLast(MaxEntriesPerPeer), peer);
        _history[peer] = list.TakeLast(MaxEntriesPerPeer).ToList();
    }

    /// Entries about to leave history: a copy that arrives later must still be
    /// recognised as one we have had. See DeliveredLedger.
    private static void RememberDelivered(IEnumerable<MessageEntry> entries, string peer) =>
        DeliveredLedger.Shared.Record(
            entries.Where(e => e.Incoming && !string.IsNullOrEmpty(e.MessageId)).Select(e => e.MessageId!), peer);

    /// Completes once every save requested so far has been tried, with whether
    /// everything is on the disk.
    public Task<bool> WhenSavedAsync() => FlushAsync();

    /// <summary>
    /// Puts right what an earlier run left as "Sending" when it stopped. A
    /// message still queued is just that. One that is not was never saved for a
    /// retry (versions before the outbox kept it first), so nothing will ever
    /// send it, and saying "Sending" for good hides that. Attachments have a
    /// queue of their own.
    /// </summary>
    public void SettleInterruptedSends(ISet<string> queued)
    {
        var changed = false;
        foreach (var e in _history.Values.SelectMany(list => list))
        {
            if (e.Incoming || e.Status != MessageStatus.Sending
                || e.Text.StartsWith("__FILE__:", StringComparison.Ordinal)) continue;
            e.Status = e.MessageId is { } id && queued.Contains(id) ? MessageStatus.Queued : MessageStatus.Failed;
            changed = true;
        }
        if (changed) Save();
    }

    // MARK: - Read receipts still to be sent

    public void MarkReadReceiptsOwed(IEnumerable<string> messageIds, string peer)
    {
        var ids = messageIds.ToHashSet();
        foreach (var e in Entries(peer).Where(e => e.Incoming && e.MessageId is not null && ids.Contains(e.MessageId)))
            e.ReadReceiptOwed = true;
    }

    /// Oldest first. Bounded by the history cap.
    public string? FirstOwedReadReceipt(string peer) =>
        Entries(peer).FirstOrDefault(e => e.ReadReceiptOwed && !string.IsNullOrEmpty(e.MessageId))?.MessageId;

    public void ClearOwedReadReceipt(string messageId, string peer)
    {
        foreach (var e in Entries(peer).Where(e => e.MessageId == messageId)) e.ReadReceiptOwed = false;
    }

    /// <summary>
    /// Moves everything filed under <paramref name="source"/> into
    /// <paramref name="target"/>, merged as <see cref="PeerId.Merge"/> does.
    /// Returns false when there was nothing to move. Caller persists.
    /// </summary>
    public bool Merge(string source, string target)
    {
        if (source == target || !_history.Remove(source, out var moving)) return false;
        var existing = _history.TryGetValue(target, out var cur) ? cur : [];
        _history[target] = PeerId.Merge([existing, moving], MaxEntriesPerPeer);
        return true;
    }

    public void MarkReadReceiptSent(string messageId, string peer)
    {
        if (!_history.TryGetValue(peer, out var list)) return;
        foreach (var e in list.Where(e => e.MessageId == messageId))
            e.ReadReceiptSent = true;
    }

    // Marks every incoming entry as read regardless of whether it has a MessageId.
    // File-transfer entries (MessageId == null) are not handled by MarkReadReceiptSent
    // and would otherwise remain unread after an app restart.
    public void MarkAllIncomingRead(string peer)
    {
        if (!_history.TryGetValue(peer, out var list)) return;
        foreach (var e in list.Where(e => e.Incoming && !e.ReadReceiptSent))
            e.ReadReceiptSent = true;
    }

    // Marks a message entry as having transited the cloud relay. Called once
    // the Worker has *confirmed* an outgoing message was stored (see
    // MessagingService.ShowOnRelay). Scans every bucket rather than
    // taking a conversation id — an outgoing message's bucket is known at send
    // time, but retries of a failed store (fired from the relay-outbox retry
    // loop, which only knows the messageId) need to find it without
    // re-resolving the conversation from state that may have changed since.
    //
    // `stored` is false once that copy has expired unconfirmed: the message is
    // simply queued again, and must not go on saying "via relay".
    public void MarkRelayDelivery(string messageId, bool stored = true)
    {
        foreach (var list in _history.Values)
        {
            var entry = list.FirstOrDefault(e => e.MessageId == messageId);
            if (entry is null) continue;
            entry.DeliveryPath = stored ? "relay" : null;
            return;
        }
    }

    // Scans every bucket, not just one conversation. The same message may have
    // arrived over the LAN already, and history written before conversations
    // were filed by key can hold it under an address-named bucket this key's
    // thread never reads. A per-conversation check misses that; this doesn't.
    public bool ContainsMessageId(string messageId) =>
        _history.Values.Any(list => list.Any(e => e.MessageId == messageId));

    // Rank-aware status update — never downgrades a delivered/read message back
    // to "Sent". Without this guard, the late "Sent" dispatch from the sender's
    // TCP-write completion would frequently overwrite the "Delivered" status
    // set by the receiver's sent_receipt, leaving the user with a single
    // check mark forever on cross-platform exchanges.
    //
    // Returns true if the status was actually applied (so callers know whether
    // to fire OnStatusUpdate and persist to disk).
    public bool UpdateStatus(string status, string messageId, string peer)
    {
        if (!_history.TryGetValue(peer, out var list)) return false;
        var applied = false;
        foreach (var e in list.Where(e => e.MessageId == messageId))
        {
            if (!MessageStatus.ShouldApply(status, e.Status)) continue;
            e.Status = status;
            applied = true;
        }
        return applied;
    }

    public List<MessageEntry> Entries(string peer) =>
        _history.TryGetValue(peer, out var list) ? list : [];

    // Marks a message as deleted: clears its text and reply preview fields and
    // sets Deleted = true, leaving a "this message was deleted" placeholder.
    // Caller is responsible for persisting via Save().
    /// <summary>
    /// <paramref name="requireIncoming"/> is the same security gate ApplyEdit
    /// uses, and for the same reason: a peer knows the message_id of everything
    /// we sent them, so an inbound delete naming one of OUR outgoing messages
    /// must be refused rather than allowed to blank what we said. Inbound
    /// notices pass true; our own "delete for everyone" passes false.
    /// </summary>
    public bool MarkDeleted(string messageId, string peer, bool requireIncoming)
    {
        if (!_history.TryGetValue(peer, out var list)) return false;
        var changed = false;
        foreach (var e in list.Where(e => e.MessageId == messageId && e.Incoming == requireIncoming))
        {
            changed            = true;
            e.Deleted          = true;
            e.Text             = "";
            e.ReplyToMessageId = null;
            e.ReplyToPreview   = null;
            e.ReplyToSender    = null;
        }
        return changed;
    }

    /// <summary>
    /// Replaces the text of the entry identified by <paramref name="messageId"/>,
    /// marking it edited. Returns true when an entry was actually changed.
    /// Caller is responsible for persisting via Save().
    ///
    /// <paramref name="requireIncoming"/> is the security gate, and it is not
    /// optional: a peer knows the message_id of every message we ever sent
    /// them, so an inbound edit_message naming one of OUR outgoing messages
    /// must be refused rather than allowed to rewrite what we said. Inbound
    /// edits pass true; our own edits of our own messages pass false.
    ///
    /// Attachments and already-deleted messages are never editable — a
    /// "__FILE__:" text is a local path, not a body the peer can replace.
    ///
    /// Edits can arrive out of order: one waits in the relay mailbox while a
    /// later one is written over the LAN. Only a newer edit replaces an older.
    /// </summary>
    public bool ApplyEdit(string messageId, string peer, string newText, double editedAt, bool requireIncoming)
    {
        if (!_history.TryGetValue(peer, out var list)) return false;
        // Nor may an edit turn a message into one of those records.
        newText = MessageBody.Plain(newText);
        var changed = false;
        foreach (var e in list.Where(e => e.MessageId == messageId))
        {
            if (e.Incoming != requireIncoming) continue;
            if (e.Deleted) continue;
            if (e.Text.StartsWith("__FILE__:", StringComparison.Ordinal)) continue;
            if (!double.IsFinite(editedAt) || editedAt <= (e.EditedAt ?? double.NegativeInfinity)) continue;
            e.Text     = newText;
            e.Edited   = true;
            e.EditedAt = editedAt;
            changed = true;
        }
        return changed;
    }

    // Removes the first entry matching `matching` (local-only "delete for me").
    // Caller is responsible for persisting via Save().
    public void RemoveEntry(MessageEntry matching, string peer)
    {
        if (!_history.TryGetValue(peer, out var list)) return;
        var idx = list.FindIndex(e => MessageEntry.SameEntry(e, matching));
        if (idx < 0) return;
        RememberDelivered([list[idx]], peer);
        list.RemoveAt(idx);
    }

    // Drops all messages for a conversation. Caller is responsible for persisting via Save().
    public void Delete(string peer)
    {
        if (_history.Remove(peer, out var removed)) RememberDelivered(removed, peer);
    }
}
