using LanMessenger.Core.Crypto;
using LanMessenger.Core.Networking;
using LanMessenger.Core.Networking.Media;
using LanMessenger.Core.Persistence;
using LanMessenger.Core.Protocol;
using Microsoft.UI.Dispatching;
using System.Text;

namespace LanMessenger.Core.Services;

// Handles sending and receiving text messages, receipts, and typing indicators.
// All OnXxx callbacks fire on the UI thread (via the stored DispatcherQueue).
public sealed class MessagingService
{
    public static MessagingService Shared { get; } = new();

    public NetworkCoordinator? Coordinator { get; set; }
    private Action<Action>? _dispatch;

    // UI callbacks. Every one names the conversation by its id (PeerId) — the
    // peer's identity key — never by the address a packet happened to arrive
    // from. DHCP hands the same addresses to different machines, so an address
    // is not a person.
    public Action<string, MessageEntry>?      OnMessageReceived { get; set; }  // peer, entry
    public Action<string, string, string>?    OnStatusUpdate    { get; set; }  // peer, messageId, status
    public Action<string, string, bool>?      OnTypingUpdate    { get; set; }  // peer, senderName, active
    public Action<string, string>?            OnMessageDeleted  { get; set; }  // peer, messageId
    // peer, messageId, newText, editedAt
    public Action<string, string, string, double>? OnMessageEdited { get; set; }

    /// <summary>
    /// Whether <c>ip</c> is an address the device holding <c>key</c> has been
    /// seen at. The gate for packets that only <i>claim</i> a sender — typing,
    /// receipts and delete_message are not encrypted, so their
    /// sender_public_key_b64 is whatever the sender typed. Encrypted packets
    /// prove the key by decrypting and do not need this. Filed by source
    /// address, those packets at least needed a completed TCP connection from
    /// that address; filed by a bare claimed key they would need nothing at
    /// all, since public keys are public. Binding the claim to an address that
    /// key is known at keeps them exactly as hard to forge as before.
    /// Unset means "accept", so the service stays usable without an AppModel.
    /// </summary>
    public Func<string, string, bool>?        IsBoundAddress    { get; set; }  // key, ip

    /// <summary>
    /// A message decrypted under <c>key</c> arrived from <c>ip</c> — the device
    /// holding that key is there now. How a peer whose discovery beacons never
    /// reach us still gets its replies: the address is learned from traffic that
    /// proved who sent it, never from a claim. Fresh messages only; a duplicate
    /// may be a replay.
    /// </summary>
    public Action<string, string, string>?    OnPeerAddressProven { get; set; } // key, ip, senderName
    // Fired once the cloud relay Worker confirms an outgoing message was
    // actually stored — not when the upload is merely attempted — and with
    // false when that copy has expired. Lets the UI show the "via relay" badge
    // promptly instead of only after the recipient later retrieves the message
    // (which is what a full history reload previously depended on).
    public Action<string, bool>?              OnDeliveryPathUpdate { get; set; } // messageId, onRelay
    // Fired whenever a direct outbound TCP send to a peer's live address
    // actually lands — a completed handshake + write is at least as strong
    // proof of reachability as an inbound discovery beacon, so a peer we are
    // talking to stays online between its own beacons. Names the key the send
    // was addressed to, never "whoever is at this IP".
    public Action<string, string>?            OnPeerReachable      { get; set; } // peer key, ip

    /// <summary>How a peer can be reached at this moment.</summary>
    /// <param name="Address">Its live LAN address, or "" when it is not on the LAN.</param>
    /// <param name="RelayIdHash">Its relay mailbox, when known.</param>
    public readonly record struct PeerRoute(string Address, string? RelayIdHash);

    /// Asked, by peer key, at every attempt and never remembered: an address
    /// belongs to a device only for as long as DHCP says so.
    public Func<string, PeerRoute> Route { get; set; } = _ => new PeerRoute("", null);

    /// <summary>
    /// Writes one frame to an address and says whether it got there.
    /// <paramref name="frame"/> is asked for once the connection is open and not
    /// before: connecting can take five seconds, and a message edited or deleted
    /// meanwhile must not go out as it was. Null means do not send it at all.
    /// </summary>
    public delegate Task<bool> FrameTransport(string ip, Func<Task<byte[]?>> frame, string description);

    // Replaced by tests.
    public FrameTransport Transport { get; set; } = (ip, frame, what) => FireTcpAsync(ip, TcpPort, frame, what);
    public IRelayMailbox Relay { get; set; } = RelayClient.Shared;
    /// A sender repeats typing=true at least every 6 s while somebody types.
    public TimeSpan TypingExpiry { get; set; } = TimeSpan.FromSeconds(10);

    private const int TcpPort = 54232;
    private readonly Dictionary<string, DateTime> _typingSentAt    = [];
    private readonly Dictionary<string, bool>     _lastTypingState = [];
    private readonly Dictionary<string, CancellationTokenSource> _typingExpiries = [];

    // The outbox: PendingMessages, PendingControls and owed read receipts (UI
    // thread only). One connection at a time per peer, in order. DeliverPending
    // is invoked on every discovery heartbeat (~1.5 s), so a peer whose last
    // attempt failed is left alone for PendingRetryInterval.
    private readonly HashSet<string>              _lanBusy    = [];
    private readonly Dictionary<string, DateTime> _lanRetryAt = [];
    private static readonly TimeSpan PendingRetryInterval = TimeSpan.FromSeconds(10);

    // Relay uploads, one at a time overall: the Worker before the current one
    // lost messages that were posted to a mailbox at the same moment.
    private bool _relayPumping;
    private readonly Dictionary<string, DateTime> _relayRetryAt  = [];
    private readonly Dictionary<string, int>      _relayFailures = [];
    private string? _relayRetryEndpoint;
    private readonly SemaphoreSlim _relayAckTurn = new(1, 1);

    /// How long the Worker keeps a record.
    public static readonly TimeSpan RelayCopyLifetime = TimeSpan.FromSeconds(RelayClient.TtlSeconds);
    /// How long an unconfirmed message goes on being re-posted, once per
    /// expired copy. It stays queued for the LAN after that.
    public static readonly TimeSpan RelayRepostWindow = TimeSpan.FromDays(30);
    /// Edits and deletes waiting for peers who may never come back.
    public const int MaxPendingControls = 500;

    private MessagingService() { }

    public void SetDispatcherQueue(DispatcherQueue dq) => _dispatch = action => dq.TryEnqueue(() => action());

    /// For tests, which have no DispatcherQueue.
    public void SetDispatcher(Action<Action>? dispatch) => _dispatch = dispatch;

    private static double Now => DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0;
    private static string Short(string key) => key[..Math.Min(8, key.Length)];

