using LanMessenger.Core.Crypto;
using LanMessenger.Core.Persistence;
using LanMessenger.Core.Protocol;
using LanMessenger.Core.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSec.Cryptography;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LanMessenger.Tests;

// A file is either delivered whole or reported as failed, and one bad file never
// affects another. The far end is a real socket on loopback; the keys are made
// here, because the app's own are the user's. Mirrors
// FileTransferServiceTests.swift.
[TestClass]
public sealed class FileTransferServiceTests
{
    private const string Ip = "10.9.8.7";

    private readonly FileTransferService _service = FileTransferService.Shared;
    private readonly Key _me = MakeKey(), _them = MakeKey();
    private string _myKey = "", _peer = "", _dir = "", _inbox = "";
    private Func<(Key, string)> _savedKeys = null!;

    // Stands in for the UI thread: work is queued by the service and run by the
    // test's own thread while it waits.
    private readonly ConcurrentQueue<Action> _ui = new();

    private readonly List<FileTransferService.IncomingFile>    _arrived = [];
    private readonly List<FileTransferService.IncomingFailure> _failures = [];
    private readonly List<(string Id, string Status, string? Reason)> _statuses = [];
    private readonly List<(string Old, string New)> _renames = [];
    private int _ended;

    private static Key MakeKey() => Key.Create(KeyAgreementAlgorithm.X25519,
        new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
    private static string Public(Key key) =>
        Convert.ToBase64String(key.PublicKey.Export(KeyBlobFormat.RawPublicKey));

    [TestInitialize]
    public void SetUp()
    {
        (_myKey, _peer) = (Public(_me), Public(_them));
        _dir   = Directory.CreateTempSubdirectory("lm-files-").FullName;
        _inbox = Path.Combine(_dir, "inbox");
        ConfigStore.Shared.Config.InboxDir = _inbox;
        ConfigStore.Shared.Config.PendingFiles.Clear();
        _savedKeys = _service.OwnKeys;
        _service.OwnKeys = () => (_me, _myKey);
        _service.SendRetryCooldown = TimeSpan.Zero;
        _service.PostTo(_ui.Enqueue);
        _service.IsBoundAddress    = (_, _) => false;
        _service.OnIncomingFile    = _arrived.Add;
        _service.OnIncomingFailed  = _failures.Add;
        _service.OnTransferEnded   = _ => _ended++;
        _service.OnOutgoingStatus  = (_, id, status, reason) => _statuses.Add((id, status, reason));
        _service.OnOutgoingRenamed = (_, o, n) => _renames.Add((o, n));
    }

    [TestCleanup]
    public void TearDown()
    {
        _service.OwnKeys = _savedKeys;
        _service.PeerPort = 54232;
        _service.SendRetryCooldown = TimeSpan.FromSeconds(15);
        _service.PostTo(null);
        _service.IsBoundAddress = null;
        _service.OnIncomingFile = null;
        _service.OnIncomingFailed = null;
        _service.OnTransferEnded = null;
        _service.OnOutgoingStatus = null;
        _service.OnOutgoingRenamed = null;
        ConfigStore.Shared.Config.InboxDir = "";
        ConfigStore.Shared.Config.PendingFiles.Clear();
        try { Directory.Delete(_dir, recursive: true); } catch { }
        _me.Dispose();
        _them.Dispose();
    }

    private void WaitUntil(string what, Func<bool> done)
    {
        var deadline = DateTime.UtcNow.AddSeconds(15);
        while (true)
        {
            while (_ui.TryDequeue(out var action)) action();
            if (done()) return;
            if (DateTime.UtcNow > deadline) Assert.Fail($"timed out waiting for {what}");
            Thread.Sleep(5);
        }
    }

    // MARK: - Receiving

    private void Start(string id, string name = "a.bin", long size = 0) =>
        _service.HandlePacket(new ValidatedFileStart(new FileStartPacket
        {
            TransferId = id, Filename = name, Size = size, Sender = "Dana", SenderPublicKeyB64 = _peer, Port = 54232,
        }, Ip));

    private void Chunk(string id, byte[] data, Key? from = null)
    {
        var (nonce, ciphertext) = SessionCrypto.EncryptForPeer(from ?? _them, _myKey, data, Encoding.UTF8.GetBytes(id));
        _service.HandlePacket(new ValidatedFileChunk(new FileChunkPacket
        {
            TransferId = id, Sender = "Dana", SenderPublicKeyB64 = _peer, Port = 54232,
            Nonce = nonce, Ciphertext = ciphertext,
        }, Ip));
    }

    private void End(string id) => _service.HandlePacket(new ValidatedFileEnd(new FileEndPacket
    {
        TransferId = id, Sender = "Dana", SenderPublicKeyB64 = _peer, Port = 54232,
    }, Ip));

    private static string NewId() => FileTransferStore.NewTransferId();

    private string[] InboxContents => Directory.Exists(_inbox)
        ? Directory.GetFileSystemEntries(_inbox).Select(p => Path.GetFileName(p)!).Order(StringComparer.Ordinal).ToArray()
        : [];

    [TestMethod]
    public void AFileThatArrivesWholeIsKept()
    {
        var id = NewId();
        var body = Enumerable.Range(0, 150_000).Select(i => (byte)i).ToArray();
        Start(id, size: body.Length);
        foreach (var part in body.Chunk(65536)) Chunk(id, part);
        End(id);
        WaitUntil("the file", () => _arrived.Count > 0);

        CollectionAssert.AreEqual(body, File.ReadAllBytes(_arrived[0].Path));
        CollectionAssert.AreEqual(new[] { "a.bin" }, InboxContents);
        Assert.AreEqual(id, _arrived[0].TransferId);
        Assert.AreEqual(1, _ended);
        Assert.AreEqual(0, _failures.Count);
    }

    [TestMethod]
    public void AFileNamedOnAMacIsSavedUnderANameWindowsAllows()
    {
        var id = NewId();
        Start(id, "Q3: what next?.pdf", 1);
        Chunk(id, [1]);
        End(id);
        WaitUntil("the file", () => _arrived.Count > 0);
        CollectionAssert.AreEqual(new[] { "Q3_ what next_.pdf" }, InboxContents);
    }

    [TestMethod]
    public void AFileThatIsCutShortIsNotDelivered()
    {
        var id = NewId();
        Start(id, size: 1000);
        Chunk(id, new byte[999]);
        End(id);
        WaitUntil("the failure", () => _failures.Count > 0);

        Assert.AreEqual(FileFailure.Incomplete, _failures[0].Reason);
        Assert.AreEqual("a.bin", _failures[0].Filename);
        Assert.AreEqual(0, _arrived.Count);
        Assert.AreEqual(0, InboxContents.Length);
        Assert.AreEqual(1, _ended);
    }

    [TestMethod]
    public void MoreDataThanAnnouncedIsNeverWritten()
    {
        var id = NewId();
        Start(id, size: 10);
        Chunk(id, new byte[10]);
        Chunk(id, new byte[1]);
        End(id);
        WaitUntil("the failure", () => _failures.Count > 0);

        Assert.AreEqual(FileFailure.Damaged, _failures[0].Reason);
        Assert.AreEqual(0, _arrived.Count);
        Assert.AreEqual(0, InboxContents.Length);
    }

    /// <summary>
    /// A write that throws, as on a full disk. It was caught and forgotten, and
    /// the file delivered with a hole in it.
    /// </summary>
    [TestMethod]
    public void AWriteErrorEndsOnlyThatTransfer()
    {
        string bad = NewId(), good = NewId();
        Start(bad, "bad.bin", 20);
        Start(good, "good.bin", 20);
        Chunk(bad, new byte[10]);
        var transfer = FileTransferStore.Shared.Incoming[new TransferKey(Ip, bad)];
        WaitUntil("the first chunk", () => transfer.BytesReceived == 10);
        transfer.TempStream!.Dispose();

        Chunk(good, new byte[10]);
        Chunk(bad, new byte[10]);
        End(bad);
        Chunk(good, new byte[10]);
        End(good);
        WaitUntil("both to finish", () => _failures.Count > 0 && _arrived.Count > 0);

        Assert.AreEqual(FileFailure.NotSaved, _failures.Single().Reason);
        Assert.AreEqual(bad, _failures.Single().TransferId);
        Assert.AreEqual(good, _arrived.Single().TransferId);
        CollectionAssert.AreEqual(new[] { "good.bin" }, InboxContents);
    }

    [TestMethod]
    public void AnInboxThatCannotBeWrittenIsReported()
    {
        File.WriteAllText(_inbox, "");   // a file where the folder should be
        _service.IsBoundAddress = (_, _) => true;
        Start(NewId(), size: 10);
        WaitUntil("the failure", () => _failures.Count > 0);
        Assert.AreEqual(FileFailure.NotSaved, _failures.Single().Reason);
    }

    [TestMethod]
    public void ALostConnectionLeavesNothingBehind()
    {
        var id = NewId();
        Start(id, size: 100);
        Chunk(id, new byte[10]);
        Assert.AreEqual(1, InboxContents.Length);
        _service.ConnectionEnded(Ip, [id]);
        WaitUntil("the failure", () => _failures.Count > 0);

        Assert.AreEqual(FileFailure.ConnectionLost, _failures[0].Reason);
        Assert.AreEqual(0, InboxContents.Length);
        Assert.AreEqual(1, _ended);
        Assert.AreEqual(0, FileTransferStore.Shared.Incoming.Count);
    }

    /// <summary>
    /// Every transfer's connection ends. For one that is complete it must not
    /// matter, even while its last chunks are still being written.
    /// </summary>
    [TestMethod]
    public void AConnectionThatEndsAfterTheFileChangesNothing()
    {
        var id = NewId();
        Start(id, size: 100);
        Chunk(id, new byte[100]);
        End(id);
        _service.ConnectionEnded(Ip, [id]);
        WaitUntil("the file", () => _arrived.Count > 0);
        Thread.Sleep(50);
        WaitUntil("anything else", () => true);
        Assert.AreEqual(0, _failures.Count);
        CollectionAssert.AreEqual(new[] { "a.bin" }, InboxContents);
    }

    /// <summary><c>file_start</c> only claims a key, and public keys are public.</summary>
    [TestMethod]
    public void AStrangerCannotFillAThreadWithFailures()
    {
        var id = NewId();
        using var stranger = MakeKey();
        Start(id, size: 100);
        Chunk(id, new byte[10], stranger);
        WaitUntil("the transfer to end", () => _ended == 1);
        Assert.AreEqual(0, _failures.Count);
        Assert.AreEqual(0, InboxContents.Length);
    }

    [TestMethod]
    public void ARepeatedStartDoesNotTruncateTheFile()
    {
        var id = NewId();
        Start(id, size: 2);
        Chunk(id, [1]);
        Start(id, size: 2);
        Chunk(id, [2]);
        End(id);
        WaitUntil("the file", () => _arrived.Count > 0);
        CollectionAssert.AreEqual(new byte[] { 1, 2 }, File.ReadAllBytes(_arrived[0].Path));
    }

    /// <summary>
    /// Each transfer is written and finished by its own thread while others
    /// start on this one, and all of them share one table.
    /// </summary>
    [TestMethod]
    public void ManyFilesAtOnceAllArrive()
    {
        var ids = Enumerable.Range(0, 200).Select(_ => NewId()).ToArray();
        foreach (var id in ids)
        {
            Start(id, id + ".bin", 2);
            Chunk(id, [1]);
            Chunk(id, [2]);
            End(id);
        }
        WaitUntil("all of them", () => _arrived.Count + _failures.Count == ids.Length);
        Assert.AreEqual(0, _failures.Count);
        CollectionAssert.AreEquivalent(ids, _arrived.Select(f => f.TransferId).ToArray());
        Assert.AreEqual(0, FileTransferStore.Shared.Incoming.Count);
    }

    /// <summary>
    /// The same table from many threads at the same moment. With a plain
    /// Dictionary entries are lost or it throws.
    /// </summary>
    [TestMethod]
    public void TheTableOfTransfersCanBeUsedFromSeveralThreads()
    {
        var store = FileTransferStore.Shared;
        var lost  = 0;
        void Work()
        {
            for (var i = 0; i < 200; i++)
            {
                var key = new TransferKey(Ip, NewId());
                if (store.BeginIncoming(key.TransferId, "a", 1, Ip, _peer, _inbox) is null
                    || !store.Incoming.ContainsKey(key)) Interlocked.Increment(ref lost);
                store.CancelIncoming(key);
            }
        }
        var threads = Enumerable.Range(0, 8).Select(_ => new Thread(() =>
        {
            try { Work(); } catch (Exception) { Interlocked.Increment(ref lost); }
        })).ToList();
        threads.ForEach(t => t.Start());
        threads.ForEach(t => t.Join());
        Assert.AreEqual(0, lost);
        Assert.AreEqual(0, store.Incoming.Count);
        Assert.AreEqual(0, InboxContents.Length);
    }

    // MARK: - Leftovers

    [TestMethod]
    public void OnlyOurOwnUnfinishedFilesAreSwept()
    {
        string old = NewId(), kept = NewId(), arriving = NewId();
        Start(arriving, size: 100);
        string[] untouched =
            ["report.part", "movie.mkv.part", $"{old}.part", $"x{old}_a.part", $"{old}_a.partial", $"{old.ToUpperInvariant()}_A.part"];
        foreach (var name in untouched.Concat([$"{old}_a b.pdf.part", $"{kept}_c.pdf.part"]))
            File.WriteAllText(Path.Combine(_inbox, name), "x");
        Directory.CreateDirectory(Path.Combine(_inbox, $"{old}_folder.part"));

        FileTransferStore.Shared.RemoveUnfinished(
            FileTransferStore.UnfinishedFiles(_inbox), new HashSet<string> { $"{kept}_c.pdf.part" });
        CollectionAssert.AreEquivalent(
            untouched.Concat([$"{kept}_c.pdf.part", $"{old}_folder.part", $"{arriving}_a.bin.part"]).ToArray(),
            InboxContents);
        FileTransferStore.Shared.CancelIncoming(new TransferKey(Ip, arriving));
        Assert.AreEqual(0, FileTransferStore.UnfinishedFiles(Path.Combine(_dir, "no such folder")).Count);
    }

    // MARK: - Sending

    /// <summary>
    /// What a peer's listener looks like to the code that sends to it. Reads to
    /// the end of the stream and closes, as both apps do; or, for each entry in
    /// <paramref name="resetAfter"/>, reads that many bytes and then vanishes the
    /// way a killed process does.
    /// </summary>
    private sealed class Peer : IDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        public ConcurrentQueue<List<JsonElement>> Connections { get; } = new();
        public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

        public Peer(params int[] resetAfter)
        {
            _listener.Start();
            _ = Task.Run(async () =>
            {
                for (var i = 0; ; i++)
                {
                    using var client = await _listener.AcceptTcpClientAsync();
                    var stream = client.GetStream();
                    var packets = new List<JsonElement>();
                    Connections.Enqueue(packets);
                    if (i < resetAfter.Length)
                    {
                        await stream.ReadExactlyAsync(new byte[resetAfter[i]]);
                        client.LingerState = new LingerOption(true, 0);
                        continue;
                    }
                    while (await FrameCodec.ReadFrameAsync(stream) is { } frame)
                        packets.Add(JsonDocument.Parse(frame).RootElement);
                }
            });
        }

        public void Dispose() => _listener.Stop();
    }

