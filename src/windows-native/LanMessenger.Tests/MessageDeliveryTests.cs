using LanMessenger.Core.Crypto;
using LanMessenger.Core.Networking;
using LanMessenger.Core.Persistence;
using LanMessenger.Core.Protocol;
using LanMessenger.Core.Services;
using LanMessenger.UI;
using LanMessenger.UI.Chat;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using NSec.Cryptography;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace LanMessenger.Tests;

/// <summary>
/// The promises the outbox makes: a message is never silently lost, brought
/// back, or shown with a status it does not have. Mirrors
/// MessageDeliveryTests.swift.
/// </summary>
public abstract class DeliveryTestCase
{
    /// One connection the service opened, answered by the test.
    protected sealed record Attempt(string IP, Func<Task<byte[]?>> Frame, TaskCompletionSource<bool> Done);

    protected sealed class FakeRelay : IRelayMailbox
    {
        private int _running;
        public int MostAtOnce;
        public string? Endpoint { get; set; } = "https://relay.example/";
        /// Used up first to last; Stored and tracked after that.
        public ConcurrentQueue<RelayStoreOutcome> Outcomes { get; } = new();
        public ConcurrentQueue<RelayStoreRequest> Stored { get; } = new();
        public ConcurrentQueue<(RelayRecordRef Ref, bool Readable)> Deleted { get; } = new();
        public Exception? Throws;

        public async Task<RelayStoreOutcome> StoreAsync(RelayStoreRequest request)
        {
            MostAtOnce = Math.Max(MostAtOnce, Interlocked.Increment(ref _running));
            Stored.Enqueue(request);
            await Task.Delay(5);
            Interlocked.Decrement(ref _running);
            if (Throws is { } ex) { Throws = null; throw ex; }
            return Outcomes.TryDequeue(out var o) ? o : new(RelayStoreResult.Stored, Tracked: true);
        }

        public Task DeleteAsync(RelayRecordRef record, bool readable)
        {
            Deleted.Enqueue((record, readable));
            return Task.CompletedTask;
        }
    }

    protected static MessagingService Service => MessagingService.Shared;
    protected Key PeerPrivate = null!;
    protected string Peer = "";
    protected FakeRelay Relay = null!;
    protected readonly List<Attempt> Attempts = [];
    /// "" is a peer that is not on the LAN.
    protected string Address = "10.9.8.7";

    // The UI thread: what the service dispatches runs only while a test waits.
    private readonly ConcurrentQueue<Action> _ui = new();
    private Action _restore = () => { };

    [TestInitialize]
    public void SetUp()
    {
        PeerPrivate = Key.Create(KeyAgreementAlgorithm.X25519,
            new KeyCreationParameters { ExportPolicy = KeyExportPolicies.AllowPlaintextExport });
        Peer = Convert.ToBase64String(PeerPrivate.PublicKey.Export(KeyBlobFormat.RawPublicKey));
        Relay = new FakeRelay();
        var s = Service;
        var (route, transport, relay, expiry) = (s.Route, s.Transport, s.Relay, s.TypingExpiry);
        var (bound, typing, path) = (s.IsBoundAddress, s.OnTypingUpdate, s.OnDeliveryPathUpdate);
        _restore = () =>
        {
            (s.Route, s.Transport, s.Relay, s.TypingExpiry) = (route, transport, relay, expiry);
            (s.IsBoundAddress, s.OnTypingUpdate, s.OnDeliveryPathUpdate) = (bound, typing, path);
            s.SetDispatcher(null);
        };
        s.IsBoundAddress = null;
        s.Relay = Relay;
        s.SetDispatcher(_ui.Enqueue);
        s.Route = key => key == Peer ? new(Address, "mailbox") : new("", null);
        s.Transport = (ip, frame, _) =>
        {
            var done = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            _ui.Enqueue(() => Attempts.Add(new Attempt(ip, frame, done)));
            return done.Task;
        };
        Pending.Clear();
        Controls.Clear();
    }

    [TestCleanup]
    public void TearDown()
    {
        Pass(30);   // let a running upload finish, or it carries on into the next test
        _restore();
        HistoryStore.Shared.Delete(Peer);
        Pending.Clear();
        Controls.Clear();
    }

    // MARK: - Helpers

    protected static List<PendingMessageConfig> Pending  => ConfigStore.Shared.Config.PendingMessages;
    protected static List<PendingControlConfig> Controls => ConfigStore.Shared.Config.PendingControls;
    protected List<MessageEntry> History => HistoryStore.Shared.Entries(Peer);

    protected void Eventually(string what, Func<bool> condition)
    {
        var until = DateTime.UtcNow.AddSeconds(5);
        while (true)
        {
            while (_ui.TryDequeue(out var action)) action();
            if (condition()) return;
            if (DateTime.UtcNow > until) Assert.Fail($"never happened: {what}");
            Thread.Sleep(2);
        }
    }

