using LanMessenger.Core.Crypto;
using LanMessenger.Core.Persistence;
using LanMessenger.Core.Protocol;
using Microsoft.UI.Dispatching;
using System.Collections.Concurrent;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;

namespace LanMessenger.Core.Services;

// Handles outgoing file transfers (queued per peer) and incoming file reassembly.
// Outgoing: fresh TCP connection per file; file_start / file_chunks / file_end.
// Incoming: receives chunks via the shared TCP listener, writes to temp, finalizes on file_end.
//
// Threading model
// ───────────────
//  • HandleFileStart / HandleFileChunk / HandleFileEnd are called on the UI thread
//    (via DispatcherQueue) — all dictionary bookkeeping happens there.
//  • Each incoming transfer owns an unbounded Channel<Action>.  Chunk work
//    (decrypt + write) is written to the channel from the UI thread and consumed
//    by a single background Task, keeping the UI free while preserving TCP ordering.
//  • The finalization work (FinalizeIncoming) is also sent through the same channel
//    so it always runs after the last chunk write completes, and so is the end of
//    the connection, so that a file already received is not taken for a lost one.
//  • Outgoing I/O runs entirely on a background Task (Task.Run) and never touches
//    the UI thread except through Dispatch().
public sealed class FileTransferService
{
    public static FileTransferService Shared { get; } = new();

    // Every callback names the peer by identity key — the conversation the
    // transfer belongs to — never by the address it travelled over.
    public Action<string, string, long, long>?       OnProgress     { get; set; }  // peer, label, bytes, total
    /// Nothing is moving for this peer any more, however it went.
    public Action<string>?                           OnTransferEnded { get; set; }  // peer
    /// An outgoing file's bubble has a new status, with a reason if it failed.
    public Action<string, string, string, string?>?  OnOutgoingStatus { get; set; }  // peer, transferId, status, reason
    /// An outgoing file is about to be sent again under a new id.
    public Action<string, string, string>?           OnOutgoingRenamed { get; set; }  // peer, old id, new id
    public Action<IncomingFile>?                     OnIncomingFile { get; set; }
    public Action<IncomingFailure>?                  OnIncomingFailed { get; set; }
    // Fired the moment an outgoing transfer's TCP connect succeeds — proof of
    // reachability, same purpose as MessagingService.OnPeerReachable.
    public Action<string, string>?                   OnPeerReachable { get; set; }  // peer key, ip

    /// <summary>
    /// Whether <c>key</c> is known to be at <c>ip</c> — set by AppModel.
    /// Consulted only for an empty file: every chunk proves the sender's key by
    /// decrypting under it, and a transfer with no chunks proves nothing, so it
    /// is taken only from an address that key already lives at.
    /// </summary>
    public Func<string, string, bool>?               IsBoundAddress { get; set; }  // key, ip

    /// <param name="Filename">The name it was sent under; <paramref name="Path"/> may carry a <c>_1</c>.</param>
    public sealed record IncomingFile(
        string Peer, string Address, string Sender, string TransferId, string Filename, string Path);

    public sealed record IncomingFailure(
        string Peer, string Sender, string TransferId, string Filename, string Reason);

    private Action<Action>? _post;
    private const int ChunkSize = 64 * 1024; // 64 KiB
    private const int TcpPort   = 54232;

    // How long the peer may accept no data, or take to close the connection once
    // it has everything.
    private static readonly TimeSpan StallTimeout = TimeSpan.FromSeconds(30);

    // What the UI thread keeps about a file that is arriving. Everything else
    // is in its IncomingTransfer.
    private sealed class Receiving
    {
        public required string Sender { get; init; }
        // To compute duration_ms and bytes_per_sec for the "complete" log event.
        public DateTime StartedAt    { get; } = DateTime.UtcNow;
        public DateTime LastReportAt { get; set; }
        // Ordered background chunk processing: one reader per transfer.
        public Channel<Action> Work  { get; } =
            Channel.CreateUnbounded<Action>(new UnboundedChannelOptions { SingleReader = true });
    }

    // UI thread only. An entry goes when no more work can arrive for it.
    private readonly Dictionary<TransferKey, Receiving> _receiving = [];

    // Throttle for incoming progress UI events — 12 Hz. Without this, a 100 MB
    // file (~1600 chunks) would post 1600 work items to the UI thread and
    // freeze the chat window mid-transfer.
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(80);