    private string MakeFile(string name, int bytes)
    {
        var path = Path.Combine(_dir, name);
        File.WriteAllBytes(path, Enumerable.Range(0, bytes).Select(i => (byte)(i * 7)).ToArray());
        return path;
    }

    private string Enqueue(string path, string address = "127.0.0.1")
    {
        var id = NewId();
        _service.Enqueue(path, id, _peer, "Dana", address);
        return id;
    }

    private static string?[] Queued =>
        ConfigStore.Shared.Config.PendingFiles.Select(f => f.TransferId).ToArray();

    private string LastStatus => _statuses.LastOrDefault().Status ?? "";

    private byte[] Contents(IEnumerable<JsonElement> packets) => packets
        .Where(p => p.GetProperty("type").GetString() == "file_chunk")
        .SelectMany(p => SessionCrypto.DecryptFromPeer(_them, _myKey,
            p.GetProperty("nonce").GetString()!, p.GetProperty("ciphertext").GetString()!,
            Encoding.UTF8.GetBytes(p.GetProperty("transfer_id").GetString()!)))
        .ToArray();

    [TestMethod]
    public void AFileGoesOutWholeUnderItsBubblesId()
    {
        using var far = new Peer();
        _service.PeerPort = far.Port;
        var path = MakeFile("a.bin", 200_000);
        string?[]? queuedWhileSending = null;
        var record = _service.OnOutgoingStatus!;
        _service.OnOutgoingStatus = (peer, id, status, reason) =>
        {
            if (status == "Sending") queuedWhileSending = Queued;
            record(peer, id, status, reason);
        };
        var sent = Enqueue(path);
        WaitUntil("the send", () => LastStatus == "Sent");

        CollectionAssert.AreEqual(new[] { "Sending", "Sent" }, _statuses.Select(s => s.Status).ToArray());
        CollectionAssert.AreEqual(new[] { sent, sent }, _statuses.Select(s => s.Id).ToArray());
        CollectionAssert.AreEqual(new[] { sent }, queuedWhileSending, "off the saved queue before it was delivered");
        Assert.AreEqual(0, Queued.Length);
        var packets = far.Connections.Single();
        Assert.AreEqual("file_start", packets[0].GetProperty("type").GetString());
        Assert.AreEqual(sent, packets[0].GetProperty("transfer_id").GetString());
        Assert.AreEqual(200_000, packets[0].GetProperty("size").GetInt64());
        Assert.AreEqual("file_end", packets[^1].GetProperty("type").GetString());
        CollectionAssert.AreEqual(File.ReadAllBytes(path), Contents(packets));
    }