    protected void Pass(int ms)
    {
        var until = DateTime.UtcNow.AddMilliseconds(ms);
        Eventually("time passing", () => DateTime.UtcNow > until);
    }

    protected Attempt AttemptNumber(int n)
    {
        Eventually($"attempt {n}", () => Attempts.Count >= n);
        return Attempts[n - 1];
    }

    protected byte[]? Frame(Attempt attempt)
    {
        var frame = attempt.Frame();
        Eventually("a frame", () => frame.IsCompleted);
        return frame.Result;
    }

    protected void Answer(Attempt attempt, bool success, Func<bool> then)
    {
        attempt.Done.SetResult(success);
        Eventually("the answer taking effect", then);
    }

    protected Dictionary<string, JsonElement> Packet(Attempt attempt) =>
        JsonSerializer.Deserialize<Dictionary<string, JsonElement>>(Frame(attempt)!.AsSpan(4))!;

    /// Read as the peer would.
    protected string Opened(string nonce, string ciphertext, string id) =>
        Encoding.UTF8.GetString(SessionCrypto.DecryptFromPeer(
            PeerPrivate, KeyManager.Shared.PublicKeyB64, nonce, ciphertext, Encoding.UTF8.GetBytes(id)));

    protected string TextOf(Dictionary<string, JsonElement> packet) => Opened(
        packet["nonce"].GetString()!, packet["ciphertext"].GetString()!, packet["message_id"].GetString()!);

    protected RelayPendingMessage Record(string text, string id, string? record = null, RelayReply? quote = null, string? quotedFor = null)
    {
        var (nonce, ciphertext) = SessionCrypto.EncryptForPeer(PeerPrivate, KeyManager.Shared.PublicKeyB64,
            Encoding.UTF8.GetBytes(text), Encoding.UTF8.GetBytes(id));
        (string? N, string? C) sealedQuote = quote is null ? (null, null)
            : SessionCrypto.EncryptForPeer(PeerPrivate, KeyManager.Shared.PublicKeyB64,
                JsonSerializer.SerializeToUtf8Bytes(quote), RelayReply.AadFor(quotedFor ?? id));
        return new RelayPendingMessage
        {
            MessageId = id, CiphertextB64 = ciphertext, NonceB64 = nonce, SenderUsername = "Mac",
            SenderPublicKeyB64 = Peer, Timestamp = 100, Record = record,
            ReplyNonceB64 = sealedQuote.N, ReplyB64 = sealedQuote.C,
        };
    }

    protected void ReceiveOverLan(string text, string id, string type = "text", double at = 100)
    {
        var r = Record(text, id);
        var pkt = new TextPacket
        {
            Type = type, MessageId = id, Timestamp = at, Sender = "Mac", SenderPublicKeyB64 = Peer,
            Port = 54232, Nonce = r.NonceB64, Ciphertext = r.CiphertextB64,
        };
        Service.HandlePacket(type == "text" ? new ValidatedText(pkt, "10.9.8.7") : new ValidatedEdit(pkt, "10.9.8.7"));
    }

    protected void ReceiveClaim(string type, string id)
    {
        var pkt = new ReceiptPacket { Type = type, MessageId = id, Sender = "Mac", SenderPublicKeyB64 = Peer, Port = 54232 };
        Service.HandlePacket(type == "delete_message"
            ? new ValidatedDelete(pkt, "10.9.8.7") : new ValidatedReceipt(pkt, "10.9.8.7"));
    }

    protected static string NewId() => RelayControlEnvelope.NewRecordId();
}

// MARK: - Sending

[TestClass]
public class OutboxTests : DeliveryTestCase
{
    [TestMethod]
    public void AMessageIsSavedBeforeItsFirstAttempt()
    {
        Service.SendText("hello", Peer);
        Assert.AreEqual("hello", Pending.Single().Text, "quitting now must not lose it");
        Assert.AreEqual(MessageStatus.Sending, History.Last().Status);

        var first = AttemptNumber(1);
        Assert.AreEqual("hello", TextOf(Packet(first)));
        Answer(first, true, () => Pending.Count == 0);
        Assert.AreEqual(MessageStatus.Sent, History.Last().Status);
    }

    [TestMethod]
    public void AMessageDeletedWhileSendingIsNeverWritten()
    {
        Service.SendText("regret", Peer);
        var id = Pending.Single().MessageId;
        var first = AttemptNumber(1);
        Service.SendDeleteMessage(id, Peer);
        Assert.IsNull(Frame(first), "the connection was still being made");
        first.Done.SetResult(false);

        var second = AttemptNumber(2);
        var sent = Packet(second);
        Assert.AreEqual("delete_message", sent["type"].GetString());
        Assert.AreEqual(id, sent["message_id"].GetString());
        Answer(second, true, () => Controls.Count == 0);
    }