    // Last failed outgoing attempt per peer (UI thread only). RetryQueue is now
    // driven by every discovery heartbeat (~1.5 s); without a cooldown, a peer
    // that accepts UDP but not TCP would be re-attempted back-to-back with a
    // 10 s connect timeout each time.
    private readonly Dictionary<string, DateTime> _lastSendFailureAt = [];
    public TimeSpan SendRetryCooldown { get; set; } = TimeSpan.FromSeconds(15);

    // Ids no byte has been sent under. Everything else, including whatever was
    // still queued when the app last quit, may have reached the peer in part and
    // needs a new id to be sent again: a Windows peer up to 2.2.5 keeps an
    // interrupted transfer's temp file open until it is restarted, cannot create
    // a second one of the same name, and drops the retry without a word.
    // UI thread only.
    private readonly HashSet<string> _unusedIds = [];

    // Files the user deleted from the chat while they were on their way. Added
    // to on the UI thread, asked by the send loop between chunks.
    private readonly ConcurrentDictionary<string, bool> _cancelled = new();

    // Replaced by the tests: the real key is the user's own, and the real port
    // may be in use by the running app.
    public Func<(NSec.Cryptography.Key Private, string PublicB64)> OwnKeys { get; set; } =
        () => (KeyManager.Shared.PrivateKey, KeyManager.Shared.PublicKeyB64);
    public int PeerPort { get; set; } = TcpPort;

    private FileTransferService() { }

    public void SetDispatcherQueue(DispatcherQueue dq) => PostTo(action => dq.TryEnqueue(() => action()));

    /// <summary>Where work for the UI thread goes. The tests have no dispatcher.</summary>
    public void PostTo(Action<Action>? post) => _post = post;

    // MARK: - Receive (called from NetworkCoordinator on UI thread)

    public void HandlePacket(ValidatedPacket packet)
    {
        switch (packet)
        {
            case ValidatedFileStart fs: HandleFileStart(fs.Packet, fs.SenderIP); break;
            case ValidatedFileChunk fc: HandleFileChunk(fc.Packet, fc.SenderIP); break;
            case ValidatedFileEnd   fe: HandleFileEnd(fe.Packet,   fe.SenderIP); break;
        }
    }

    private void HandleFileStart(FileStartPacket pkt, string ip)
    {
        var key  = new TransferKey(ip, pkt.TransferId);
        var safe = PacketValidator.SanitizeFilename(pkt.Filename);
        var peer = pkt.SenderPublicKeyB64;
        if (!PeerId.IsKey(peer))
        {
            LanLogger.FileTransfer(
                "failed", transferId: pkt.TransferId, peer: ip,
                direction: "incoming", filename: safe, size: pkt.Size,
                reason: "no usable sender key");
            return;
        }

        LanLogger.FileTransfer(
            "start", transferId: pkt.TransferId, peer: ip,
            direction: "incoming", filename: safe, size: pkt.Size,
            mime: MimeFromFilename(safe));

        // A second start would truncate the file the first is still writing.
        if (FileTransferStore.Shared.Incoming.ContainsKey(key))
        {
            LanLogger.Warn("FileTransfer", $"[{pkt.TransferId}] file_start repeated by {ip} — ignored");
            return;
        }

        var transfer = FileTransferStore.Shared.BeginIncoming(
            pkt.TransferId, pkt.Filename, pkt.Size, ip, pkt.SenderPublicKeyB64,
            ConfigStore.Shared.InboxDirectory);

        if (transfer is null)
        {
            LanLogger.FileTransfer(
                "failed", transferId: pkt.TransferId, peer: ip,
                direction: "incoming", filename: safe, size: pkt.Size,
                reason: "cannot create temp file — disk full or permission denied");
            Dispatch(() => ReportIncomingFailure(
                peer, ip, pkt.Sender, pkt.TransferId, safe, FileFailure.NotSaved, proven: false));
            return;
        }

        var receiving = _receiving[key] = new Receiving { Sender = pkt.Sender };

        // Spin up one background Task that drains the channel in order.
        _ = Task.Run(() => DrainChannelAsync(key, transfer, receiving));

        Dispatch(() => OnProgress?.Invoke(peer, $"Receiving {transfer.Filename}", 0, pkt.Size));
    }