    [TestMethod]
    public void AFileThatCannotBeSentDoesNotHoldUpTheNext()
    {
        using var far = new Peer();
        string gone = MakeFile("gone.bin", 10), good = MakeFile("good.bin", 10);
        // Queued while the peer is away, and deleted before they come back.
        string goneId = Enqueue(gone, ""), goodId = Enqueue(good, "");
        CollectionAssert.AreEqual(new[] { goneId, goodId }, Queued);
        File.Delete(gone);
        _service.PeerPort = far.Port;
        _service.RetryQueue(_peer, "127.0.0.1");
        WaitUntil("the second file", () => LastStatus == "Sent");

        CollectionAssert.AreEqual(new[] { goneId, goneId, goodId, goodId }, _statuses.Select(s => s.Id).ToArray());
        CollectionAssert.AreEqual(new[] { "Sending", "Failed", "Sending", "Sent" }, _statuses.Select(s => s.Status).ToArray());
        Assert.AreEqual(FileFailure.Missing, _statuses[1].Reason);
        Assert.AreEqual(0, Queued.Length);
        Assert.AreEqual(1, far.Connections.Count, "the peer must hear nothing of a file that cannot be opened");
    }

    [TestMethod]
    public void APeerThatDisconnectsMidSendGetsTheFileLater()
    {
        using var far = new Peer(100_000);
        _service.PeerPort = far.Port;
        var path = MakeFile("a.bin", 8_000_000);
        var id = Enqueue(path);
        WaitUntil("the send to be broken off", () => LastStatus == "Queued");
        CollectionAssert.AreEqual(new[] { id }, Queued);

        // Under a new id: a 2.2.5 peer still holds the first one's temp file
        // open, and drops a second transfer of the same name.
        _service.RetryQueue(_peer, "127.0.0.1");
        WaitUntil("the retry", () => LastStatus == "Sent");
        Assert.AreEqual(id, _renames.Single().Old);
        Assert.AreNotEqual(id, _renames.Single().New);
        var packets = far.Connections.Last();
        Assert.AreEqual(_renames.Single().New, packets[0].GetProperty("transfer_id").GetString());
        CollectionAssert.AreEqual(File.ReadAllBytes(path), Contents(packets));
        Assert.AreEqual(0, Queued.Length);
    }