    [TestMethod]
    public void AMessageEditedWhileSendingGoesOutAsEdited()
    {
        Service.SendText("teh", Peer);
        var id = Pending.Single().MessageId;
        var first = AttemptNumber(1);
        Service.SendEditMessage(id, "the", Peer, 50);
        Assert.AreEqual("the", TextOf(Packet(first)));
        first.Done.SetResult(true);

        // And as an edit, in case an attempt that seemed to fail had arrived.
        var edit = Packet(AttemptNumber(2));
        Assert.AreEqual("edit_message", edit["type"].GetString());
        Assert.AreEqual(id, edit["message_id"].GetString());
        Assert.AreEqual(50, edit["timestamp"].GetDouble());
        Assert.AreEqual("the", TextOf(edit));
    }

    [TestMethod]
    public void MessagesGoOutInOrderOneAtATime()
    {
        string[] words = ["one", "two", "three"];
        foreach (var word in words) Service.SendText(word, Peer);
        Service.DeliverPending(Peer);   // a beacon in the middle
        var sent = new List<string>();
        for (var i = 1; i <= 3; i++)
        {
            var attempt = AttemptNumber(i);
            Pass(20);
            Assert.AreEqual(i, Attempts.Count, "never two connections to one peer");
            sent.Add(TextOf(Packet(attempt)));
            attempt.Done.SetResult(true);
        }
        Eventually("all sent", () => Pending.Count == 0);
        CollectionAssert.AreEqual(words, sent);
        Assert.AreEqual(3, Attempts.Count);
    }

    [TestMethod]
    public void AFailedSendIsQueuedAndRetriedInOrder()
    {
        Service.SendText("one", Peer);
        Service.SendText("two", Peer);
        Answer(AttemptNumber(1), false, () => History.All(e => e.Status == MessageStatus.Queued));
        Service.DeliverPending(Peer);
        Pass(20);
        Assert.AreEqual(1, Attempts.Count,
            "the second must not overtake the first, and a failing peer is left alone for 10 s");
        Service.DeliverPending(Peer, immediately: true);
        Assert.AreEqual("one", TextOf(Packet(AttemptNumber(2))));
    }

    /// A file has its own connection and its own queue, and may be half way
    /// across when a text to the same peer fails.
    [TestMethod]
    public void AFailedTextLeavesAFileThatIsStillSendingAlone()
    {
        HistoryStore.Shared.Append(new MessageEntry
        {
            Sender = "me", Text = @"__FILE__:C:\film.mov", Timestamp = 1, MessageId = NewId(), Status = MessageStatus.Sending,
        }, Peer);
        Service.SendText("did it arrive?", Peer);
        Answer(AttemptNumber(1), false, () => History.Last().Status == MessageStatus.Queued);
        CollectionAssert.AreEqual(new[] { MessageStatus.Sending, MessageStatus.Queued },
                                  History.Select(e => e.Status).ToArray());
    }

    [TestMethod]
    public void NothingIsDialledForAPeerThatIsNotOnTheLan()
    {
        Address = "";
        Service.SendText("later", Peer);
        Pass(20);
        Assert.AreEqual(0, Attempts.Count);
        Assert.AreEqual(MessageStatus.Queued, History.Last().Status);
        Assert.AreEqual(1, Pending.Count);
    }

    [TestMethod]
    public void AnUnusableKeyFailsAtOnceAndQueuesNothing()
    {
        var zero = Convert.ToBase64String(new byte[32]);   // no shared secret exists
        try
        {
            Service.SendText("x", zero);
            Assert.AreEqual(MessageStatus.Failed, HistoryStore.Shared.Entries(zero).Last().Status);
            Assert.AreEqual(0, Pending.Count);
        }
        finally { HistoryStore.Shared.Delete(zero); }
    }

    [TestMethod]
    public void AnUndeliveredChangeIsKeptAcrossARestart()
    {
        var id = NewId();
        Service.SendEditMessage(id, "v2", Peer, 10);
        Service.SendEditMessage(id, "v3", Peer, 20);
        AttemptNumber(1).Done.SetResult(false);
        Pass(20);
        Assert.AreEqual("v3", Controls.Single().Text, "only the last change matters");

        var loaded = JsonSerializer.Deserialize<AppConfig>(JsonSerializer.Serialize(ConfigStore.Shared.Config))!;
        Assert.AreEqual(id, loaded.PendingControls.Single().Target);
        Assert.AreEqual(Controls.Single().RecordId, loaded.PendingControls.Single().RecordId);

        Service.SendDeleteMessage(id, Peer);
        Assert.AreEqual("delete", Controls.Single().Op);
    }

    [TestMethod]
    public void AConfigFromAnOlderVersionStillLoads()
    {
        var config = JsonSerializer.Deserialize<AppConfig>("""
            {"username":"Dave","pending_messages":[{"message_id":"a","peer_public_key_b64":"k",
             "peer_username":"Mac","text":"hi","timestamp":5,"relay_stored":true}]}
            """)!;
        Assert.IsTrue(config.PendingMessages.Single().RelayStored);
        Assert.IsNull(config.PendingMessages.Single().RelayCopy);
        Assert.IsNull(config.PendingMessages.Single().ReplyToMessageId);
        Assert.AreEqual(0, config.PendingControls.Count);
    }