    // MARK: - Receive

    public void HandlePacket(ValidatedPacket packet)
    {
        switch (packet)
        {
            case ValidatedText   t: HandleText(t.Packet,    t.SenderIP); break;
            case ValidatedTyping t: HandleTyping(t.Packet,  t.SenderIP); break;
            case ValidatedReceipt r: HandleReceipt(r.Packet, r.SenderIP); break;
            case ValidatedDelete d: HandleDeleteMessage(d.Packet, d.SenderIP); break;
            case ValidatedEdit   e: HandleEditMessage(e.Packet,   e.SenderIP); break;
        }
    }

    // MARK: - Send text

    /// <summary>
    /// Sends to the device with identity key <paramref name="peer"/>, filed under
    /// that key — the same key it is encrypted to.
    ///
    /// Saves the message as pending, then sends it. In that order: it used to be
    /// queued only after its first attempt had failed, so quitting while it said
    /// "Sending" lost it for good.
    /// </summary>
    public void SendText(string text, string peer, MessageEntry? replyTo = null)
    {
        // Typed text can start with a marker too, and history cannot tell.
        text = MessageBody.Plain(text);
        var messageId = RelayControlEnvelope.NewRecordId();
        var timestamp = Now;

        // Nothing can ever be encrypted to an unusable key, so nothing is queued.
        var usableKey = true;
        try { SessionCrypto.EncryptForPeer(KeyManager.Shared.PrivateKey, peer, [], []); }
        catch (Exception ex)
        {
            LanLogger.Error("Send", $"encrypt failed msgId={messageId} peer={Short(peer)}", ex);
            usableKey = false;
        }

        var entry = new MessageEntry
        {
            Sender          = ConfigStore.Shared.Config.Username,
            Text            = text,
            Incoming        = false,
            Timestamp       = timestamp,
            MessageId       = messageId,
            Status          = usableKey ? MessageStatus.Sending : MessageStatus.Failed,
            ReadReceiptSent = false,
            ReplyToMessageId = replyTo?.MessageId,
            ReplyToPreview   = replyTo is null ? null : ReplyPreviewText(replyTo),
            ReplyToSender    = replyTo?.Sender,
        };
        if (usableKey)
        {
            var quotes = entry.ReplyToMessageId is not null;
            ConfigStore.Shared.Config.PendingMessages.Add(new PendingMessageConfig
            {
                MessageId        = messageId,
                PeerPublicKeyB64 = peer,
                PeerUsername     = ConfigStore.Shared.Config.Contacts
                    .FirstOrDefault(c => c.PublicKeyB64 == peer)?.Username ?? "Unknown",
                Text             = text,
                Timestamp        = timestamp,
                ReplyToMessageId = entry.ReplyToMessageId,
                ReplyToPreview   = quotes ? entry.ReplyToPreview : null,
                ReplyToSender    = quotes ? entry.ReplyToSender : null,
            });
            ConfigStore.Shared.Save();
        }

        HistoryStore.Shared.Append(entry, peer);
        HistoryStore.Shared.Save();
        Dispatch(() => OnMessageReceived?.Invoke(peer, entry));
        LanLogger.Info("Send", $"text msgId={messageId} peer={Short(peer)} bytes={text.Length}");

        if (usableKey) DeliverPending(peer, immediately: true);
    }

    public static string ReplyPreviewText(MessageEntry entry)
    {
        if (entry.Text.StartsWith(MessageBody.FileMarker, StringComparison.Ordinal))
        {
            var path = entry.Text[MessageBody.FileMarker.Length..];
            return "📎 " + Path.GetFileName(path);
        }
        // Unreachable today, since an audit row offers neither reply nor edit,
        // but this is one of the places that inspects text for a marker.
        if (RemoteAuditRecord.IsAudit(entry.Text)) return RemoteAuditRecord.SummaryOf(entry.Text);
        return entry.Text.Length <= 80 ? entry.Text : entry.Text[..80];
    }

    // MARK: - Send typing

    public void SendTyping(bool active, string peerIP, string peerPublicKeyB64)
    {
        if (string.IsNullOrEmpty(peerIP)) return;
        var peer = peerPublicKeyB64;
        var now = DateTime.UtcNow;
        if (!active && _lastTypingState.TryGetValue(peer, out var last) && !last) return;
        if (active && _lastTypingState.TryGetValue(peer, out var prev) && prev
            && _typingSentAt.TryGetValue(peer, out var sent) && (now - sent).TotalSeconds < 3) return;

        _lastTypingState[peer] = active;
        _typingSentAt[peer]    = now;

        var packet = new Dictionary<string, object?>
        {
            ["type"]                  = "typing",
            ["active"]                = active,
            ["sender"]                = ConfigStore.Shared.Config.Username,
            ["sender_public_key_b64"] = KeyManager.Shared.PublicKeyB64,
            ["port"]                  = TcpPort,
        };
        Send(peerIP, () => FrameCodec.EncodeDict(packet), $"typing active={active}", ok =>
        {
            if (ok) OnPeerReachable?.Invoke(peer, peerIP);
        });
    }

    // MARK: - Send receipt

    public void SendReceipt(string type, string messageId, string peerIP)
    {
        if (string.IsNullOrEmpty(peerIP)) return;
        var packet = new Dictionary<string, object?>
        {
            ["type"]                  = type,
            ["message_id"]            = messageId,
            ["sender"]                = ConfigStore.Shared.Config.Username,
            ["sender_public_key_b64"] = KeyManager.Shared.PublicKeyB64,
            ["port"]                  = TcpPort,
        };
        Send(peerIP, () => FrameCodec.EncodeDict(packet), $"{type} msgId={messageId}", ok =>
        {
            if (!ok) LanLogger.Warn("Receipt", $"failed to send {type} msgId={messageId} peer={peerIP}");
        });
    }

    /// <summary>
    /// Tells the peer we have read these messages: now if they are on the LAN,
    /// otherwise when they next are. The receipt used to count as sent either
    /// way, so a message read while its sender was away stayed "Delivered".
    /// </summary>
    public void SendReadReceipts(IReadOnlyCollection<string> messageIds, string peer)
    {
        if (messageIds.Count == 0 || !PeerId.IsKey(peer)) return;
        HistoryStore.Shared.MarkReadReceiptsOwed(messageIds, peer);
        HistoryStore.Shared.Save();
        DeliverPending(peer, immediately: true);
    }

    // MARK: - Edit and delete our own messages

    /// "Delete for everyone". The caller has already blanked it locally.
    public void SendDeleteMessage(string messageId, string peer)
    {
        // Drop the queued copy too — delivering a message the sender has since
        // deleted would be worse than not delivering it at all.
        ConfigStore.Shared.Config.PendingMessages.RemoveAll(m => m.MessageId == messageId);
        QueueControl(RelayControlOp.Delete, messageId, null, Now, peer);
    }