    [TestMethod]
    public void AFileThatBreaksTheConnectionLetsTheOthersGoFirst()
    {
        using var far = new Peer(100_000);
        _service.PeerPort = far.Port;
        string first = Enqueue(MakeFile("big.bin", 8_000_000)), second = Enqueue(MakeFile("small.bin", 10));
        WaitUntil("the first to fail", () => LastStatus == "Queued");
        CollectionAssert.AreEqual(new[] { second, first }, Queued);
    }

    [TestMethod]
    public void APeerThatCannotBeReachedKeepsTheFileAndItsId()
    {
        // Port 0 rather than one nobody listens on: filtering software may accept
        // every connection itself and only then look for the other end. The test
        // PC has such a filter, and there a closed port "connects" in 1 ms.
        _service.PeerPort = 0;
        var id = Enqueue(MakeFile("a.bin", 10));
        WaitUntil("the attempt", () => LastStatus == "Queued");
        CollectionAssert.AreEqual(new[] { id }, Queued);

        using var back = new Peer();
        _service.PeerPort = back.Port;
        _service.RetryQueue(_peer, "127.0.0.1");
        WaitUntil("the retry", () => LastStatus == "Sent");
        Assert.AreEqual(0, _renames.Count);
        Assert.AreEqual(id, back.Connections.Single()[0].GetProperty("transfer_id").GetString());
    }

