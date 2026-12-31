using LanMessenger.Core.Networking.Media;
using LanMessenger.Core.Persistence;
using LanMessenger.Core.Protocol;
using LanMessenger.UI;
using LanMessenger.UI.Chat;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Text.Json;

namespace LanMessenger.Tests;

// History keeps attachments and screen-sharing records as messages whose text
// starts with a marker. Text from a peer used to be stored exactly as it came, so
// a peer could write both: an attachment on a network share, which Windows signs
// in to just by looking, or "you stopped sharing your screen" in the one record
// that says whether that happened. Mirror of InboundTextTests.swift.
[TestClass]
public class InboundTextTests
{
    private const string Id = "aabbccddeeff00112233445566778899";
    private static readonly string Peer = Convert.ToBase64String(Enumerable.Repeat((byte)0x44, 32).ToArray());

    [TestCleanup]
    public void Cleanup() => HistoryStore.Shared.Delete(Peer);

    // MARK: - Marked text

    [TestMethod]
    public void MarkedTextIsMadePlain()
    {
        foreach (var marked in new[] { @"__FILE__:\\host\share\a.png", "__FILE__:",
                                       """__REMOTE__:{"event":"session_ended"}""", "__CTRL__:{}" })
        {
            Assert.AreEqual(" " + marked, MessageBody.Plain(marked));
            Assert.AreEqual(" " + marked, MessageBody.Received(marked));
            Assert.AreEqual(" " + marked, MessageBody.ReceivedPreview(marked));
            Assert.AreEqual(" " + marked, MessageBody.Plain(MessageBody.Plain(marked)), "applied twice");
        }
    }

    [TestMethod]
    public void OrdinaryTextIsLeftAlone()
    {
        foreach (var text in new[] { "", "hello", " __FILE__:x", "see __FILE__:x", "__file__:x", "__FILE__", "📎 a.png" })
            Assert.AreEqual(text, MessageBody.Received(text));
        Assert.IsNull(MessageBody.ReceivedPreview(null));
    }

    [TestMethod]
    public void ACombiningAccentDoesNotHideAMarker() =>
        Assert.IsTrue(MessageBody.HasMarker("__FILE__:\u0301/etc/hosts"));

    /// StartsWith without a comparison type skips a zero-width character, so the
    /// row was an attachment while everything comparing exactly saw a message.
    [TestMethod]
    public void AZeroWidthCharacterDoesNotMakeAMarker()
    {
        const string text = "\u200b__FILE__:C:\\Windows\\win.ini";
        Assert.IsFalse(MessageBody.HasMarker(text));
        var row = MessageRowViewModel.From([Entry(text)], 0);
        Assert.IsFalse(row.IsFile);
        Assert.AreEqual(text, row.Text);
        Assert.AreEqual(text, AppModel.LastMessagePreview([Entry(text)]));
    }

    [TestMethod]
    public void AVeryLongMessageIsCutOnACharacter()
    {
        const int limit = MessageBody.MaxReceivedLength;
        Assert.AreEqual(limit, MessageBody.Received(new string('a', limit)).Length);
        Assert.AreEqual(new string('a', limit) + MessageBody.CutNotice,
                        MessageBody.Received(new string('a', limit + 1)));
        // The limit falls between the two halves of the emoji, which goes whole.
        Assert.AreEqual(new string('a', limit - 1) + MessageBody.CutNotice,
                        MessageBody.Received(new string('a', limit - 1) + "😀"));
        Assert.AreEqual(new string('a', 512) + "…", MessageBody.ReceivedPreview(new string('a', 600)));
    }

    // MARK: - Edits

    /// The rule used to look only at the text being replaced.
    [TestMethod]
    public void AnEditCannotTurnAMessageIntoARecord()
    {
        HistoryStore.Shared.Append(new MessageEntry
            { Sender = "Bob", Text = "hi", Incoming = true, Timestamp = 1, MessageId = Id }, Peer);
        Assert.IsTrue(HistoryStore.Shared.ApplyEdit(
            Id, Peer, """__REMOTE__:{"event":"session_ended","peerName":"Bob"}""", 2, requireIncoming: true));
        var text = HistoryStore.Shared.Entries(Peer).Single().Text;
        Assert.IsFalse(RemoteAuditRecord.IsAudit(text));
        StringAssert.StartsWith(text, " __REMOTE__:");
    }

    // MARK: - What is already saved

    private static MessageEntry Entry(string text, bool incoming = true, string? id = "x",
                                      string? replyTo = null, string? path = null, bool edited = false) => new()
    {
        Sender = "Bob", Text = text, Incoming = incoming, Timestamp = 1, MessageId = id,
        ReplyToMessageId = replyTo, DeliveryPath = path, Edited = edited,
    };

    private static MessageEntry Reload(MessageEntry e) =>
        JsonSerializer.Deserialize<MessageEntry>(JsonSerializer.Serialize(e))!;

    [TestMethod]
    public void ForgedRecordsAlreadySavedAreShownAsText()
    {
        const string audit = """__REMOTE__:{"event":"session_ended","peerName":"Bob","duration":1e300}""";
        foreach (var e in new[]
        {
            Entry(audit), Entry(audit, incoming: false),
            Entry("__FILE__:/etc/hosts", path: "relay"),
            Entry("__FILE__:/etc/hosts", replyTo: Id),
            Entry("__FILE__:/etc/hosts", edited: true),
        })
            Assert.AreEqual(" " + e.Text, Reload(e).Text);
    }