    /// <summary>
    /// Sends replacement text for a message we already sent. The caller has
    /// already applied the edit locally.
    ///
    /// An original still waiting in the queue is rewritten, so the superseded
    /// text is not what gets delivered. The edit is sent as well: a relay copy or
    /// an attempt whose answer was lost may have carried the old text.
    /// </summary>
    public void SendEditMessage(string messageId, string newText, string peer, double editedAt)
    {
        var queued = ConfigStore.Shared.Config.PendingMessages.FirstOrDefault(m => m.MessageId == messageId);
        if (queued is not null) queued.Text = newText;
        QueueControl(RelayControlOp.Edit, messageId, newText, editedAt, peer);
    }

    private void QueueControl(RelayControlOp op, string target, string? text, double at, string peer)
    {
        // Only the last change matters: a newer edit replaces a waiting one, and
        // a delete replaces them all.
        var controls = ConfigStore.Shared.Config.PendingControls;
        controls.RemoveAll(c => c.Target == target && c.PeerPublicKeyB64 == peer);
        controls.Add(new PendingControlConfig
        {
            RecordId = RelayControlEnvelope.NewRecordId(), PeerPublicKeyB64 = peer,
            Op = op == RelayControlOp.Edit ? "edit" : "delete", Target = target, Text = text, At = at,
        });
        if (controls.Count > MaxPendingControls) controls.RemoveRange(0, controls.Count - MaxPendingControls);
        ConfigStore.Shared.Save();
        DeliverPending(peer, immediately: true);
    }

    // MARK: - Outbox: LAN

    private enum OutboxKind { Message, Control, ReadReceipt }

    /// Id is the message_id, or for a control its record_id.
    private readonly record struct OutboxItem(OutboxKind Kind, string Id);

    /// Call once at launch, before history is shown.
    public void ResumeOutbox()
    {
        // Clients before this one kept a relayed message queued even after its
        // receipt had arrived.
        var pending = ConfigStore.Shared.Config.PendingMessages;
        var confirmed = pending.RemoveAll(m =>
            MessageStatus.Rank(HistoryStore.Shared.Entries(m.PeerPublicKeyB64)
                .FirstOrDefault(e => e.MessageId == m.MessageId)?.Status) >= MessageStatus.Rank(MessageStatus.Delivered));
        if (confirmed > 0) ConfigStore.Shared.Save();
        HistoryStore.Shared.SettleInterruptedSends(pending.Select(m => m.MessageId).ToHashSet());
    }

    /// <summary>
    /// Sends a peer everything it is owed, oldest first and one at a time, so
    /// that messages arrive in the order they were written and a change never
    /// overtakes the message it changes. Safe to call at any time.
    /// </summary>
    public void DeliverPending(string peer, bool immediately = false)
    {
        if (_lanBusy.Contains(peer)) return;   // the running one gets to it
        if (!immediately && _lanRetryAt.TryGetValue(peer, out var retryAt) && DateTime.UtcNow < retryAt) return;
        SendNext(peer);
    }

    private static OutboxItem? NextOutboxItem(string peer)
    {
        var config = ConfigStore.Shared.Config;
        if (config.PendingMessages.FirstOrDefault(m => m.PeerPublicKeyB64 == peer) is { } msg)
            return new OutboxItem(OutboxKind.Message, msg.MessageId);
        if (config.PendingControls.FirstOrDefault(c => c.PeerPublicKeyB64 == peer) is { } control)
            return new OutboxItem(OutboxKind.Control, control.RecordId);
        return HistoryStore.Shared.FirstOwedReadReceipt(peer) is { } id
            ? new OutboxItem(OutboxKind.ReadReceipt, id) : null;
    }

    private void SendNext(string peer)
    {
        if (NextOutboxItem(peer) is not { } item)
        {
            _lanBusy.Remove(peer);
            return;
        }
        // No live address means the peer is not on the LAN right now. Leave it
        // queued and use the relay rather than dialling an address remembered
        // from earlier: that address may belong to somebody else by now.
        var address = Route(peer).Address;
        if (address.Length == 0)
        {
            _lanBusy.Remove(peer);
            ShowQueued(peer);
            PumpRelay();
            return;
        }
        _lanBusy.Add(peer);
        Send(address, () => FrameFor(item, peer), $"{item.Kind} {item.Id}", ok => Finished(item, peer, address, ok));
    }

    private void Finished(OutboxItem item, string peer, string address, bool success)
    {
        if (success)
        {
            _lanRetryAt.Remove(peer);
            Settle(item, peer);
            OnPeerReachable?.Invoke(peer, address);
        }
        else if (IsStillQueued(item))
        {
            LanLogger.Info("Send", $"TCP failed {item.Kind} {item.Id} peer={address} — keeping it queued");
            _lanBusy.Remove(peer);
            _lanRetryAt[peer] = DateTime.UtcNow + PendingRetryInterval;
            ShowQueued(peer);
            return;
        }
        // Delivered, or withdrawn while we were connecting. Carry on.
        SendNext(peer);
    }

    private static bool IsStillQueued(OutboxItem item) => item.Kind switch
    {
        OutboxKind.Message => ConfigStore.Shared.Config.PendingMessages.Any(m => m.MessageId == item.Id),
        OutboxKind.Control => ConfigStore.Shared.Config.PendingControls.Any(c => c.RecordId == item.Id),
        _                  => true,
    };

    private void Settle(OutboxItem item, string peer)
    {
        LanLogger.Info("Send", $"TCP delivered {item.Kind} {item.Id} peer={Short(peer)}");
        switch (item.Kind)
        {
            case OutboxKind.Message:
                DropPending(item.Id, peer);
                // Rank-aware: if a "Delivered" receipt got here first, the
                // message correctly stays at two ticks.
                ApplyStatus(MessageStatus.Sent, item.Id, peer);
                break;
            case OutboxKind.Control:
                ConfigStore.Shared.Config.PendingControls.RemoveAll(c => c.RecordId == item.Id);
                ConfigStore.Shared.Save();
                break;
            case OutboxKind.ReadReceipt:
                HistoryStore.Shared.ClearOwedReadReceipt(item.Id, peer);
                // Opening a long thread sends many of these; save after the
                // last. Losing the record of one only sends it again.
                if (HistoryStore.Shared.FirstOwedReadReceipt(peer) is null) HistoryStore.Shared.Save();
                break;
        }
    }

    private static void DropPending(string messageId, string peer)
    {
        var removed = ConfigStore.Shared.Config.PendingMessages
            .RemoveAll(m => m.MessageId == messageId && m.PeerPublicKeyB64 == peer);
        if (removed > 0) ConfigStore.Shared.Save();
    }