    /// Older versions queued a message only after its first attempt failed, so
    /// one that was "Sending" when they quit was never sent and never said so.
    [TestMethod]
    public void ALaunchSettlesWhatWasStillSending()
    {
        Service.SendText("saved", Peer);
        HistoryStore.Shared.Append(new MessageEntry
        {
            Sender = "me", Text = "lost", Timestamp = 1, MessageId = NewId(), Status = MessageStatus.Sending,
        }, Peer);
        Service.ResumeOutbox();
        CollectionAssert.AreEqual(new[] { MessageStatus.Queued, MessageStatus.Failed },
                                  History.Select(e => e.Status).ToArray());
    }

    [TestMethod]
    public void AReadReceiptWaitsForItsSender()
    {
        var id = NewId();
        ReceiveOverLan("read me", id);
        AttemptNumber(1);   // the delivery receipt
        Address = "";
        Service.SendReadReceipts([id], Peer);
        Pass(20);
        Assert.AreEqual(1, Attempts.Count);
        Assert.AreEqual(id, HistoryStore.Shared.FirstOwedReadReceipt(Peer));

        Address = "10.9.8.7";
        Service.DeliverPending(Peer);
        var receipt = AttemptNumber(2);
        var sent = Packet(receipt);
        Assert.AreEqual("read_receipt", sent["type"].GetString());
        Assert.AreEqual(id, sent["message_id"].GetString());
        Answer(receipt, true, () => HistoryStore.Shared.FirstOwedReadReceipt(Peer) is null);
        Service.DeliverPending(Peer);
        Pass(20);
        Assert.AreEqual(2, Attempts.Count);
    }

    [TestMethod]
    public void AQueuedReplyKeepsItsQuote()
    {
        var original = new MessageEntry { Sender = "Mac", Text = "lunch?", Incoming = true, MessageId = NewId() };
        Service.SendText("yes", Peer, original);
        Answer(AttemptNumber(1), false, () => History.Last().Status == MessageStatus.Queued);
        Service.DeliverPending(Peer, immediately: true);
        var sent = Packet(AttemptNumber(2));
        Assert.AreEqual(original.MessageId, sent["reply_to_message_id"].GetString());
        Assert.AreEqual("lunch?", sent["reply_to_preview"].GetString());
        Assert.AreEqual("Mac", sent["reply_to_sender"].GetString());
    }
}

// MARK: - Relay

[TestClass]
public class RelayOutboxTests : DeliveryTestCase
{
    [TestInitialize]
    public void Offline() => Address = "";

    private void SendAndStore(string text = "hi")
    {
        Service.SendText(text, Peer);
        Eventually("stored", () => Pending.Single().RelayStored);
    }

    private static void Age(TimeSpan by)
    {
        foreach (var m in Pending)
        {
            m.Timestamp -= by.TotalSeconds;
            if (m.RelayCopy is not null) m.RelayCopy.At -= by.TotalSeconds;
        }
    }

    [TestMethod]
    public void ARelayedMessageStaysPendingUntilItsReceipt()
    {
        SendAndStore();
        Assert.AreEqual("relay", History.Last().DeliveryPath);
        var upload = Relay.Stored.Single();
        Assert.AreEqual("hi", Opened(upload.NonceB64, upload.CiphertextB64, upload.MessageId));

        Service.PumpRelay();
        Pass(30);
        Assert.AreEqual(1, Relay.Stored.Count, "not uploaded again while it is there");

        ReceiveClaim("sent_receipt", upload.MessageId);
        Assert.AreEqual(0, Pending.Count);
        Assert.AreEqual(MessageStatus.Delivered, History.Last().Status);
    }

    [TestMethod]
    public void UploadsAreMadeOneAtATimeInOrder()
    {
        for (var i = 0; i < 5; i++) Service.SendText($"{i}", Peer);
        Eventually("all stored", () => Pending.All(m => m.RelayStored));
        CollectionAssert.AreEqual(Pending.Select(m => m.MessageId).ToArray(),
                                  Relay.Stored.Select(r => r.MessageId).ToArray());
        Assert.AreEqual(1, Relay.MostAtOnce, "older Workers lose messages posted together");
    }

    [TestMethod]
    public void AnExpiredCopyIsPostedAgainOnceAndSaysSo()
    {
        var badge = new List<bool>();
        Service.OnDeliveryPathUpdate = (_, on) => badge.Add(on);
        SendAndStore();
        Age(TimeSpan.FromHours(73));
        Service.PumpRelay();
        Eventually("stored again", () => Relay.Stored.Count == 2 && Pending.Single().RelayStored);
        CollectionAssert.AreEqual(new[] { true, false, true }, badge);
        Assert.AreEqual(1, Relay.Stored.Select(r => r.MessageId).Distinct().Count(), "same id, so nobody sees it twice");
    }