    /// <summary>
    /// The connection was lost after the last byte, and the receipt came by
    /// another one.
    /// </summary>
    [TestMethod]
    public void AFileThePeerConfirmedIsNotSentTwice()
    {
        using var far = new Peer();
        _service.PeerPort = far.Port;
        var id = Enqueue(MakeFile("a.bin", 10), "");
        HistoryStore.Shared.Append(new MessageEntry { Text = "__FILE__:a.bin", MessageId = id, Status = "Delivered" }, _peer);
        _service.RetryQueue(_peer, "127.0.0.1");
        Assert.AreEqual(0, Queued.Length);
        Assert.AreEqual(0, _statuses.Count);
        Assert.AreEqual(0, far.Connections.Count);
        HistoryStore.Shared.Delete(_peer);
    }

    [TestMethod]
    public void ADeletedFileIsNotSent()
    {
        using var far = new Peer();
        _service.PeerPort = far.Port;
        string deleted = Enqueue(MakeFile("a.bin", 10), ""), kept = Enqueue(MakeFile("b.bin", 10), "");
        _service.CancelOutgoing(deleted);
        _service.RetryQueue(_peer, "127.0.0.1");
        WaitUntil("the other file", () => LastStatus == "Sent");
        Assert.AreEqual(kept, far.Connections.Single()[0].GetProperty("transfer_id").GetString());
    }