    private void HandleFileChunk(FileChunkPacket pkt, string ip)
    {
        var key = new TransferKey(ip, pkt.TransferId);
        if (!FileTransferStore.Shared.Incoming.TryGetValue(key, out var transfer)) return;
        if (!_receiving.TryGetValue(key, out var receiving)) return;

        // Snapshot all packet data before yielding to the background channel —
        // the packet object may be reused after this call returns.
        var nonce      = pkt.Nonce;
        var ciphertext = pkt.Ciphertext;
        var transferId = pkt.TransferId;
        var senderKey  = transfer.SenderPublicKeyB64;
        var filename   = transfer.Filename;
        var totalSize  = transfer.TotalSize;
        var myPrivate  = OwnKeys().Private;

        // Enqueue work onto the channel.  The background consumer decrypts and writes;
        // the UI thread returns immediately and stays responsive.
        receiving.Work.Writer.TryWrite(() =>
        {
            if (transfer.Failed) return;
            var aad = Encoding.UTF8.GetBytes(transferId);
            byte[] plaintext;
            try
            {
                plaintext = SessionCrypto.DecryptFromPeer(myPrivate, senderKey, nonce, ciphertext, aad);
            }
            catch (Exception ex)
            {
                // A file with a chunk missing is corrupt, and one where no chunk
                // opens was never from the key it named.
                FailIncoming(key, transfer, receiving, FileFailure.Damaged,
                    $"chunk decrypt failed: {ex.GetType().Name}");
                return;
            }

            if (transfer.BytesReceived + plaintext.Length > totalSize)
            {
                FailIncoming(key, transfer, receiving, FileFailure.Damaged, "more data than announced");
                return;
            }

            FileTransferStore.Shared.AppendChunk(plaintext, key);
            var received = transfer.BytesReceived;

            // Coalesce progress updates to ~12 Hz on the UI thread. The last
            // one is always reported so the bar reaches 100%.
            Dispatch(() =>
            {
                var now = DateTime.UtcNow;
                if (now - receiving.LastReportAt < ProgressInterval && received < totalSize) return;
                receiving.LastReportAt = now;
                OnProgress?.Invoke(senderKey, $"Receiving {filename}", received, totalSize);
            });
        });
    }

    private void HandleFileEnd(FileEndPacket pkt, string ip)
    {
        var key = new TransferKey(ip, pkt.TransferId);
        if (!FileTransferStore.Shared.Incoming.TryGetValue(key, out var transfer)) return;
        // Remove the entry now (on UI thread) before handing off finalization.
        if (!_receiving.Remove(key, out var receiving)) return;

        var filename   = transfer.Filename;
        var sender     = pkt.Sender;
        var transferId = pkt.TransferId;
        var peer       = transfer.SenderPublicKeyB64;
        // Asked here, on the UI thread, because it reads AppModel's peer table.
        var bound      = IsBoundAddress?.Invoke(peer, ip) ?? true;

        // Enqueue the finalization work — the channel consumer guarantees it only
        // runs after every preceding chunk write has completed.
        receiving.Work.Writer.TryWrite(() =>
        {
            if (transfer.Failed) return;
            var size = transfer.TotalSize;
            if (transfer.BytesReceived != size)
            {
                FailIncoming(key, transfer, receiving, FileFailure.Incomplete,
                    $"ended at {transfer.BytesReceived} of {size} bytes");
                return;
            }
            // Chunks that decrypted are what prove the sender's key. No chunks at
            // all proves nothing, so an empty file is taken only from an address
            // that key is already known at.
            if (size == 0 && !bound)
            {
                FailIncoming(key, transfer, receiving, FileFailure.Damaged,
                    $"empty file from an address {peer[..8]} is not known at");
                return;
            }
            var finalPath = FileTransferStore.Shared.FinalizeIncoming(
                key, ConfigStore.Shared.InboxDirectory);
            if (finalPath is null)
            {
                FailIncoming(key, transfer, receiving, FileFailure.NotSaved, "finalize failed");
                return;
            }

            Dispatch(() =>
            {
                var durationMs = (int)(DateTime.UtcNow - receiving.StartedAt).TotalMilliseconds;
                double? bps = durationMs > 0 && size > 0 ? (double)size * 1000.0 / durationMs : null;
                LanLogger.FileTransfer(
                    "complete", transferId: transferId, peer: ip,
                    direction: "incoming", filename: filename, size: size,
                    mime: MimeFromFilename(filename),
                    durationMs: durationMs, bytesPerSec: bps);
                OnTransferEnded?.Invoke(peer);
                OnIncomingFile?.Invoke(new IncomingFile(peer, ip, sender, transferId, filename, finalPath));
            });
        });

        // Signal the consumer that no more items will arrive for this transfer.
        receiving.Work.Writer.Complete();
    }