    /// Texts only: an attachment is sent, and its bubble kept, by
    /// FileTransferService, and may be under way while a text fails.
    private void ShowQueued(string peer)
    {
        var sending = HistoryStore.Shared.Entries(peer)
            .Where(e => !e.Incoming && e.Status == MessageStatus.Sending
                        && !e.Text.StartsWith(MessageBody.FileMarker, StringComparison.Ordinal))
            .Select(e => e.MessageId).OfType<string>().ToList();
        foreach (var id in sending) ApplyStatus(MessageStatus.Queued, id, peer);
    }

    /// The packet as it should go out right now, or null if it no longer should.
    private static byte[]? FrameFor(OutboxItem item, string peer)
    {
        var packet = new Dictionary<string, object?>
        {
            ["sender"]                = ConfigStore.Shared.Config.Username,
            ["sender_public_key_b64"] = KeyManager.Shared.PublicKeyB64,
            ["port"]                  = TcpPort,
        };
        // AAD is the message_id; for an edit, the ORIGINAL message's.
        void Encrypt(string text, string messageId)
        {
            var (nonceB64, ctB64) = SessionCrypto.EncryptForPeer(
                KeyManager.Shared.PrivateKey, peer, Encoding.UTF8.GetBytes(text), Encoding.UTF8.GetBytes(messageId));
            packet["message_id"] = messageId;
            packet["nonce"]      = nonceB64;
            packet["ciphertext"] = ctB64;
        }

        switch (item.Kind)
        {
            case OutboxKind.Message:
                var msg = ConfigStore.Shared.Config.PendingMessages.FirstOrDefault(m => m.MessageId == item.Id);
                if (msg is null) return null;
                Encrypt(msg.Text, msg.MessageId);
                packet["type"]      = "text";
                packet["timestamp"] = msg.Timestamp;
                if (msg.ReplyToMessageId is { } replyId)
                {
                    packet["reply_to_message_id"] = replyId;
                    if (msg.ReplyToPreview is not null) packet["reply_to_preview"] = msg.ReplyToPreview;
                    if (msg.ReplyToSender  is not null) packet["reply_to_sender"]  = msg.ReplyToSender;
                }
                break;

            case OutboxKind.Control:
                var control = ConfigStore.Shared.Config.PendingControls.FirstOrDefault(c => c.RecordId == item.Id);
                if (control is null) return null;
                if (control.Op == "edit")
                {
                    Encrypt(control.Text ?? "", control.Target);
                    packet["type"]      = "edit_message";
                    packet["timestamp"] = control.At;
                }
                else
                {
                    // Unencrypted — same shape as a receipt.
                    packet["type"]       = "delete_message";
                    packet["message_id"] = control.Target;
                }
                break;

            case OutboxKind.ReadReceipt:
                packet["type"]       = "read_receipt";
                packet["message_id"] = item.Id;
                break;
        }
        return FrameCodec.EncodeDict(packet);
    }

    // MARK: - Outbox: cloud relay

    /// <summary>
    /// Uploads whatever is waiting for peers who are not reachable on the LAN.
    /// Called when something is queued and on every relay poll, so an upload that
    /// failed — network blip, Worker cold start, a full mailbox — gets another
    /// chance. A stored message stays queued: "via relay" means it is waiting
    /// there, and only a receipt or a LAN write ends that.
    ///
    /// Each upload is encrypted afresh, since the queue only keeps plaintext.
    /// </summary>
    public void PumpRelay()
    {
        var current = Relay.Endpoint;
        ExpireRelayCopies(current);
        if (current is not { } endpoint) return;
        if (endpoint != _relayRetryEndpoint)
        {
            _relayRetryEndpoint = endpoint;
            _relayRetryAt.Clear();
            _relayFailures.Clear();
        }
        UploadNext(endpoint);
    }

    private void UploadNext(string endpoint)
    {
        if (_relayPumping || NextRelayUpload(endpoint) is not { } upload) return;
        _relayPumping = true;
        LanLogger.Info("Relay", $"store {upload.MessageId} — uploading to cloud relay mailbox");
        Task.Run(async () =>
        {
            RelayStoreOutcome outcome;
            try { outcome = await Relay.StoreAsync(upload).ConfigureAwait(false); }
            catch (Exception ex)
            {
                // Whatever happens, the turn has to be given back below.
                LanLogger.Error("Relay", $"store {upload.MessageId} threw", ex);
                outcome = new(RelayStoreResult.Unavailable);
            }
            Dispatch(() =>
            {
                _relayPumping = false;
                RelayAnswered(outcome, upload.MessageId, endpoint);
                // The next poll tries again when it could not be reached.
                if (outcome.Result != RelayStoreResult.Unavailable) UploadNext(endpoint);
            });
        });
    }

    /// <summary>
    /// Whether something that is not on the relay now may be posted to it. A
    /// first upload always may. A second one may not go to a Worker that would
    /// not know the first had been collected: a recipient who has deleted the
    /// message since could see it come back.
    /// </summary>
    private static bool MayUpload(RelayCopy? copy, double madeAt, string endpoint)
    {
        if (copy is null) return true;
        if (Now - madeAt >= RelayRepostWindow.TotalSeconds) return false;
        return copy.Tracked || (copy.Url.Length > 0 && copy.Url != endpoint);
    }