    [TestMethod]
    public void GenuineRecordsAlreadySavedAreUntouched()
    {
        var audit = new RemoteAuditRecord(RemoteAuditEvent.SessionEnded, "Bob", "user_stopped", 60).HistoryEntry(1);
        Assert.AreEqual(audit.Text, Reload(audit).Text);
        foreach (var e in new[]
        {
            Entry(@"__FILE__:C:\Users\me\a.png"),
            Entry(@"__FILE__:C:\Users\me\a.png", incoming: false),
            Entry(@"__FILE__:C:\Users\me\a.png", incoming: false, id: null, path: "relay"),
        })
            Assert.AreEqual(e.Text, Reload(e).Text);
    }

    /// 1e300 threw while the conversation list was being built, at every launch,
    /// and one infinite date made every later save of the whole history fail.
    [TestMethod]
    public void ABadDateNeitherBreaksASaveNorSurvivesALoad()
    {
        foreach (var bad in new[] { double.PositiveInfinity, double.NegativeInfinity, double.NaN, 1e300, -5 })
        {
            var e = new MessageEntry { Text = "hi", Timestamp = bad, Edited = true, EditedAt = bad };
            Assert.AreEqual(0, e.Timestamp);
            Assert.IsNull(e.EditedAt);
            _ = JsonSerializer.Serialize(e);
        }
        var loaded = JsonSerializer.Deserialize<MessageEntry>(
            """{"sender":"Bob","text":"hi","incoming":true,"timestamp":1e300,"edited":true,"edited_at":-1e300}""")!;
        Assert.AreEqual(0, loaded.Timestamp);
        Assert.IsNull(loaded.EditedAt);
        Assert.AreEqual("hi", MessageRowViewModel.From([loaded], 0).Text);
    }

    // MARK: - Drawing a record

    [TestMethod]
    public void AnImpossibleDurationIsLeftOut()
    {
        static string? Summary(double? seconds) =>
            new RemoteAuditRecord(RemoteAuditEvent.SessionEnded, "Bob", null, seconds).DurationSummary;
        foreach (var bad in new[] { 1e300, double.PositiveInfinity, double.NegativeInfinity, double.NaN, -1, 0.5,
                                    RemoteAuditRecord.LongestDuration + 1 })
            Assert.IsNull(Summary(bad), $"{bad}");
        Assert.IsNull(Summary(null));
        Assert.AreEqual("Lasted 6m 12s.", Summary(372));
        Assert.AreEqual("Lasted 8760h 0m.", Summary(RemoteAuditRecord.LongestDuration));
    }

    // MARK: - Attachment paths

    /// Looking at the first of these makes Windows sign in to the host it names,
    /// with the user's own account.
    [TestMethod]
    public void AnIncomingAttachmentCannotNameANetworkOrDevicePath()
    {
        foreach (var path in new[]
        {
            @"\\host\share\a.png", "//host/share/a.png", @"\/host\share\a.png", @"\\?\UNC\host\share\a.png",
            @"\\?\C:\a.png", @"\\.\PhysicalDrive0", @"\??\UNC\host\share\a.png", @"a.png", "C:a.png", @"\a.png",
            "file://host/a.png", "http://host/a.png", "",
        })
        {
            var entry = Entry("__FILE__:" + path);
            Assert.IsNull(AttachmentPath.Of(entry, @"C:\Inbox"), path);

            var reply = Entry("nice", id: "y", replyTo: "x");
            var row   = MessageRowViewModel.From([entry, reply], 0);
            Assert.IsFalse(row.IsFile, path);
            Assert.AreEqual("", row.FilePath, path);
            Assert.AreEqual(Path.GetFileName(path), row.Text, path);
            Assert.IsNull(MessageRowViewModel.From([entry, reply], 1).ReplyFilePath, path);
        }
    }

    [TestMethod]
    public void RealAttachmentsKeepTheirPaths()
    {
        const string local = @"C:\Users\me\Documents\LAN Messenger\a.png";
        Assert.AreEqual(local, AttachmentPath.Of(Entry("__FILE__:" + local), @"C:\Inbox"));
        Assert.AreEqual(local, MessageRowViewModel.From([Entry("__FILE__:" + local)], 0).FilePath);

        // The user may keep the inbox on a share, and may attach a file from one.
        Assert.AreEqual(@"\\nas\inbox\a.png",
            AttachmentPath.Of(Entry(@"__FILE__:\\nas\inbox\a.png"), @"\\nas\inbox\"));
        Assert.IsNull(AttachmentPath.Of(Entry(@"__FILE__:\\nas\files\inbox\..\other\a.png"), @"\\nas\files\inbox"));
        Assert.IsNull(AttachmentPath.Of(Entry(@"__FILE__:\\nas\inbox2\a.png"), @"\\nas\inbox"));
        Assert.AreEqual(@"\\nas\photos\a.png",
            AttachmentPath.Of(Entry(@"__FILE__:\\nas\photos\a.png", incoming: false), @"C:\Inbox"));

        Assert.IsNull(AttachmentPath.Of(Entry("hello"), @"C:\Inbox"));
    }
}