    /// <summary>
    /// The connection these transfers were arriving on has ended, or stalled for
    /// so long that it was closed. A file still open then has lost its sender: it
    /// will never see a <c>file_end</c>. UI thread.
    /// </summary>
    public void ConnectionEnded(string ip, IEnumerable<string> transferIds)
    {
        foreach (var id in transferIds)
        {
            var key = new TransferKey(ip, id);
            if (!_receiving.Remove(key, out var receiving)) continue;
            if (FileTransferStore.Shared.Incoming.TryGetValue(key, out var transfer))
                receiving.Work.Writer.TryWrite(() => FailIncoming(
                    key, transfer, receiving, FileFailure.ConnectionLost, "connection ended before file_end"));
            receiving.Work.Writer.TryComplete();
        }
    }

    // Background channel consumer — single reader, processes items in FIFO order.
    private async Task DrainChannelAsync(TransferKey key, IncomingTransfer transfer, Receiving receiving)
    {
        await foreach (var work in receiving.Work.Reader.ReadAllAsync().ConfigureAwait(false))
        {
            try { work(); }
            catch (Exception ex)
            {
                // Almost always the disk is full, or the inbox is on a drive
                // that has gone. Swallowed here, it left a file with a hole in
                // it that was then delivered as if it were whole.
                FailIncoming(key, transfer, receiving, FileFailure.NotSaved, $"{ex.GetType().Name}: {ex.Message}");
            }
        }
    }

    /// <summary>
    /// Abandons an incoming transfer: deletes what arrived, clears the banner and
    /// says so in the conversation. No receipt goes out, so the sender's ticks
    /// never claim that it was delivered. Runs on the transfer's own consumer.
    /// </summary>
    private void FailIncoming(
        TransferKey key, IncomingTransfer transfer, Receiving receiving, string reason, string log)
    {
        if (transfer.Failed) return;
        transfer.Failed = true;
        var proven = transfer.BytesReceived > 0;
        FileTransferStore.Shared.CancelIncoming(key);
        LanLogger.FileTransfer(
            "failed", transferId: key.TransferId, peer: key.IP,
            direction: "incoming", filename: transfer.Filename, size: transfer.TotalSize, reason: log);
        Dispatch(() =>
        {
            if (_receiving.GetValueOrDefault(key) == receiving) _receiving.Remove(key);
            receiving.Work.Writer.TryComplete();
            ReportIncomingFailure(transfer.SenderPublicKeyB64, key.IP, receiving.Sender,
                                  key.TransferId, transfer.Filename, reason, proven);
        });
    }

    /// <summary>
    /// <c>file_start</c> only claims a key. A failure is written into that key's
    /// conversation once a chunk has decrypted under it, or when it comes from
    /// where that key is known to be; otherwise any host on the network could
    /// fill anybody's thread with files that never existed. UI thread.
    /// </summary>
    private void ReportIncomingFailure(
        string peer, string ip, string sender, string transferId, string filename, string reason, bool proven)
    {
        OnTransferEnded?.Invoke(peer);
        if (!proven && IsBoundAddress?.Invoke(peer, ip) != true) return;
        OnIncomingFailed?.Invoke(new IncomingFailure(peer, sender, transferId, filename, reason));
    }

    // MARK: - Send

    /// <summary>
    /// Queues a file for the peer with identity key <paramref name="peer"/>, and
    /// starts it if nothing else is going to them. <paramref name="address"/> is
    /// where that device is right now, or empty when it is not on the LAN; the
    /// queue itself belongs to the key, so a file waiting out a DHCP change goes
    /// to the same device at its new address, not to whoever inherited the old
    /// one.
    ///
    /// <paramref name="id"/> names the file from here on: in the queue, on the
    /// wire, in the receipts that come back, and on its bubble.
    /// </summary>
    public void Enqueue(string filePath, string id, string peer, string peerName, string address)
    {
        var name = Path.GetFileName(filePath);
        long? size = null;
        try { size = new FileInfo(filePath).Length; } catch { /* file may have been deleted */ }
        LanLogger.FileTransfer(
            "queued", transferId: id, peer: address, direction: "outgoing",
            filename: name, size: size, mime: MimeFromFilename(name));
        _unusedIds.Add(id);
        FileTransferStore.Shared.Enqueue(new PendingFileConfig
        {
            FilePath = filePath, PeerPublicKeyB64 = peer, PeerUsername = peerName, TransferId = id,
            Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        });
        StartNextIfIdle(peer, address);
    }

