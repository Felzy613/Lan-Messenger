namespace LanMessenger.UI.Chat;

/// <summary>
/// Remembers which conversation was told that we are typing, so that "stopped
/// typing" goes to the same one. The composer is shared by every conversation:
/// its idle timer and its change events fire after a switch too, and used to
/// send the stop to the newly opened chat, leaving "typing…" up in the old one.
/// </summary>
public sealed class TypingNotifier(Action<bool, string> send)
{
    private string? _told;

    public void Update(bool active, string? conversation)
    {
        if (_told is { } told && (!active || told != conversation))
        {
            _told = null;
            send(false, told);
        }
        if (!active || conversation is null) return;
        _told = conversation;
        send(true, conversation);
    }
}
