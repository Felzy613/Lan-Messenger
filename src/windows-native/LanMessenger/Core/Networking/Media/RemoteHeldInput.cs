namespace LanMessenger.Core.Networking.Media;

// What the viewer has pressed on the remote machine and not yet let go.
//
// Every key and button the viewer sends down has to be sent up again, or the
// host keeps holding it: a drag that never ends, or Alt stuck on somebody
// else's PC. The viewer's own window cannot be relied on to see the release —
// the pointer has left the picture, another app has taken the keyboard, or the
// system kept the event for itself.
//
// So the rule is about pairs rather than about positions:
//
//  * a press outside the picture is not a press on the remote machine, and
//    neither is the release that belongs to it, wherever that lands;
//  * the release of a press that WAS sent is always sent.
//
// Pure, so it is testable without a window. Mirror of RemoteHeldInput.swift.
public sealed class RemoteHeldInput
{
    public readonly record struct Point(float X, float Y);

    private readonly HashSet<ushort> _keys = [];
    private readonly HashSet<RemotePointerButton> _buttons = [];
    private HashSet<RemotePointerButton> _physical = [];
    private Point _lastPoint = new(0.5f, 0.5f);

    public bool HoldsButtons => _buttons.Count > 0;
    public bool HoldsKeys => _keys.Count > 0;

    // ---- Pointer -----------------------------------------------------------

    /// <summary><paramref name="inside"/> is null for a point in the letterbox
    /// bars, which produces nothing.</summary>
    public IReadOnlyList<RemoteInputRecord> Move(Point? inside)
    {
        if (inside is not { } p) return [];
        _lastPoint = p;
        return [RemoteInputRecord.PointerMove(p.X, p.Y)];
    }

    /// <summary>
    /// Works out what changed from which buttons are down now.
    /// </summary>
    /// <remarks>
    /// Windows only. WinUI raises PointerPressed for the first button and
    /// PointerReleased for the last; anything pressed or let go in between
    /// arrives as a move with different properties. Reading the event rather than
    /// the state lost the second button of every chord, or released the wrong one.
    ///
    /// The physical state is kept apart from what was sent, so a press ignored in
    /// a bar is still ignored when that button is dragged onto the picture.
    /// </remarks>
    public IReadOnlyList<RemoteInputRecord> SyncButtons(
        IEnumerable<RemotePointerButton> pressed, Point? inside, Point nearest)
    {
        var now = pressed.ToHashSet();
        var before = _physical;
        _physical = now;

        var records = new List<RemoteInputRecord>();
        foreach (var button in now.Except(before).Order()) records.AddRange(Press(button, inside));
        foreach (var button in before.Except(now).Order()) records.AddRange(Release(button, nearest));
        return records;
    }

    public IReadOnlyList<RemoteInputRecord> Press(RemotePointerButton button, Point? inside)
    {
        if (inside is not { } p) return [];
        _lastPoint = p;
        _buttons.Add(button);
        return [RemoteInputRecord.PointerButton(button, true, p.X, p.Y)];
    }

    /// <summary>
    /// <paramref name="nearest"/> is the pointer clamped onto the picture.
    /// Clamping is right here and wrong for a press: the button is already down on
    /// the remote machine and has to come up somewhere, and the edge the user
    /// dragged past is where they were heading.
    /// </summary>
    public IReadOnlyList<RemoteInputRecord> Release(RemotePointerButton button, Point nearest)
    {
        if (!_buttons.Remove(button)) return [];
        _lastPoint = nearest;
        return [RemoteInputRecord.PointerButton(button, false, nearest.X, nearest.Y)];
    }

    // ---- Keyboard ----------------------------------------------------------

    public IReadOnlyList<RemoteInputRecord> Key(ushort usage, bool down, bool repeating,
                                                RemoteInputModifiers modifiers)
    {
        if (down)
        {
            _keys.Add(usage);
            return [RemoteInputRecord.Key(usage, true, repeating, modifiers)];
        }
        if (!_keys.Remove(usage)) return [];
        return [RemoteInputRecord.Key(usage, false, false, modifiers)];
    }

    // ---- Letting go --------------------------------------------------------

    /// <summary>The pointer was taken away mid-drag.</summary>
    public IReadOnlyList<RemoteInputRecord> ReleaseButtons()
    {
        var records = _buttons.Order()
            .Select(b => RemoteInputRecord.PointerButton(b, false, _lastPoint.X, _lastPoint.Y))
            .ToList();
        _buttons.Clear();
        return records;
    }

    /// <summary>
    /// Everything still held, released. For when this window stops being able to
    /// see the releases for itself: it lost focus, control was taken back, or it
    /// is closing.
    /// </summary>
    public IReadOnlyList<RemoteInputRecord> ReleaseAll()
    {
        var records = _keys.Order()
            .Select(u => RemoteInputRecord.Key(u, false, false, RemoteInputModifiers.None))
            .ToList();
        _keys.Clear();
        records.AddRange(ReleaseButtons());
        return records;
    }
}