    /// <summary>
    /// Forgets a file that has not been sent yet, and breaks it off if it is on
    /// its way.
    /// </summary>
    public void CancelOutgoing(string id)
    {
        if (!FileTransferStore.Shared.RemoveOutgoing(id)) return;
        _cancelled[id] = true;
        _unusedIds.Remove(id);
    }

    // Re-trigger the queue for a peer that has just come back online — covers
    // the case where a previous attempt failed and the file is still queued.
    public void RetryQueue(string peer, string address) =>
        StartNextIfIdle(peer, address);

    private void StartNextIfIdle(string peerPublicKeyB64, string peerIP)
    {
        // No address means the device is not on the LAN; the queue waits for it.
        if (string.IsNullOrEmpty(peerIP)) return;
        if (FileTransferStore.Shared.ActiveOutgoing.Contains(peerPublicKeyB64)) return;
        if (FileTransferStore.Shared.NextOutgoing(peerPublicKeyB64) is not { TransferId: { } transferId } item) return;
        if (_lastSendFailureAt.TryGetValue(peerPublicKeyB64, out var lastFail)
            && DateTime.UtcNow - lastFail < SendRetryCooldown) return;

        // The connection can be lost after the peer has the whole file. Its
        // receipt then says so, and sending again would deliver it twice.
        if (HistoryStore.Shared.Entries(peerPublicKeyB64).Any(e =>
                e.MessageId == transferId && !e.Incoming
                && MessageStatus.Rank(e.Status) >= MessageStatus.Rank(MessageStatus.Delivered)))
        {
            FileTransferStore.Shared.RemoveOutgoing(transferId);
            StartNextIfIdle(peerPublicKeyB64, peerIP);
            return;
        }

        FileTransferStore.Shared.MarkTransferStarted(peerPublicKeyB64);
        var path     = item.FilePath;
        var filename = Path.GetFileName(path);

        if (!_unusedIds.Remove(transferId))
        {
            // Renamed before anything is sent, so the receipt finds the bubble.
            var queuedId = transferId;
            transferId = FileTransferStore.NewTransferId();
            FileTransferStore.Shared.RenameOutgoing(queuedId, transferId);
            OnOutgoingRenamed?.Invoke(peerPublicKeyB64, queuedId, transferId);
        }
        OnOutgoingStatus?.Invoke(peerPublicKeyB64, transferId, MessageStatus.Sending, null);

        long? outgoingSize = null;
        try { outgoingSize = new FileInfo(path).Length; } catch { /* deleted between enqueue and send */ }
        LanLogger.FileTransfer(
            "start", transferId: transferId, peer: peerIP, direction: "outgoing",
            filename: filename, size: outgoingSize,
            mime: MimeFromFilename(filename));

        var startedAt = DateTime.UtcNow;
        _ = Task.Run(async () =>
        {
            var (outcome, reason) = await SendFileAsync(path, peerIP, peerPublicKeyB64, filename, transferId)
                               .ConfigureAwait(false);
            Dispatch(() =>
            {
                FileTransferStore.Shared.MarkTransferFinished(peerPublicKeyB64);
                _cancelled.TryRemove(transferId, out _);
                OnTransferEnded?.Invoke(peerPublicKeyB64);
                var durationMs = (int)(DateTime.UtcNow - startedAt).TotalMilliseconds;
                double? bps = (durationMs > 0 && outgoingSize > 0)
                    ? (double)outgoingSize.Value * 1000.0 / durationMs
                    : null;
                void LogFailure(string why) => LanLogger.FileTransfer(
                    "failed", transferId: transferId, peer: peerIP, direction: "outgoing",
                    filename: filename, size: outgoingSize, durationMs: durationMs, reason: why);

                switch (outcome)
                {
                    case SendOutcome.Sent:
                        _lastSendFailureAt.Remove(peerPublicKeyB64);
                        FileTransferStore.Shared.RemoveOutgoing(transferId);
                        OnOutgoingStatus?.Invoke(peerPublicKeyB64, transferId, MessageStatus.Sent, null);
                        LanLogger.FileTransfer(
                            "complete", transferId: transferId, peer: peerIP, direction: "outgoing",
                            filename: filename, size: outgoingSize,
                            mime: MimeFromFilename(filename),
                            bytesSent: outgoingSize,
                            durationMs: durationMs, bytesPerSec: bps);
                        break;
                    case SendOutcome.Unsendable:
                        // Off the queue, so the files behind it still go.
                        FileTransferStore.Shared.RemoveOutgoing(transferId);
                        OnOutgoingStatus?.Invoke(peerPublicKeyB64, transferId, MessageStatus.Failed, reason);
                        LogFailure(reason ?? "");
                        break;
                    case SendOutcome.Cancelled:
                        LogFailure("deleted by the user");
                        break;
                    default:
                        _lastSendFailureAt[peerPublicKeyB64] = DateTime.UtcNow;
                        if (outcome == SendOutcome.Unreachable)
                            _unusedIds.Add(transferId);
                        else
                            // Should this one file be what breaks the connection,
                            // the others must not wait behind it for ever.
                            FileTransferStore.Shared.MoveOutgoingToBack(transferId);
                        OnOutgoingStatus?.Invoke(peerPublicKeyB64, transferId, MessageStatus.Queued, null);
                        LogFailure("will retry on reconnect");
                        // Not retried immediately: RetryQueue() does it (e.g., on
                        // peer reconnect).
                        return;
                }
                // Advance to the next queued file.
                StartNextIfIdle(peerPublicKeyB64, peerIP);
            });
        });
    }

