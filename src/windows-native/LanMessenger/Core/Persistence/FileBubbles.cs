using LanMessenger.Core.Protocol;

namespace LanMessenger.Core.Persistence;

/// <summary>
/// Why a file was not sent or not received, in the words its bubble shows. The
/// macOS app uses the same sentences (<c>FileBubbles.swift</c>), except for
/// <see cref="InUse"/>, which cannot happen there.
/// </summary>
public static class FileFailure
{
    public const string Missing        = "Not sent: the file could not be found";
    public const string Folder         = "Not sent: folders cannot be sent";
    public const string TooLarge       = "Not sent: files over 2 GB cannot be sent";
    public const string Unreadable     = "Not sent: the file could not be opened";
    public const string InUse          = "Not sent: the file is open in another program";
    public const string Changed        = "Not sent: the file changed while it was being sent";

    public const string ConnectionLost = "Not received: the connection was lost";
    public const string Incomplete     = "Not received: the file arrived incomplete";
    public const string Damaged        = "Not received: the file arrived damaged";
    public const string NotSaved       = "Not received: it could not be saved. Check disk space and the inbox folder";
}

/// <summary>
/// What a transfer does to the bubble that stands for it.
///
/// A file has one bubble for its whole life, created when it is chosen and
/// found again by its id. Functions over one thread, because the same change is
/// made twice: to <see cref="HistoryStore"/>'s list and to the UI's own.
/// </summary>
public static class FileBubbles
{
    public const string Marker = MessageBody.FileMarker;

    /// <summary>
    /// Moves an outgoing file's bubble to <paramref name="status"/>.
    ///
    /// Only out of a state that means "not sent yet".
    /// <see cref="MessageStatus.Rank"/> cannot decide this: it refuses to put
    /// Failed over Queued, which is exactly the step a file that cannot be sent
    /// has to take, and a receipt may already have moved the bubble to
    /// Delivered before "Sent" gets here.
    /// </summary>
    public static bool SetStatus(List<MessageEntry> entries, string id, string status, string? reason = null)
    {
        var entry = entries.Find(e => e.MessageId == id && !e.Incoming);
        if (entry?.Status is not ("" or MessageStatus.Queued or MessageStatus.Sending)) return false;
        entry.Status    = status;
        entry.FileError = reason;
        return true;
    }

    /// <summary>Follows a file that is sent again under a new id.</summary>
    public static bool Rename(List<MessageEntry> entries, string oldId, string newId)
    {
        var entry = entries.Find(e => e.MessageId == oldId && !e.Incoming);
        if (entry is null) return false;
        entry.MessageId = newId;
        return true;
    }

    /// <summary>
    /// Gives an id to the "Queued" bubble an older version left for
    /// <paramref name="path"/>. Those had none, so nothing could ever update
    /// them. False when there is no such bubble.
    /// </summary>
    public static bool Adopt(List<MessageEntry> entries, string path, string id)
    {
        // History and the UI hold the same entries in two lists, so the second
        // call finds the bubble already done, and must not take the next one.
        if (entries.Exists(e => e.MessageId == id)) return true;
        var entry = entries.Find(e => e.MessageId is null && !e.Incoming && !e.Deleted
                                      && e.Status == MessageStatus.Queued && e.Text == Marker + path);
        if (entry is null) return false;
        entry.MessageId = id;
        return true;
    }

    /// <summary>
    /// The bubble for a file that did not arrive.
    ///
    /// Its path lies in a folder that never exists, so nothing can open or
    /// preview an unrelated file that happens to have the same name. It is
    /// marked as read from the start: a read receipt for it would tell the
    /// sender that a file they lost had been seen.
    /// </summary>
    public static MessageEntry FailedIncoming(
        string filename, string reason, string id, string sender, string inboxDir) => new()
    {
        Sender = sender, Text = Marker + Path.Combine(inboxDir, id, filename), Incoming = true,
        Timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() / 1000.0,
        MessageId = id, Status = MessageStatus.Failed, ReadReceiptSent = true, FileError = reason,
    };

    /// <summary>
    /// Drops the "did not arrive" bubble for <paramref name="filename"/>: the
    /// sender has tried again, and a dropped connection may take several tries.
    /// Without this a file that got through on the third would leave two
    /// failures above it.
    /// </summary>
    public static bool ClearFailedIncoming(List<MessageEntry> entries, string filename) =>
        entries.RemoveAll(e => e.Incoming && e.FileError is not null
                               && Path.GetFileName(e.Text) == filename) > 0;
}
