namespace LanMessenger.UI.Chat;

/// <summary>
/// The unsent draft that editing a sent message pushes out of the composer.
///
/// It is taken once, on the way into edit mode, and handed back once, on the way
/// out. Going straight from editing one message to editing another is still the
/// same stay in edit mode: what the composer shows then is the first message's
/// text, and storing that would lose the draft. macOS has the same type.
/// </summary>
public sealed class EditDraft
{
    private string? _displaced;

    public bool IsEditing => _displaced is not null;

    /// Call with whatever the composer holds before it is given the message.
    public void Begin(string composerText) => _displaced ??= composerText;

    /// What to put back in the composer, or null if nothing was being edited and
    /// the composer should be left alone.
    public string? End()
    {
        var restored = _displaced;
        _displaced = null;
        return restored;
    }
}
