namespace LanMessenger.UI;

/// <summary>
/// Whether the user could be reading a conversation at this moment. It decides
/// whether an arriving message is marked read, which also tells its sender so.
///
/// Having the window open is not enough. The toast check already asked whether
/// the window was in front, but the read check only asked whether it was open,
/// so a message raised a toast and was reported read in the same instant, with
/// the window behind another app. macOS applies the same rule: see
/// ReadingState.swift.
/// </summary>
public static class ReadingState
{
    /// Open, and the window the user is working in.
    public static bool IsInFront(bool windowVisible, bool windowFocused) => windowVisible && windowFocused;

    /// <param name="chatShown">False while the archive list covers the chat: a
    /// conversation stays selected underneath it.</param>
    public static bool IsReading(string conversation, string? selected, bool chatShown,
                                 bool windowVisible, bool windowFocused) =>
        IsInFront(windowVisible, windowFocused) && chatShown && selected == conversation;
}