    /// An older Worker cannot say whether the first copy was collected, so
    /// posting again could bring back a message its reader has deleted.
    [TestMethod]
    public void AnExpiredCopyIsNotPostedAgainToAnOlderWorker()
    {
        Relay.Outcomes.Enqueue(new(RelayStoreResult.Stored, Tracked: false));
        SendAndStore();
        Age(TimeSpan.FromHours(73));
        Service.PumpRelay();
        Pass(30);
        Assert.AreEqual(1, Relay.Stored.Count);
        Assert.IsNull(History.Last().DeliveryPath, "it is not on the relay any more");
        Assert.AreEqual(1, Pending.Count, "still delivered when both are on the LAN");
    }

    [TestMethod]
    public void RepostingStopsAfterThirtyDays()
    {
        SendAndStore();
        Age(TimeSpan.FromDays(31));
        Service.PumpRelay();
        Pass(30);
        Assert.AreEqual(1, Relay.Stored.Count);
        Assert.AreEqual(1, Pending.Count);
    }

    [TestMethod]
    public void AnotherRelayGetsItsOwnCopy()
    {
        SendAndStore();
        Relay.Endpoint = "https://other.example/";
        Service.PumpRelay();
        Eventually("stored there", () => Pending.Single().RelayCopy?.Url == "https://other.example/");
        Assert.AreEqual(2, Relay.Stored.Count);
    }

    [TestMethod]
    public void ACollectedMessageIsDoneWith()
    {
        Relay.Outcomes.Enqueue(new(RelayStoreResult.Collected));
        Service.SendText("hi", Peer);
        Eventually("settled", () => Pending.Count == 0);
        Assert.AreEqual(MessageStatus.Sent, History.Last().Status, "the relay's word is not a receipt");
    }

    [TestMethod]
    public void AFullMailboxIsNotCalledViaRelayAndIsRetriedLater()
    {
        Relay.Outcomes.Enqueue(new(RelayStoreResult.Full));
        Service.SendText("hi", Peer);
        Pass(50);
        Service.PumpRelay();
        Pass(30);
        Assert.AreEqual(1, Relay.Stored.Count, "backs off");
        Assert.IsNull(History.Last().DeliveryPath);
        Assert.AreEqual(1, Pending.Count);
    }

    /// An address without https:// used to throw where nothing caught it, and
    /// everything being uploaded stayed marked as in flight until a restart.
    [TestMethod]
    public void AnUploadThatThrowsDoesNotBlockTheNext()
    {
        Relay.Throws = new UriFormatException("no scheme");
        Service.SendText("hi", Peer);
        Pass(50);
        Assert.IsFalse(Pending.Single().RelayStored);
        Relay.Endpoint = "https://fixed.example/";
        Service.PumpRelay();
        Eventually("stored", () => Pending.Single().RelayStored);
    }

    [TestMethod]
    public void AChangeIsUploadedOnlyAfterItsMessage()
    {
        Relay.Outcomes.Enqueue(new(RelayStoreResult.Unavailable));
        Service.SendText("teh", Peer);
        var id = Pending.Single().MessageId;
        Pass(50);
        Service.SendEditMessage(id, "the", Peer, 50);
        Pass(50);
        Assert.AreEqual(id, Relay.Stored.Single().MessageId, "the edit would find nothing to change");

        Relay.Endpoint = "https://other.example/";   // forgets the back-off
        Service.PumpRelay();
        Eventually("both stored", () => Controls.Single().RelayStored);
        CollectionAssert.AreEqual(new[] { id, id, Controls.Single().RecordId },
                                  Relay.Stored.Select(r => r.MessageId).ToArray());
        var edit = Relay.Stored.Last();
        var envelope = RelayControlEnvelope.Decode(Opened(edit.NonceB64, edit.CiphertextB64, edit.MessageId))!;
        Assert.AreEqual(RelayControlOp.Edit, envelope.Op);
        Assert.AreEqual(id, envelope.Target);
        Assert.AreEqual(1, Controls.Count, "kept until the LAN has it: a relay copy can expire");
    }

    [TestMethod]
    public void ARelayedReplyCarriesAnEncryptedQuote()
    {
        var original = new MessageEntry { Sender = "Mac", Text = "lunch?", Incoming = true, MessageId = NewId() };
        Service.SendText("yes", Peer, original);
        Eventually("stored", () => Relay.Stored.Count == 1);
        var upload = Relay.Stored.Single();
        Assert.AreEqual("yes", Opened(upload.NonceB64, upload.CiphertextB64, upload.MessageId),
                        "older clients read the message as before");
        // The key names macOS reads and writes.
        var quote = JsonSerializer.Deserialize<Dictionary<string, string>>(
            Opened(upload.ReplyNonceB64!, upload.ReplyB64!, "reply:" + upload.MessageId))!;
        Assert.AreEqual(original.MessageId, quote["reply_to_message_id"]);
        Assert.AreEqual("lunch?", quote["reply_to_preview"]);
        Assert.AreEqual("Mac", quote["reply_to_sender"]);
    }