    private RelayStoreRequest? NextRelayUpload(string endpoint)
    {
        var now = DateTime.UtcNow;
        string? Mailbox(string peer, string id)
        {
            if (_relayRetryAt.TryGetValue(id, out var retryAt) && now < retryAt) return null;
            var route = Route(peer);
            // While a peer is on the LAN the relay is only for what the LAN has
            // already failed to deliver.
            var useRelay = route.Address.Length == 0 || (_lanRetryAt.ContainsKey(peer) && !_lanBusy.Contains(peer));
            return useRelay && !string.IsNullOrEmpty(route.RelayIdHash) ? route.RelayIdHash : null;
        }
        static RelayStoreRequest Request(string id, string text, string peer, string mailbox, double at)
        {
            var (nonceB64, ctB64) = SessionCrypto.EncryptForPeer(
                KeyManager.Shared.PrivateKey, peer, Encoding.UTF8.GetBytes(text), Encoding.UTF8.GetBytes(id));
            return new RelayStoreRequest
            {
                RelayIdHash = mailbox, MessageId = id, CiphertextB64 = ctB64, NonceB64 = nonceB64,
                SenderUsername = ConfigStore.Shared.Config.Username,
                SenderPublicKeyB64 = KeyManager.Shared.PublicKeyB64,
                Timestamp = at, TtlS = RelayClient.TtlSeconds,
            };
        }

        var config = ConfigStore.Shared.Config;
        foreach (var msg in config.PendingMessages)
        {
            if (msg.RelayStored || !MayUpload(msg.RelayCopy, msg.Timestamp, endpoint)
                || Mailbox(msg.PeerPublicKeyB64, msg.MessageId) is not { } mailbox) continue;
            try
            {
                var upload = Request(msg.MessageId, msg.Text, msg.PeerPublicKeyB64, mailbox, msg.Timestamp);
                if (msg.ReplyToMessageId is { } replyId)
                    (upload.ReplyNonceB64, upload.ReplyB64) = new RelayReply(replyId, msg.ReplyToPreview, msg.ReplyToSender)
                        .Sealed(msg.PeerPublicKeyB64, msg.MessageId);
                return upload;
            }
            catch (Exception ex) { LanLogger.Error("Relay", $"encrypt failed msgId={msg.MessageId}", ex); }
        }
        // A change waits for its message: in the mailbox ahead of it, it would
        // find nothing to change and be spent.
        var notYetUploaded = config.PendingMessages
            .Where(m => !m.RelayStored && m.RelayCopy is null).Select(m => m.MessageId).ToHashSet();
        foreach (var control in config.PendingControls)
        {
            if (control.RelayStored || notYetUploaded.Contains(control.Target)
                || !MayUpload(control.RelayCopy, control.At, endpoint)
                || Mailbox(control.PeerPublicKeyB64, control.RecordId) is not { } mailbox) continue;
            var envelope = new RelayControlEnvelope(
                control.Op == "edit" ? RelayControlOp.Edit : RelayControlOp.Delete, control.Target, control.Text, control.At);
            try { return Request(control.RecordId, envelope.Encoded(), control.PeerPublicKeyB64, mailbox, control.At); }
            catch (Exception ex) { LanLogger.Error("Relay", $"encrypt failed control={control.RecordId}", ex); }
        }
        return null;
    }

    private void RelayAnswered(RelayStoreOutcome outcome, string id, string endpoint)
    {
        var config  = ConfigStore.Shared.Config;
        var msg     = config.PendingMessages.FirstOrDefault(m => m.MessageId == id);
        var control = config.PendingControls.FirstOrDefault(c => c.RecordId == id);
        void BackOff(double limitSeconds)
        {
            var failures = _relayFailures.GetValueOrDefault(id);
            _relayFailures[id] = failures + 1;
            _relayRetryAt[id] = DateTime.UtcNow.AddSeconds(Math.Min(30 * Math.Pow(2, Math.Min(failures, 10)), limitSeconds));
        }
        switch (outcome.Result)
        {
            case RelayStoreResult.Stored:
                _relayRetryAt.Remove(id);
                _relayFailures.Remove(id);
                var copy = new RelayCopy { At = Now, Url = endpoint, Tracked = outcome.Tracked };
                if (msg is not null)
                {
                    msg.RelayStored = true;
                    msg.RelayCopy = copy;
                    ShowOnRelay(id, true);
                }
                else if (control is not null)
                {
                    control.RelayStored = true;
                    control.RelayCopy = copy;
                }
                ConfigStore.Shared.Save();
                break;

            case RelayStoreResult.Collected:
                // The recipient's client took it out of the mailbox. That is the
                // relay's word, not a receipt, so it is shown as sent and no more.
                LanLogger.Info("Relay", $"{id} was already collected — no longer queued");
                if (msg is not null)
                {
                    DropPending(id, msg.PeerPublicKeyB64);
                    ApplyStatus(MessageStatus.Sent, id, msg.PeerPublicKeyB64);
                    ShowOnRelay(id, true);
                }
                config.PendingControls.RemoveAll(c => c.RecordId == id);
                ConfigStore.Shared.Save();
                break;

            case RelayStoreResult.Refused:
                // The same bytes would be refused every 30 seconds for ever. It
                // stays queued for the LAN.
                LanLogger.Warn("Relay", $"store {id} refused — next try in a day");
                _relayRetryAt[id] = DateTime.UtcNow.AddDays(1);
                break;
            case RelayStoreResult.Full:
                LanLogger.Warn("Relay", $"store {id} — mailbox full, will retry");
                BackOff(1800);
                break;
            default:
                LanLogger.Warn("Relay", $"store {id} not confirmed by Worker — will retry");
                BackOff(300);
                break;
        }
    }

    /// Takes back "via relay" from copies that are gone: past the Worker's 72
    /// hours, or on a relay we no longer use. Time runs while the relay is off.
    private void ExpireRelayCopies(string? endpoint)
    {
        // Queues from before copies were recorded: the send time is the
        // earliest it can have been stored.
        RelayCopy? Expired(RelayCopy? copy, double madeAt)
        {
            copy ??= new RelayCopy { At = madeAt, Url = endpoint ?? "" };
            return (endpoint is not null && copy.Url != endpoint) || Now - copy.At >= RelayCopyLifetime.TotalSeconds
                ? copy : null;
        }
        var changed = false;
        foreach (var msg in ConfigStore.Shared.Config.PendingMessages.Where(m => m.RelayStored))
        {
            if (Expired(msg.RelayCopy, msg.Timestamp) is not { } copy) continue;
            LanLogger.Info("Relay", $"relay copy of {msg.MessageId} is gone and nobody confirmed it — queued again");
            msg.RelayStored = false;
            msg.RelayCopy = copy;
            ShowOnRelay(msg.MessageId, false);
            changed = true;
        }
        foreach (var control in ConfigStore.Shared.Config.PendingControls.Where(c => c.RelayStored))
        {
            if (Expired(control.RelayCopy, control.At) is not { } copy) continue;
            control.RelayStored = false;
            control.RelayCopy = copy;
            changed = true;
        }
        if (changed) ConfigStore.Shared.Save();
    }

    private void ShowOnRelay(string messageId, bool stored)
    {
        HistoryStore.Shared.MarkRelayDelivery(messageId, stored);
        HistoryStore.Shared.Save();
        OnDeliveryPathUpdate?.Invoke(messageId, stored);
    }

    // MARK: - Private receive handlers

