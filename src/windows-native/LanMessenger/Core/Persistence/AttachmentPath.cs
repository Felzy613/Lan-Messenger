using LanMessenger.Core.Protocol;

namespace LanMessenger.Core.Persistence;

/// <summary>
/// Which file a stored attachment may name.
///
/// A bubble shows a picture, plays a video or opens a file by path alone, and
/// merely looking at a network path makes Windows sign in to whatever host it
/// names. Before inbound text was checked, a peer could send a message reading
/// <c>__FILE__:\\host\share\a.png</c>, and one that is already saved looks exactly
/// like an attachment that really arrived. So an incoming attachment has to be on
/// a drive, or in the folder this app saves to, which the user may have put on a
/// share. What the user attached is taken from wherever they picked it.
/// </summary>
public static class AttachmentPath
{
    /// The path of an entry's attachment, or null when the entry is not one or
    /// names a place this app would not have saved it.
    public static string? Of(MessageEntry entry) => Of(entry, ConfigStore.Shared.InboxDirectory);

    public static string? Of(MessageEntry entry, string inboxDir)
    {
        if (!entry.Text.StartsWith(MessageBody.FileMarker, StringComparison.Ordinal)) return null;
        var path = entry.Text[MessageBody.FileMarker.Length..];
        return !entry.Incoming || IsOnDrive(path) || IsUnder(path, inboxDir) ? path : null;
    }

    // Both checks read the text only. File.Exists would already be the visit.
    private static bool IsOnDrive(string path) =>
        path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] is ('\\' or '/');

    private static bool IsUnder(string path, string dir)
    {
        try
        {
            var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(dir));
            return Path.GetFullPath(path).StartsWith(root + Path.DirectorySeparatorChar,
                                                     StringComparison.OrdinalIgnoreCase);
        }
        catch { return false; }   // not a path at all
    }
}
