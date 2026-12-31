namespace LanMessenger.Core.Protocol;

/// <summary>
/// Text written by a person, kept apart from the records the app itself stores in
/// the same field.
///
/// History keeps attachments and screen-sharing records as ordinary messages
/// whose <c>text</c> starts with a marker, so the stored format never had to
/// change. Only this app may write those. Text that arrives from a peer, or that
/// the user types, goes through here first; otherwise a peer can invent a "you
/// stopped sharing your screen" record, or an attachment that points at any path
/// it likes. The Swift twin is MessageBody.swift and the two must agree.
/// </summary>
public static class MessageBody
{
    public const string FileMarker    = "__FILE__:";
    public const string RemoteMarker  = "__REMOTE__:";
    public const string ControlMarker = "__CTRL__:";

    /// Far beyond anything typed, and still quick to lay out. A frame can carry
    /// 50 MiB, and a message that size froze the thread and the sidebar at every
    /// launch, because it is saved.
    public const int MaxReceivedLength        = 262_144;
    public const int MaxReceivedPreviewLength = 512;
    public const string CutNotice = "\n[Message cut here: it was too long]";

    // Always Ordinal. string.StartsWith(string) follows culture rules and skips
    // zero-width characters, so it finds a marker where there is none.
    public static bool HasMarker(string text) =>
        text.StartsWith(FileMarker, StringComparison.Ordinal) ||
        text.StartsWith(RemoteMarker, StringComparison.Ordinal) ||
        text.StartsWith(ControlMarker, StringComparison.Ordinal);

    /// <summary><paramref name="text"/>, never readable as one of the app's own
    /// records.</summary>
    /// <remarks>
    /// The guard is a plain space. Released Windows builds compare markers with
    /// culture rules, which skip zero-width characters, so an invisible one would
    /// not protect them.
    /// </remarks>
    public static string Plain(string text) => HasMarker(text) ? " " + text : text;

    /// Message text from a peer, by any route.
    public static string Received(string text) =>
        Plain(Cut(text, MaxReceivedLength, CutNotice));

    /// The optional, unencrypted reply fields.
    public static string? ReceivedPreview(string? text) =>
        text is null ? null : Plain(Cut(text, MaxReceivedPreviewLength, "…"));

    // UTF-16 units, so both platforms cut at the same place.
    private static string Cut(string text, int limit, string notice)
    {
        if (text.Length <= limit) return text;
        // Never between the two halves of a surrogate pair.
        var end = char.IsHighSurrogate(text[limit - 1]) ? limit - 1 : limit;
        return text[..end] + notice;
    }
}