    [TestMethod]
    public void DeletingAFileOnItsWayBreaksItOff()
    {
        using var far = new Peer();
        _service.PeerPort = far.Port;
        string deleted = Enqueue(MakeFile("a.bin", 200_000), ""), kept = Enqueue(MakeFile("b.bin", 10), "");
        var record = _service.OnOutgoingStatus!;
        _service.OnOutgoingStatus = (peer, id, status, reason) =>
        {
            record(peer, id, status, reason);
            if (id == deleted) _service.CancelOutgoing(id);
        };
        _service.RetryQueue(_peer, "127.0.0.1");
        WaitUntil("the other file", () => LastStatus == "Sent");

        CollectionAssert.AreEqual(new[] { deleted, kept, kept }, _statuses.Select(s => s.Id).ToArray(),
                                  "nothing more is said about it");
        Assert.AreEqual(0, Queued.Length);
        CollectionAssert.AreEqual(new[] { "file_start" },
            far.Connections.First().Select(p => p.GetProperty("type").GetString()).ToArray(),
            "the peer must not be left with a file it takes for whole");
    }

    // MARK: - What can be sent at all

    private static string? Reason(string path)
    {
        try { OutgoingFile.Open(path).Dispose(); return null; }
        catch (OutgoingFile.UnsendableException ex) { return ex.Message; }
    }

    [TestMethod]
    public void WhatCannotBeSentSaysWhy()
    {
        foreach (var (path, reason) in new (string, string?)[]
        {
            (MakeFile("a.bin", 0), null),
            (Path.Combine(_dir, "nothing"), FileFailure.Missing),
            (Path.Combine(_dir, "no", "such", "folder"), FileFailure.Missing),
            (_dir, FileFailure.Folder),
        })
        {
            Assert.AreEqual(reason, OutgoingFile.Problem(path), path);
            Assert.AreEqual(reason, Reason(path), path);
        }
    }

    [TestMethod]
    public void TheSizeLimitIsExactlyWhatAPeerAccepts()
    {
        var path = MakeFile("big.bin", 0);
        void Resize(long size) { using var f = File.OpenWrite(path); f.SetLength(size); }
        Resize(2_147_483_648);
        Assert.IsNull(OutgoingFile.Problem(path));
        Assert.IsNull(Reason(path));
        Resize(2_147_483_649);
        Assert.AreEqual(FileFailure.TooLarge, OutgoingFile.Problem(path));
        Assert.AreEqual(FileFailure.TooLarge, Reason(path));
    }

    /// <summary>
    /// Word keeps a document open for writing and lets others read it.
    /// <c>File.OpenRead</c> does not allow the first and so could not use the
    /// second.
    /// </summary>
    [TestMethod]
    public void ADocumentOpenInWordCanBeSentAndALockedOneSaysSo()
    {
        var path = MakeFile("a.docx", 10);
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.Read))
            Assert.IsNull(Reason(path));
        using (new FileStream(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.AreEqual(FileFailure.InUse, Reason(path));
    }
}