    [TestMethod]
    public void AReceivedQuoteIsShownAndABadOneCostsNothing()
    {
        var quote = new RelayReply(NewId(), "lunch?", "me");
        var (good, bad) = (NewId(), NewId());
        Service.HandleRelayMessage(Record("yes", good, quote: quote), "");
        Service.HandleRelayMessage(Record("yes", bad, quote: quote, quotedFor: good), "");
        CollectionAssert.AreEqual(new[] { "yes", "yes" }, History.Select(e => e.Text).ToArray());
        CollectionAssert.AreEqual(new[] { "lunch?", null }, History.Select(e => e.ReplyToPreview).ToArray());
    }

    /// What arrives by relay is bound by the same rules as a LAN packet.
    [TestMethod]
    public void ARelayedMessageCannotPoseAsARecord()
    {
        foreach (var quoted in new[] { NewId(), "../../x" })
            Service.HandleRelayMessage(Record("__FILE__:C:\\secret.txt", NewId(),
                quote: new RelayReply(quoted, "__REMOTE__:{}", new string('a', 5000))), "");
        CollectionAssert.AreEqual(new[] { " __FILE__:C:\\secret.txt", " __FILE__:C:\\secret.txt" },
            History.Select(e => e.Text).ToArray());
        CollectionAssert.AreEqual(new[] { " __REMOTE__:{}", null }, History.Select(e => e.ReplyToPreview).ToArray(),
            "a quote names a message or is dropped");
        Assert.IsTrue(History.First().ReplyToSender!.Length < 5000);
    }
}

// MARK: - Receiving

[TestClass]
public class DuplicateDeliveryTests : DeliveryTestCase
{
    [TestMethod]
    public void ADeletedMessageDoesNotComeBack()
    {
        var id = NewId();
        ReceiveOverLan("once", id);
        HistoryStore.Shared.RemoveEntry(History.Single(), Peer);
        ReceiveOverLan("once", id);
        Service.HandleRelayMessage(Record("once", id), "");
        Assert.AreEqual(0, History.Count);
    }

    [TestMethod]
    public void ADeletedConversationDoesNotComeBack()
    {
        var id = NewId();
        ReceiveOverLan("once", id);
        AttemptNumber(1);
        HistoryStore.Shared.Delete(Peer);
        Service.HandleRelayMessage(Record("once", id), Address);
        Assert.AreEqual(0, History.Count);
        Assert.AreEqual("sent_receipt", Packet(AttemptNumber(2))["type"].GetString(),
                        "its sender is still holding it, waiting for this");
    }

    [TestMethod]
    public void AMessageThatFellOffTheHistoryCapDoesNotComeBack()
    {
        var id = NewId();
        ReceiveOverLan("oldest", id);
        for (var i = 0; i < 200; i++)
            HistoryStore.Shared.Append(new MessageEntry { Sender = "me", Text = $"{i}", MessageId = NewId(), Status = "Sent" }, Peer);
        ReceiveOverLan("oldest", id);
        Assert.IsFalse(History.Any(e => e.MessageId == id));
    }

    [TestMethod]
    public void AMessageWithdrawnBeforeItArrivesIsNotShown()
    {
        var id = NewId();
        ReceiveClaim("delete_message", id);
        ReceiveOverLan("too late", id);
        Assert.AreEqual(0, History.Count);
    }

    [TestMethod]
    public void TheLedgerIsBoundedPerPeerAndSaved()
    {
        var path = TestIsolation.ScratchPath($"ledger-{Guid.NewGuid():N}.json");
        try
        {
            var ledger = new DeliveredLedger(path);
            ledger.Record(["quiet"], "a");
            ledger.Record(Enumerable.Range(0, DeliveredLedger.MaxPerPeer + 1).Select(i => $"{i}"), "b");
            var reloaded = new DeliveredLedger(path);
            Assert.IsTrue(reloaded.Contains("quiet", "a"), "one contact cannot push out another's");
            Assert.IsFalse(reloaded.Contains("0", "b"));
            Assert.IsTrue(reloaded.Contains("1", "b"));
            Assert.IsFalse(reloaded.Contains("1", "a"));
        }
        finally { File.Delete(path); }
    }

    [TestMethod]
    public void ARecordIsDeletedOnlyByItsOwnName()
    {
        var id = NewId();
        Service.HandleRelayMessage(Record("hi", id, record: "abc"), "");
        // Junk under the same id must not be taken for the message.
        Service.HandleRelayMessage(new RelayPendingMessage
        {
            MessageId = id, CiphertextB64 = Convert.ToBase64String(new byte[40]), NonceB64 = Convert.ToBase64String(new byte[12]),
            SenderPublicKeyB64 = Peer, Timestamp = 1, Record = "def",
        }, "");
        Eventually("both deleted", () => Relay.Deleted.Count == 2);
        CollectionAssert.AreEquivalent(
            new[] { (new RelayRecordRef(id, "abc"), true), (new RelayRecordRef(id, "def"), false) }, Relay.Deleted.ToArray());
        Assert.AreEqual("hi", History.Single().Text);
    }