    private void HandleText(TextPacket pkt, string ip)
    {
        // Decrypt FIRST. Opening under the claimed key is what proves who sent
        // it — after this, pkt.SenderPublicKeyB64 is an identity rather than a
        // claim, and it is the conversation the message belongs to. Checking
        // for a duplicate before this answered a forged packet naming a real
        // message id with a receipt, confirming to a stranger that we had it.
        var aad = Encoding.UTF8.GetBytes(pkt.MessageId);
        byte[] plaintext;
        try { plaintext = SessionCrypto.DecryptFromPeer(KeyManager.Shared.PrivateKey, pkt.SenderPublicKeyB64, pkt.Nonce, pkt.Ciphertext, aad); }
        catch (Exception ex)
        {
            // Silent receiver-side decrypt failure was historically a primary reason
            // for "single check mark" — sender never got a sent_receipt. Log so the
            // user can correlate failed deliveries with key mismatches.
            LanLogger.Error("Recv", $"decrypt failed msgId={pkt.MessageId} peer={ip}", ex);
            return;
        }
        var peer = pkt.SenderPublicKeyB64;

        // Duplicate suppression: heartbeat-driven queue retries (and a sender
        // whose sent_receipt got lost) can legitimately re-send a message we
        // already have. Don't append it twice — but do re-acknowledge, because
        // a re-send means the sender never saw our first receipt. The ledger
        // knows the ones that have since been deleted here.
        if (HistoryStore.Shared.Entries(peer).Any(e => e.MessageId == pkt.MessageId)
            || DeliveredLedger.Shared.Contains(pkt.MessageId, peer))
        {
            LanLogger.Info("Recv", $"duplicate text msgId={pkt.MessageId} peer={ip} — re-sending receipt only");
            SendReceipt("sent_receipt", pkt.MessageId, ip);
            return;
        }
        LanLogger.Info("Recv", $"text msgId={pkt.MessageId} peer={ip} key={peer[..Math.Min(8, peer.Length)]} bytes={plaintext.Length}");
        Dispatch(() => OnPeerAddressProven?.Invoke(peer, ip, pkt.Sender));

        // If the packet didn't carry a preview but we know the original, fill it in.
        var preview = MessageBody.ReceivedPreview(pkt.ReplyToPreview);
        var replyToSender = MessageBody.ReceivedPreview(pkt.ReplyToSender);
        // Saved with the message, so nothing but an id. The message itself is kept.
        var replyToId = WireId.IsValid(pkt.ReplyToMessageId) ? pkt.ReplyToMessageId : null;
        if (replyToId is not null && preview is null)
        {
            var orig = HistoryStore.Shared.Entries(peer)
                .FirstOrDefault(e => e.MessageId == replyToId);
            if (orig is not null)
            {
                preview = ReplyPreviewText(orig);
                replyToSender ??= orig.Sender;
            }
        }

        var text  = MessageBody.Received(Encoding.UTF8.GetString(plaintext));
        var entry = new MessageEntry
        {
            Sender = pkt.Sender, Text = text, Incoming = true,
            Timestamp = pkt.Timestamp, MessageId = pkt.MessageId,
            Status = "", ReadReceiptSent = false,
            ReplyToMessageId = replyToId,
            ReplyToPreview   = preview,
            ReplyToSender    = replyToSender,
        };
        HistoryStore.Shared.Append(entry, peer);
        HistoryStore.Shared.Save();

        Dispatch(() =>
        {
            OnMessageReceived?.Invoke(peer, entry);
            ShowTyping(peer, pkt.Sender, false);
        });
        SendReceipt("sent_receipt", pkt.MessageId, ip);
    }

    /// <summary>The conversation an unencrypted packet belongs to, or null to drop it.</summary>
    private string? ClaimedPeer(string key, string ip, string what)
    {
        if (!PeerId.IsKey(key))
        {
            LanLogger.Info("Recv", $"{what} from {ip} dropped — no usable sender key");
            return null;
        }
        if (IsBoundAddress is { } bound && !bound(key, ip))
        {
            LanLogger.Info("Recv", $"{what} from {ip} dropped — not an address {key[..8]} is known at");
            return null;
        }
        return key;
    }

    private void HandleTyping(TypingPacket pkt, string ip)
    {
        if (ClaimedPeer(pkt.SenderPublicKeyB64, ip, "typing") is not { } peer) return;
        Dispatch(() => ShowTyping(peer, pkt.Sender, pkt.Active));
    }

    /// typing=false is a packet like any other and can be lost — the sender
    /// quits, sleeps or leaves the network — so "typing…" also ends by itself.
    private void ShowTyping(string peer, string sender, bool active)
    {
        if (_typingExpiries.Remove(peer, out var earlier)) earlier.Cancel();
        OnTypingUpdate?.Invoke(peer, sender, active);
        if (!active) return;
        var expiry = _typingExpiries[peer] = new CancellationTokenSource();
        _ = Task.Delay(TypingExpiry, expiry.Token).ContinueWith(_ => Dispatch(() =>
        {
            // Another packet may have come between the delay and this turn.
            if (_typingExpiries.GetValueOrDefault(peer) != expiry) return;
            _typingExpiries.Remove(peer);
            OnTypingUpdate?.Invoke(peer, sender, false);
        }), CancellationToken.None, TaskContinuationOptions.OnlyOnRanToCompletion, TaskScheduler.Default);
    }

    private void HandleDeleteMessage(ReceiptPacket pkt, string ip)
    {
        LanLogger.Info("Recv", $"delete_message msgId={pkt.MessageId} peer={ip}");
        if (ClaimedPeer(pkt.SenderPublicKeyB64, ip, "delete_message") is not { } peer) return;
        if (!HistoryStore.Shared.MarkDeleted(pkt.MessageId, peer, requireIncoming: true))
        {
            LanLogger.Info("Delete", $"ignored inbound delete msgId={pkt.MessageId} peer={ip} — no deletable incoming message");
            RememberWithdrawn(pkt.MessageId, peer);
            return;
        }
        HistoryStore.Shared.Save();
        Dispatch(() => OnMessageDeleted?.Invoke(peer, pkt.MessageId));
    }

    /// A delete can overtake its message when they travel by different routes.
    /// Without this the message then arrived and stayed.
    private static void RememberWithdrawn(string messageId, string peer)
    {
        if (WireId.IsValid(messageId)
            && HistoryStore.Shared.Entries(peer).All(e => e.MessageId != messageId))
            DeliveredLedger.Shared.Record([messageId], peer);
    }

