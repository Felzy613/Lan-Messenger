using LanMessenger.Core.Persistence;
using LanMessenger.UI.Chat;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Text.Json;

namespace LanMessenger.Tests;

// What a transfer may do to its bubble. Mirrors FileBubblesTests.swift.
[TestClass]
public sealed class FileBubblesTests
{
    private static MessageEntry Outgoing(string status, string? id = "a", string path = @"C:\tmp\a.pdf") => new()
    {
        Sender = "Me", Text = "__FILE__:" + path, Incoming = false, Timestamp = 1, MessageId = id, Status = status,
    };

    [DataTestMethod]
    [DataRow("Queued")]
    [DataRow("Sending")]
    [DataRow("")]
    public void AFileThatCannotBeSentFailsWithItsReason(string waiting)
    {
        List<MessageEntry> thread = [Outgoing(waiting)];
        Assert.IsTrue(FileBubbles.SetStatus(thread, "a", "Failed", FileFailure.Missing));
        Assert.AreEqual("Failed", thread[0].Status);
        Assert.AreEqual(FileFailure.Missing, thread[0].FileError);
    }

    /// <summary>The receipt can overtake the end of the send.</summary>
    [DataTestMethod]
    [DataRow("Sent")]
    [DataRow("Delivered")]
    [DataRow("Read")]
    public void AFileThePeerConfirmedNeverGoesBack(string done)
    {
        List<MessageEntry> thread = [Outgoing(done)];
        foreach (var late in new[] { "Sent", "Queued", "Failed" })
            Assert.IsFalse(FileBubbles.SetStatus(thread, "a", late));
        Assert.AreEqual(done, thread[0].Status);
    }

    [TestMethod]
    public void OneFilesStatusDoesNotTouchAnother()
    {
        List<MessageEntry> thread = [Outgoing("Queued", "a"), Outgoing("Queued", "b")];
        FileBubbles.SetStatus(thread, "b", "Sent");
        CollectionAssert.AreEqual(new[] { "Queued", "Sent" }, thread.Select(e => e.Status).ToArray());
    }

    [TestMethod]
    public void ARetryKeepsTheSameBubble()
    {
        List<MessageEntry> thread = [Outgoing("Queued")];
        Assert.IsTrue(FileBubbles.Rename(thread, "a", "b"));
        Assert.AreEqual("b", thread.Single().MessageId);
        Assert.IsFalse(FileBubbles.SetStatus(thread, "a", "Sent"));
        Assert.IsTrue(FileBubbles.SetStatus(thread, "b", "Sent"));
    }

    [TestMethod]
    public void ABubbleQueuedByAnOlderVersionIsAdoptedOnce()
    {
        List<MessageEntry> thread =
            [Outgoing("Queued", null), Outgoing("Queued", null), Outgoing("Queued", null, @"C:\tmp\b")];
        Assert.IsTrue(FileBubbles.Adopt(thread, @"C:\tmp\a.pdf", "1"));
        Assert.IsTrue(FileBubbles.Adopt(thread, @"C:\tmp\a.pdf", "2"));
        Assert.IsFalse(FileBubbles.Adopt(thread, @"C:\tmp\a.pdf", "3"));
        CollectionAssert.AreEqual(new[] { "1", "2", null }, thread.Select(e => e.MessageId).ToArray());
    }

    [TestMethod]
    public void TwoBubblesForOneFileNeverShareAnId()
    {
        List<MessageEntry> history = [Outgoing("Queued", null), Outgoing("Queued", null)];
        List<MessageEntry> shown   = [.. history];   // the same entries, as in AppModel
        foreach (var id in new[] { "1", "2" })
        {
            Assert.IsTrue(FileBubbles.Adopt(history, @"C:\tmp\a.pdf", id));
            Assert.IsTrue(FileBubbles.Adopt(shown, @"C:\tmp\a.pdf", id));
        }
        CollectionAssert.AreEqual(new[] { "1", "2" }, history.Select(e => e.MessageId).ToArray());
    }

    [TestMethod]
    public void AFailedIncomingFileIsNeitherUnreadNorOpenable()
    {
        var entry = FileBubbles.FailedIncoming("a.pdf", FileFailure.Incomplete, "abc", "Dana", @"C:\inbox");
        Assert.IsTrue(entry.Incoming);
        // Read receipts go to whatever is unread, and a receipt would tell the
        // sender that a file they lost had been seen.
        Assert.IsTrue(entry.ReadReceiptSent);
        Assert.AreEqual("Failed", entry.Status);
        Assert.AreEqual(@"__FILE__:C:\inbox\abc\a.pdf", entry.Text);

        var row = MessageRowViewModel.From([entry], 0);
        Assert.AreEqual("a.pdf", row.Text);
        Assert.AreEqual(FileFailure.Incomplete, row.FileError);
    }

    [TestMethod]
    public void AFileThatArrivesAfterAllReplacesItsFailure()
    {
        MessageEntry Failed(string name) =>
            FileBubbles.FailedIncoming(name, "x", Guid.NewGuid().ToString("N"), "Dana", @"C:\inbox");
        var received = new MessageEntry { Text = @"__FILE__:C:\inbox\a.pdf", Incoming = true, MessageId = "r" };
        List<MessageEntry> thread = [received, Failed("a.pdf"), Failed("b.pdf"), Outgoing("Failed")];
        Assert.IsTrue(FileBubbles.ClearFailedIncoming(thread, "a.pdf"));
        Assert.AreEqual(3, thread.Count);
        Assert.AreSame(received, thread[0]);
        StringAssert.EndsWith(thread[1].Text, "b.pdf");
        Assert.IsFalse(thread[2].Incoming);
    }

    // MARK: - Stored formats

    [TestMethod]
    public void TheReasonIsStoredAndOptional()
    {
        var entry = Outgoing("Failed");
        entry.FileError = FileFailure.TooLarge;
        var json = JsonSerializer.Serialize(entry);
        StringAssert.Contains(json, "\"file_error\"");
        Assert.AreEqual(FileFailure.TooLarge, JsonSerializer.Deserialize<MessageEntry>(json)!.FileError);
        Assert.IsNull(JsonSerializer.Deserialize<MessageEntry>(
            """{"sender":"Me","text":"hi","incoming":false,"timestamp":1,"status":"Sent"}""")!.FileError);
    }

    [TestMethod]
    public void AQueueSavedByAnOlderVersionStillLoads()
    {
        var item = JsonSerializer.Deserialize<PendingFileConfig>(
            """{"file_path":"C:\\a","peer_public_key_b64":"k","peer_username":"Dana","timestamp":5}""")!;
        Assert.IsNull(item.TransferId);
        item.TransferId = "abc";
        StringAssert.Contains(JsonSerializer.Serialize(item), "\"transfer_id\":\"abc\"");
    }
}