    [TestMethod]
    public void AnOlderEditDoesNotReplaceANewerOne()
    {
        var id = NewId();
        ReceiveOverLan("v1", id);
        ReceiveOverLan("v3", id, "edit_message", 300);
        ReceiveOverLan("v2", id, "edit_message", 200);
        ReceiveOverLan("nan", id, "edit_message", double.NaN);
        Assert.AreEqual("v3", History.Single().Text);
        Assert.AreEqual(300, History.Single().EditedAt);
    }

    [TestMethod]
    public void TypingEndsByItself()
    {
        var states = new List<bool>();
        Service.TypingExpiry = TimeSpan.FromMilliseconds(50);
        Service.OnTypingUpdate = (_, _, active) => states.Add(active);
        Service.HandlePacket(new ValidatedTyping(new TypingPacket
        {
            Type = "typing", Active = true, Sender = "Mac", SenderPublicKeyB64 = Peer, Port = 54232,
        }, "10.9.8.7"));
        Eventually("shown", () => states.Count == 1);
        Eventually("expired", () => states.Count == 2);
        CollectionAssert.AreEqual(new[] { true, false }, states);
    }
}

// MARK: - The app model's parts

[TestClass]
public class PeerUpdateTests
{
    /// "Stopped typing" went to whichever chat was open when it was sent.
    [TestMethod]
    public void StoppedTypingGoesToTheChatItStartedIn()
    {
        var sent = new List<(bool, string)>();
        var typing = new TypingNotifier((active, peer) => sent.Add((active, peer)));
        typing.Update(true, "alice");
        typing.Update(false, "bob");    // the idle timer, after a switch
        typing.Update(false, "bob");    // and nothing is left to say
        typing.Update(true, "bob");
        typing.Update(true, "alice");   // straight on typing in another chat
        typing.Update(false, null);
        CollectionAssert.AreEqual(new[]
        {
            (true, "alice"), (false, "alice"), (true, "bob"), (false, "bob"), (true, "alice"), (false, "alice"),
        }, sent);
    }

    [TestMethod]
    public void ABeaconFromTheSameAddressUpdatesNameAndCapabilities()
    {
        var peer = new PeerInfo { IP = "10.0.0.5", Username = "User", Port = 54232, PublicKeyB64 = "k" };
        var now = DateTime.UtcNow;
        Assert.IsTrue(peer.ApplyHeartbeat("Mac", 54232, ["remote-desktop-v1"], ["10.0.0.5", "10.0.0.6"], now));
        Assert.AreEqual("Mac", peer.Username);
        Assert.IsTrue(peer.SupportsRemoteDesktop);
        CollectionAssert.AreEqual(new[] { "10.0.0.5", "10.0.0.6" }, peer.KnownIPs);
        Assert.IsFalse(peer.ApplyHeartbeat("Mac", 54232, ["remote-desktop-v1"], ["10.0.0.5"], now),
                       "a beacon every 1.5 s must not redraw the window");
        peer.Presence = PeerPresence.Offline;
        Assert.IsTrue(peer.ApplyHeartbeat("Mac", 54232, ["remote-desktop-v1"], ["10.0.0.5"], now));
        Assert.IsTrue(peer.IsOnline);
    }
}

// MARK: - What the relay says

[TestClass]
public class RelayClientTests
{
    private static readonly string Key = Convert.ToBase64String(Enumerable.Repeat((byte)9, 32).ToArray());
    private static string Id(char digit) => new(digit, 32);

    private static string Item(char digit, string extra = "") =>
        $$"""{"message_id":"{{Id(digit)}}","ciphertext_b64":"AAAA","nonce_b64":"BBBB","sender_username":"Mac","sender_public_key_b64":"{{Key}}","timestamp":5{{extra}}}""";

    [TestMethod]
    public void OneBadRecordDoesNotHideTheOthers()
    {
        var fetched = RelayClient.DecodePending("[" + string.Join(",",
            Item('a'),
            $$"""{"message_id":"{{Id('b')}}","ciphertext_b64":7,"record":"r1"}""",
            """{"message_id":"../../pending"}""",
            "null", "5",
            Item('c').Replace("\"timestamp\":5", "\"timestamp\":null"),
            Item('d', ""","record":"r2","something_new":[1]""")) + "]")!;
        CollectionAssert.AreEqual(new[] { Id('a'), Id('c'), Id('d') }, fetched.Messages.Select(m => m.MessageId).ToArray());
        CollectionAssert.AreEqual(new[] { null, null, "r2" }, fetched.Messages.Select(m => m.Record).ToArray());
        Assert.AreEqual(DateTimeOffset.UtcNow.ToUnixTimeSeconds(), fetched.Messages[1].Timestamp, 60);
        Assert.AreEqual(new RelayRecordRef(Id('b'), "r1"), fetched.Malformed.Single(),
                        "deleted from the mailbox; an id that is not one is left alone");
    }