    // Applies an inbound edit: replaces the stored text of the peer's own
    // earlier message. HistoryStore.ApplyEdit enforces that only an *incoming*
    // entry can be rewritten — the peer knows the message_id of everything we
    // sent them, so an edit naming one of our outgoing messages is refused.
    private void HandleEditMessage(TextPacket pkt, string ip)
    {
        var aad = Encoding.UTF8.GetBytes(pkt.MessageId);
        byte[] plaintext;
        try
        {
            plaintext = SessionCrypto.DecryptFromPeer(
                KeyManager.Shared.PrivateKey, pkt.SenderPublicKeyB64,
                pkt.Nonce, pkt.Ciphertext, aad);
        }
        catch (Exception ex)
        {
            LanLogger.Warn("Edit", $"decrypt failed for inbound edit msgId={pkt.MessageId} peer={ip}: {ex.Message}");
            return;
        }

        var newText = MessageBody.Received(Encoding.UTF8.GetString(plaintext));
        // Decrypted, so the key is proven: only this device's own conversation
        // is searched, and within it only its incoming messages.
        var peer = pkt.SenderPublicKeyB64;
        if (!HistoryStore.Shared.ApplyEdit(pkt.MessageId, peer, newText, pkt.Timestamp, requireIncoming: true))
        {
            LanLogger.Info("Edit", $"ignored inbound edit msgId={pkt.MessageId} peer={ip} — no editable incoming message");
            return;
        }
        HistoryStore.Shared.Save();
        LanLogger.Info("Recv", $"edit_message applied msgId={pkt.MessageId} peer={ip}");
        Dispatch(() => OnMessageEdited?.Invoke(peer, pkt.MessageId, newText, pkt.Timestamp));
    }

    /// <summary>
    /// Applies a relay control record. Routed through the same HistoryStore
    /// entry points as the LAN edit_message / delete_message packets, so the
    /// requireIncoming gate applies identically: a peer can only edit or delete
    /// their own messages, never ours.
    /// </summary>
    private void ApplyRelayControl(RelayControlEnvelope envelope, string peer)
    {
        var who = peer[..Math.Min(8, peer.Length)];
        if (envelope.Op == RelayControlOp.Edit)
        {
            var newText  = MessageBody.Received(envelope.Text ?? "");
            var editedAt = WireTimestamp.Usable(envelope.At, Now);
            if (!HistoryStore.Shared.ApplyEdit(envelope.Target, peer, newText, editedAt, requireIncoming: true))
            {
                LanLogger.Info("Relay", $"ignored relayed edit target={envelope.Target} peer={who} — no editable incoming message");
                return;
            }
            HistoryStore.Shared.Save();
            LanLogger.Info("Relay", $"applied relayed edit target={envelope.Target} peer={who}");
            Dispatch(() => OnMessageEdited?.Invoke(peer, envelope.Target, newText, editedAt));
        }
        else
        {
            if (!HistoryStore.Shared.MarkDeleted(envelope.Target, peer, requireIncoming: true))
            {
                LanLogger.Info("Relay", $"ignored relayed delete target={envelope.Target} peer={who} — no deletable incoming message");
                RememberWithdrawn(envelope.Target, peer);
                return;
            }
            HistoryStore.Shared.Save();
            LanLogger.Info("Relay", $"applied relayed delete target={envelope.Target} peer={who}");
            Dispatch(() => OnMessageDeleted?.Invoke(peer, envelope.Target));
        }
    }

    private void HandleReceipt(ReceiptPacket pkt, string ip)
    {
        // sent_receipt = delivered to the peer (two grey ticks)
        // read_receipt = read by the peer (two blue ticks)
        var status = pkt.Type == "read_receipt" ? MessageStatus.Read : MessageStatus.Delivered;
        LanLogger.Info("Recv", $"{pkt.Type} msgId={pkt.MessageId} peer={ip}");
        if (ClaimedPeer(pkt.SenderPublicKeyB64, ip, pkt.Type) is not { } peer) return;
        // ApplyStatus is rank-aware: a late "Sent" dispatch from the sender's
        // own TCP-write completion cannot regress this. See MessageStatus.cs.
        ApplyStatus(status, pkt.MessageId, peer);
        // It has arrived, whichever way it went: stop re-sending it.
        DropPending(pkt.MessageId, peer);
    }

    // MARK: - Helpers

    // Single funnel for every status mutation. Always rank-aware so the
    // races described in MessageStatus.cs can't downgrade a message.
    private void ApplyStatus(string status, string messageId, string peer)
    {
        var applied = HistoryStore.Shared.UpdateStatus(status, messageId, peer);
        if (!applied) return;
        HistoryStore.Shared.Save();
        OnStatusUpdate?.Invoke(peer, messageId, status);
        LanLogger.Info("Status", $"msgId={messageId} peer={peer[..Math.Min(8, peer.Length)]} -> {status}");
    }

    // MARK: - Handle relay-delivered messages (from cloud Worker)

    /// Decrypts and processes a message that arrived via the cloud relay.
    /// Call from AppModel after FetchPendingAsync().
    /// <summary>
    /// Filed under the sender's key. <paramref name="replyAddress"/> is only
    /// where a delivery receipt can go — the sender's live address, or "" when
    /// they are not on the LAN right now, in which case they simply don't get one.
    /// </summary>
    public void HandleRelayMessage(RelayPendingMessage msg, string replyAddress)
    {
        // Decrypt first, as for a LAN packet: until then the id and the sender
        // are only claims, and "we already have that" would be said about a
        // record that is not the message at all.
        var aad = Encoding.UTF8.GetBytes(msg.MessageId);
        byte[] plaintext;
        try
        {
            plaintext = SessionCrypto.DecryptFromPeer(
                KeyManager.Shared.PrivateKey, msg.SenderPublicKeyB64,
                msg.NonceB64, msg.CiphertextB64, aad);
        }
        catch (Exception ex)
        {
            // It will not decrypt next time either. Left there, it takes up the
            // mailbox and is downloaded every 30 seconds for three days.
            LanLogger.Warn("Relay", $"failed to decrypt relay message {msg.MessageId} — removing it from the mailbox: {ex.Message}");
            Acknowledge(msg.Ref, readable: false);
            return;
        }

        // Global dedup: the same message may already have arrived over the LAN,
        // and history written before conversations were filed by key can hold
        // it under an address-named bucket this key's thread never reads. The
        // ledger holds the ones deleted here since.
        if (HistoryStore.Shared.ContainsMessageId(msg.MessageId)
            || DeliveredLedger.Shared.Contains(msg.MessageId, msg.SenderPublicKeyB64))
        {
            LanLogger.Info("Relay", $"duplicate relay msg {msg.MessageId} — already delivered, deleting from mailbox only");
            // The sender is still holding it, so it never saw a receipt.
            SendReceipt("sent_receipt", msg.MessageId, replyAddress);
            Acknowledge(msg.Ref);
            return;
        }

        var text = Encoding.UTF8.GetString(plaintext);
        var peer = msg.SenderPublicKeyB64;

        // A control record carries an edit or delete the sender made while we
        // were offline. It is never a chat message and must not become a bubble.
        var control = RelayControlEnvelope.Decode(text);
        if (control is not null)
        {
            ApplyRelayControl(control, peer);
            // Applied or refused, the record is spent: leaving it would replay
            // on every poll until the Worker's 72-hour TTL expires it.
            Acknowledge(msg.Ref);
            return;
        }

        var reply = RelayReply.Open(msg);
        var entry = new MessageEntry
        {
            Sender          = msg.SenderUsername,
            Text            = MessageBody.Received(text),
            Incoming        = true,
            // A record cannot be refused the way a packet is: the sender has
            // gone, and this is the only copy. Keep the message, date it now.
            Timestamp       = WireTimestamp.Usable(msg.Timestamp, Now),
            MessageId       = msg.MessageId,
            Status          = "",
            ReadReceiptSent = false,
            ReplyToMessageId = reply?.MessageId,
            ReplyToPreview   = reply?.Preview,
            ReplyToSender    = reply?.Sender,
            DeliveryPath    = "relay",
        };
        HistoryStore.Shared.Append(entry, peer);
        HistoryStore.Shared.Save();
        Dispatch(() => OnMessageReceived?.Invoke(peer, entry));
        LanLogger.Info("Relay", $"delivered relay msg {msg.MessageId} from {msg.SenderUsername} peer={peer[..Math.Min(8, peer.Length)]}");

        // Send sent_receipt so the sender sees "Delivered" for their relayed
        // message — only when they are on the LAN right now.
        if (!string.IsNullOrEmpty(replyAddress))
            SendReceipt("sent_receipt", msg.MessageId, replyAddress);

        Acknowledge(msg.Ref);
    }