    // Lightweight MIME inference for log enrichment.  Not exhaustive — only
    // returns the common categories the support workflow cares about so the
    // log line stays readable.
    internal static string? MimeFromFilename(string filename)
    {
        var dot = filename.LastIndexOf('.');
        if (dot < 0 || dot == filename.Length - 1) return null;
        return filename.Substring(dot + 1).ToLowerInvariant() switch
        {
            "png"  => "image/png",
            "jpg" or "jpeg" => "image/jpeg",
            "gif"  => "image/gif",
            "heic" => "image/heic",
            "webp" => "image/webp",
            "mp4"  => "video/mp4",
            "mov"  => "video/quicktime",
            "mkv"  => "video/x-matroska",
            "webm" => "video/webm",
            "pdf"  => "application/pdf",
            "zip"  => "application/zip",
            "txt"  => "text/plain",
            "md"   => "text/markdown",
            "json" => "application/json",
            "csv"  => "text/csv",
            "doc" or "docx" => "application/msword",
            "xls" or "xlsx" => "application/vnd.ms-excel",
            "ppt" or "pptx" => "application/vnd.ms-powerpoint",
            "mp3"  => "audio/mpeg",
            "wav"  => "audio/wav",
            "m4a"  => "audio/mp4",
            _ => null,
        };
    }

    private enum SendOutcome
    {
        /// The peer read the whole file and closed the connection.
        Sent,
        /// The file itself cannot be sent, and trying again would not help.
        Unsendable,
        /// No connection; nothing was sent.
        Unreachable,
        /// The connection was lost after file_start.
        Interrupted,
        Cancelled,
    }