    /// Older Workers cut names at 64 units, which can leave half an emoji.
    [TestMethod]
    public void HalfAnEmojiDoesNotHideTheMailbox()
    {
        var fetched = RelayClient.DecodePending("[" + Item('a').Replace("Mac", @"Al \ud83d") + ","
            + Item('b').Replace("Mac", @"\ud83d\ude00 \\ud83d") + "]")!;
        CollectionAssert.AreEqual(new[] { "Al \ufffd", "\U0001F600 \\ud83d" },
                                  fetched.Messages.Select(m => m.SenderUsername).ToArray());
    }

    [TestMethod]
    public void AnswersOfTheOldAndTheNewWorker()
    {
        Assert.AreEqual(new RelayStoreOutcome(RelayStoreResult.Stored), RelayClient.Outcome(200, """{"ok":true}"""));
        Assert.AreEqual(new RelayStoreOutcome(RelayStoreResult.Stored), RelayClient.Outcome(200, """{"ok":true,"duplicate":true}"""));
        Assert.AreEqual(new RelayStoreOutcome(RelayStoreResult.Stored, true), RelayClient.Outcome(200, """{"ok":true,"tracked":true}"""));
        Assert.AreEqual(RelayStoreResult.Collected, RelayClient.Outcome(200, """{"ok":true,"tracked":true,"collected":true}""").Result);
        Assert.AreEqual(RelayStoreResult.Unavailable, RelayClient.Outcome(200, "<html>").Result);
        Assert.AreEqual(RelayStoreResult.Full, RelayClient.Outcome(429, "Inbox full").Result);
        Assert.AreEqual(RelayStoreResult.Refused, RelayClient.Outcome(413, "").Result);
        Assert.AreEqual(RelayStoreResult.Unavailable, RelayClient.Outcome(503, "").Result);
    }

    [TestMethod]
    public void OnlyAnHttpsAddressIsAccepted()
    {
        Assert.AreEqual((null, null), RelayEndpoint.Parse("  "), "clearing it is allowed");
        var url = RelayEndpoint.Parse(" https://a.example/relay/ ").Url!;
        Assert.AreEqual("https://a.example/relay/store", RelayEndpoint.Below(url, "store").AbsoluteUri);
        foreach (var bad in new[] { "a.example", "http://a.example", "ftp://a.example", "file:///x" })
            Assert.AreEqual(RelayEndpoint.NotHttps, RelayEndpoint.Problem(bad), bad);
        foreach (var bad in new[] { "https://", "https:///store", "https://a b.example", "https://u:p@a.example", "https://a.example/?x=1" })
            Assert.AreEqual(RelayEndpoint.Invalid, RelayEndpoint.Problem(bad), bad);
    }
}

// MARK: - The connection itself

[TestClass]
public class FrameWriteTests
{
    private static int Listen(Action<TcpClient> serve, int connections = 1)
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        _ = Task.Run(async () =>
        {
            for (var i = 0; i < connections; i++) serve(await listener.AcceptTcpClientAsync());
            listener.Stop();
        });
        return ((IPEndPoint)listener.LocalEndpoint).Port;
    }

    private static Func<Task<byte[]?>> Bytes(byte[]? bytes) => () => Task.FromResult(bytes);

    [TestMethod]
    public async Task AWriteEndsWhenThePeerHasReadIt()
    {
        var read = new ConcurrentQueue<byte>();
        var port = Listen(client =>
        {
            using (client)
            {
                int b;
                while ((b = client.GetStream().ReadByte()) >= 0) read.Enqueue((byte)b);
                Thread.Sleep(100);
                read.Enqueue(0xFF);
            }
        });
        Assert.IsTrue(await MessagingService.FireTcpAsync("127.0.0.1", port, Bytes([1, 2, 3]), "test"));
        CollectionAssert.AreEqual(new byte[] { 1, 2, 3, 0xFF }, read.ToArray(), "returned before the peer was done with it");
    }

    /// Dropped unread, as a peer does that refuses us. Not a delivery.
    [TestMethod]
    public async Task AResetIsAFailure()
    {
        var port = Listen(client =>
        {
            client.LingerState = new LingerOption(true, 0);
            Thread.Sleep(50);
            client.Dispose();
        }, connections: 2);
        Assert.IsFalse(await MessagingService.FireTcpAsync("127.0.0.1", port, Bytes([1, 2, 3]), "test"));
    }

    [TestMethod]
    public async Task AMessageWithdrawnWhileConnectingIsNotWritten()
    {
        var read = new ConcurrentQueue<int>();
        var port = Listen(client =>
        {
            using (client) read.Enqueue(client.GetStream().ReadByte());
        }, connections: 2);
        Assert.IsFalse(await MessagingService.FireTcpAsync("127.0.0.1", port, Bytes(null), "test"));
        var until = DateTime.UtcNow.AddSeconds(2);
        while (read.Count < 2 && DateTime.UtcNow < until) await Task.Delay(5);
        CollectionAssert.AreEqual(new[] { -1, -1 }, read.ToArray());
    }
}