    /// Records that cannot be read at all; see RelayFetch.Malformed.
    public void DiscardRelayRecords(IEnumerable<RelayRecordRef> records)
    {
        foreach (var record in records) Acknowledge(record, readable: false);
    }

    /// <summary>
    /// Deletes a record from our mailbox, once what it brought has reached the
    /// disk: the mailbox holds the only other copy. One request at a time, for
    /// the same reason uploads are.
    /// </summary>
    private void Acknowledge(RelayRecordRef record, bool readable = true)
    {
        var relay = Relay;
        Task.Run(async () =>
        {
            // Not on the disk: leave the record. The next poll brings it again,
            // recognises it, and tries once more.
            if (!await HistoryStore.Shared.WhenSavedAsync().ConfigureAwait(false)) return;
            await _relayAckTurn.WaitAsync().ConfigureAwait(false);
            try { await relay.DeleteAsync(record, readable).ConfigureAwait(false); }
            catch (Exception ex) { LanLogger.Warn("Relay", $"delete msgId={record.MessageId} failed: {ex.Message}"); }
            finally { _relayAckTurn.Release(); }
        });
    }

    // MARK: - Transport

    /// Sends from the thread pool; `frame` and `done` run on the UI thread.
    private void Send(string ip, Func<byte[]?> frame, string description, Action<bool> done)
    {
        // An empty address is a peer that is not on the LAN, and must fail
        // rather than be dialled.
        if (string.IsNullOrEmpty(ip)) { done(false); return; }
        var transport = Transport;
        Task.Run(async () =>
        {
            bool ok;
            try { ok = await transport(ip, () => OnUiThread(frame), description).ConfigureAwait(false); }
            catch (Exception ex)
            {
                LanLogger.Error("Net", $"send failed peer={ip} desc={description}", ex);
                ok = false;
            }
            Dispatch(() => done(ok));
        });
    }

    private Task<T> OnUiThread<T>(Func<T> read)
    {
        var result = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        Dispatch(() =>
        {
            try { result.SetResult(read()); }
            catch (Exception ex) { result.SetException(ex); }
        });
        return result.Task;
    }

    public static async Task<bool> FireTcpAsync(string ip, int port, Func<Task<byte[]?>> frame, string description)
    {
        // Two attempts with a short pause. A single SYN lost to Wi-Fi power
        // save or a peer's listener mid-rebuild is common on real LANs; without
        // the retry, one lost packet turns into a "Queued" message even though
        // the peer is online. Retrying is safe: a failed attempt either never
        // connected, delivered a partial frame, which the receiver discards, or
        // delivered one it will recognise by its id.
        if (await FireTcpOnceAsync(ip, port, frame, description).ConfigureAwait(false)) return true;
        await Task.Delay(300).ConfigureAwait(false);
        return await FireTcpOnceAsync(ip, port, frame, $"{description} (retry)").ConfigureAwait(false);
    }

    private static async Task<bool> FireTcpOnceAsync(string ip, int port, Func<Task<byte[]?>> makeFrame, string description)
    {
        // One-shot TCP per packet. We explicitly Shutdown(Send) and wait for
        // the peer's FIN with a short read before closing — without this, the
        // OS sometimes aborted the connection (RST) between WriteAsync and
        // Dispose on slow / loaded Windows machines, causing the receiver to
        // drop the in-flight frame. That was a major source of cross-platform
        // delivery failures with macOS peers.
        try
        {
            // An IPv4 socket, said out loud: the default is a dual-stack one, on
            // which Windows answers the drain below with end-of-stream the moment
            // we half-close, whatever the peer is still doing. The wait never
            // happened, and a peer that reset the connection looked like success.
            using var tcp = new System.Net.Sockets.TcpClient(System.Net.Sockets.AddressFamily.InterNetwork) { NoDelay = true };
            await tcp.ConnectAsync(ip, port).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
            // Linger off, but with a short timeout — kernel will gracefully
            // flush the send buffer instead of resetting on Dispose.
            tcp.LingerState = new System.Net.Sockets.LingerOption(true, 2);

            if (await makeFrame().ConfigureAwait(false) is not { } frame) return false;
            var stream = tcp.GetStream();
            await stream.WriteAsync(frame).ConfigureAwait(false);
            await stream.FlushAsync().ConfigureAwait(false);

            // Half-close: tells the peer we're done sending. The peer's read
            // loop will see EOF after consuming the frame and close its end.
            try { tcp.Client.Shutdown(System.Net.Sockets.SocketShutdown.Send); } catch { }

            // Brief drain so the kernel actually transmits before we Dispose.
            // We don't care what (if anything) the peer sends — we just need
            // to give the FIN/data exchange ~1 s to complete. A peer that is
            // merely slow still counts; one that resets the connection dropped
            // us unread, and that is not a delivery (the catch below).
            var drainBuf = new byte[1];
            using var drainCts = new CancellationTokenSource(TimeSpan.FromSeconds(1));
            try { await stream.ReadAsync(drainBuf.AsMemory(0, 1), drainCts.Token).ConfigureAwait(false); }
            catch (OperationCanceledException) { }

            return true;
        }
        catch (Exception ex)
        {
            LanLogger.Warn("Net", $"FireTcp failed peer={ip}:{port} desc={description}: {ex.GetType().Name} {ex.Message}");
            return false;
        }
    }

    private void Dispatch(Action action) => _dispatch?.Invoke(action);
}
