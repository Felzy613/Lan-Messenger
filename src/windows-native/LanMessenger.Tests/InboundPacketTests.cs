using LanMessenger.Core.Networking.Media;
using LanMessenger.Core.Persistence;
using LanMessenger.Core.Protocol;
using LanMessenger.Core.Services;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Text;
using System.Text.Json;

namespace LanMessenger.Tests;

// What anybody on the LAN can put on the wire, and what may come of it.
//
// A null file name or a four-byte key used to get through here and throw on the
// UI thread, one error dialog per packet; a date of 1e300 broke the conversation
// list for good. Mirror of InboundPacketTests.swift.
[TestClass]
public class InboundPacketTests
{
    private const string Good = "aabbccddeeff00112233445566778899";

    // MARK: - The shared vector

    /// A packet only one platform accepts is a message that vanishes, or a crash
    /// only one platform has.
    [TestMethod]
    public void BothPlatformsAcceptExactlyTheSamePackets()
    {
        var path = Path.Combine(AppContext.BaseDirectory, "inbound_packet_vector.json");
        if (!File.Exists(path)) path = "inbound_packet_vector.json";
        using var doc = JsonDocument.Parse(File.ReadAllBytes(path));
        var own = doc.RootElement.GetProperty("own_public_key_b64").GetString()!;

        var wrong = new List<string>();
        void Check(string transport, Func<byte[], bool> accepts)
        {
            foreach (var c in doc.RootElement.GetProperty(transport).EnumerateArray())
            {
                var expected = c.GetProperty("accept").GetBoolean();
                if (accepts(Encoding.UTF8.GetBytes(c.GetProperty("packet").GetString()!)) != expected)
                    wrong.Add($"{(expected ? "refused" : "accepted")} — {transport} {c.GetProperty("name").GetString()}");
            }
        }
        Check("tcp", data => PacketValidator.Validate(data, "10.0.0.2", own) is not null);
        Check("udp", data => PacketValidator.ValidateDiscovery(data, "10.0.0.2", own, []) is not null);
        Assert.AreEqual("", string.Join("\n", wrong));
    }

    // MARK: - Dates and ids

    [TestMethod]
    public void TimestampRange()
    {
        foreach (var good in new[] { 0, 1, 1_715_000_000.25, WireTimestamp.Latest })
        {
            Assert.IsTrue(WireTimestamp.IsValid(good), $"{good}");
            Assert.AreEqual(good, WireTimestamp.Usable(good, 7));
            _ = DateTimeOffset.FromUnixTimeMilliseconds((long)(good * 1000)).LocalDateTime;   // what the lists do
        }
        foreach (var bad in new[] { -1, WireTimestamp.Latest + 1, 1e300, double.PositiveInfinity,
                                    double.NegativeInfinity, double.NaN })
        {
            Assert.IsFalse(WireTimestamp.IsValid(bad), $"{bad}");
            Assert.AreEqual(7, WireTimestamp.Usable(bad, 7));
        }
    }

    /// What this app itself puts in both fields.
    [TestMethod]
    public void AGeneratedIdIsValid()
    {
        for (var i = 0; i < 50; i++)
            Assert.IsTrue(WireId.IsValid(Guid.NewGuid().ToString("N").ToLowerInvariant()));
        Assert.IsFalse(WireId.IsValid(null));
    }

    // MARK: - The temp file

    /// The validator refuses such an id. This is the second lock, in the function
    /// that creates, and empties, whatever file the path names.
    [TestMethod]
    public void ATempFileNeverLeavesTheInbox()
    {
        var root  = Path.Combine(Path.GetTempPath(), $"lanmessenger-inbound-{Guid.NewGuid():N}");
        var inbox = Path.Combine(root, "inbox");
        Directory.CreateDirectory(inbox);
        try
        {
            var victim = Path.Combine(root, "victim_x.part");
            File.WriteAllText(victim, "keep");

            IncomingTransfer? Begin(string id, string name) =>
                FileTransferStore.Shared.BeginIncoming(id, name, 1, "10.0.0.2", "k", inbox);

            Assert.IsNull(Begin(@"..\victim", "x"));
            Assert.IsNull(Begin("../victim", "x"));
            Assert.IsNull(Begin(@"a\..\..\victim", "x"));
            Assert.IsNull(Begin(Path.Combine(root, "victim"), "x"), "an absolute path replaces the folder");
            Assert.AreEqual("keep", File.ReadAllText(victim), "a file outside the inbox was emptied");

            var transfer = Begin(Good, @"..\..\photo.jpg");
            Assert.AreEqual($"{Good}_photo.jpg.part", Path.GetFileName(transfer!.TempFilePath));
            Assert.AreEqual(1, Directory.GetFiles(inbox).Length);
            FileTransferStore.Shared.CancelIncoming(new TransferKey("10.0.0.2", Good));
        }
        finally { Directory.Delete(root, recursive: true); }
    }

    // MARK: - The relay

    private static readonly string SenderKey = Convert.ToBase64String(Enumerable.Repeat((byte)7, 32).ToArray());

    private static string Record(string id, string timestamp = "1715000000", string cipher = "\"AA==\"") =>
        $$"""{"message_id":"{{id}}","ciphertext_b64":{{cipher}},"nonce_b64":"AA==","sender_username":"Bob","sender_public_key_b64":"{{SenderKey}}","timestamp":{{timestamp}}}""";

    /// Anybody can leave a record there, and one nobody could read used to hold
    /// back every other message until it expired.
    [TestMethod]
    public void OneBadRelayRecordDoesNotHoldBackTheOthers()
    {
        const string other = "00112233445566778899aabbccddeeff", undated = "cccccccccccccccccccccccccccccccc";
        var mailbox = "[" + string.Join(",",
            Record(Good), "5", "null", "{}", Record("../../x"), Record(undated, timestamp: "null"),
            Record(Good, cipher: "null"), Record(other)) + "]";
        var messages = RelayClient.DecodePending(mailbox)!.Messages;
        CollectionAssert.AreEqual(new[] { Good, undated, other }, messages.Select(m => m.MessageId).ToArray());
        Assert.IsTrue(messages.All(m => WireTimestamp.IsValid(m.Timestamp)));
        Assert.IsNull(RelayClient.DecodePending("""{"error":"x"}"""));
    }

    /// Swift cannot decode such a number at all; here it reads as infinity.
    [TestMethod]
    public void ARelayedEditWithAnInfiniteDateIsNotARecord()
    {
        string Text(string at) =>
            $$"""__CTRL__:{"v":1,"op":"edit","target":"{{Good}}","text":"x","at":{{at}}}""";
        Assert.IsNotNull(RelayControlEnvelope.Decode(Text("1715000000")));
        Assert.IsNull(RelayControlEnvelope.Decode(Text("1e999")));
    }
}