    private async Task<(SendOutcome Outcome, string? Reason)> SendFileAsync(
        string path, string peerIP, string peerPublicKeyB64, string filename, string transferId)
    {
        // Before connecting: once file_start is out, the peer is waiting for a
        // file, and a peer that gets nothing more shows it arriving for ever.
        FileStream file;
        try { file = OutgoingFile.Open(path); }
        catch (OutgoingFile.UnsendableException ex) { return (SendOutcome.Unsendable, ex.Message); }

        var totalSize = file.Length;
        var started   = false;
        try
        {
            using var openFile = file;
            using var tcp = new TcpClient();
            await tcp.ConnectAsync(peerIP, PeerPort)
                     .WaitAsync(TimeSpan.FromSeconds(10))
                     .ConfigureAwait(false);
            Dispatch(() => OnPeerReachable?.Invoke(peerPublicKeyB64, peerIP));

            // Disable Nagle's algorithm — reduces latency on the final small frame.
            tcp.NoDelay = true;

            var stream = tcp.GetStream();
            var (myPrivate, myKey) = OwnKeys();
            var myName = ConfigStore.Shared.Config.Username;

            using var stall = new CancellationTokenSource();
            async Task Write(Dictionary<string, object?> packet)
            {
                stall.CancelAfter(StallTimeout);
                await stream.WriteAsync(FrameCodec.EncodeDict(packet), stall.Token).ConfigureAwait(false);
                // Reading the next chunk from a slow drive is not the peer's doing.
                stall.CancelAfter(Timeout.InfiniteTimeSpan);
            }

            // ── file_start ────────────────────────────────────────────────────────
            started = true;
            await Write(new()
            {
                ["type"] = "file_start", ["transfer_id"] = transferId,
                ["filename"] = filename, ["size"] = totalSize,
                ["sender"] = myName, ["sender_public_key_b64"] = myKey, ["port"] = TcpPort,
            }).ConfigureAwait(false);
            Dispatch(() => OnProgress?.Invoke(peerPublicKeyB64, $"Sending {filename}", 0, totalSize));

            // ── file_chunks ───────────────────────────────────────────────────────
            // Throttle progress updates to ~12 Hz. The earlier code OR'd a
            // byte-threshold check (== ChunkSize) with the time check, so the
            // throttle never engaged: every chunk hopped to the UI thread and
            // froze it on large files.
            var  buf             = new byte[ChunkSize];
            long sent            = 0;
            var  lastReportAt    = DateTime.MinValue;
            var  minInterval     = TimeSpan.FromMilliseconds(80);
            var  aad             = Encoding.UTF8.GetBytes(transferId);

            // One read past the end, so that a file that has grown since it was
            // measured is noticed: it is still being written, and the size the
            // peer was told is not the size of the file.
            while (true)
            {
                if (_cancelled.ContainsKey(transferId)) return (SendOutcome.Cancelled, null);
                int read;
                try { read = await file.ReadAsync(buf.AsMemory(0, ChunkSize)).ConfigureAwait(false); }
                catch (Exception ex)
                {
                    LanLogger.Error("FileTransfer",
                        $"[{transferId}] reading \"{filename}\" failed: {ex.GetType().Name}: {ex.Message}");
                    return (SendOutcome.Unsendable, FileFailure.Unreadable);
                }
                if (sent + read > totalSize || (read == 0 && sent < totalSize))
                    return (SendOutcome.Unsendable, FileFailure.Changed);
                if (read == 0) break;

                var (nonceB64, ctB64) = SessionCrypto.EncryptForPeer(
                    myPrivate, peerPublicKeyB64, buf[..read], aad);
                await Write(new()
                {
                    ["type"] = "file_chunk", ["transfer_id"] = transferId,
                    ["sender"] = myName, ["sender_public_key_b64"] = myKey, ["port"] = TcpPort,
                    ["nonce"] = nonceB64, ["ciphertext"] = ctB64,
                }).ConfigureAwait(false);

                sent += read;
                var now = DateTime.UtcNow;
                if ((now - lastReportAt) >= minInterval)
                {
                    var snap = sent;
                    lastReportAt = now;
                    Dispatch(() => OnProgress?.Invoke(peerPublicKeyB64, $"Sending {filename}", snap, totalSize));
                }
            }

            // ── file_end ──────────────────────────────────────────────────────────
            await Write(new()
            {
                ["type"] = "file_end", ["transfer_id"] = transferId,
                ["sender"] = myName, ["sender_public_key_b64"] = myKey, ["port"] = TcpPort,
            }).ConfigureAwait(false);
            Dispatch(() => OnProgress?.Invoke(peerPublicKeyB64, $"Sending {filename}", totalSize, totalSize));

            // Half-close, then wait for the peer to close. A write that succeeds
            // only means Windows has the bytes: disposing now can reset the
            // connection with the end of the file still unsent, and a peer that
            // has gone away has not failed any write yet. Every version of both
            // apps reads until our end of the stream and then closes, so its
            // close is the proof that all of it was read.
            tcp.Client.Shutdown(SocketShutdown.Send);
            stall.CancelAfter(StallTimeout);
            while (await stream.ReadAsync(buf, stall.Token).ConfigureAwait(false) > 0) { }
            return (SendOutcome.Sent, null);
        }
        catch (Exception ex)
        {
            LanLogger.Warn("FileTransfer",
                $"[{transferId}] sending \"{filename}\" to {peerIP}: {ex.GetType().Name}: {ex.Message}");
            return (started ? SendOutcome.Interrupted : SendOutcome.Unreachable, null);
        }
    }

    private void Dispatch(Action action) => _post?.Invoke(action);
}
