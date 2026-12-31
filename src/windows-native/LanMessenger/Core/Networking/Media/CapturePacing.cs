namespace LanMessenger.Core.Networking.Media;

// When the Windows capture loop pays for a picture, and what it does when the
// desktop is taken away from it. Both pure, with the clock passed in: the loop
// itself blocks on real hardware, so the decisions live here where they can be
// asserted.

/// <summary>Thirty pictures a second at most, and always the last one.</summary>
/// <remarks>
/// Capture is change-driven, so the last change of a burst has nothing after it.
/// The loop used to throw away whatever arrived between two slots, which was fine
/// while the screen kept moving and left the viewer looking at the second-to-last
/// state of it the moment it stopped. A change that arrives early is owed instead,
/// and goes out when its slot comes.
/// </remarks>
public sealed class FramePacer(long intervalMs)
{
    /// <summary>How long to wait on a screen where nothing is owed.</summary>
    public const int IdleWaitMs = 100;

    /// <summary>
    /// How far past the slot to wait for something newer. About one refresh:
    /// while the screen is moving the next change is nearly here, and sending
    /// that one instead keeps the picture as fresh as it was.
    /// </summary>
    public const int GraceMs = 20;

    private long _nextSlotMs;

    public bool IsDue(long nowMs) => nowMs >= _nextSlotMs;

    public void Took(long nowMs) => _nextSlotMs = nowMs + intervalMs;

    public int WaitMs(long nowMs, bool owed) =>
        owed ? (int)Math.Min(Math.Max(_nextSlotMs - nowMs, 0) + GraceMs, IdleWaitMs) : IdleWaitMs;
}

/// <summary>Paces the attempts to get a lost desktop back, and says when to stop.</summary>
/// <remarks>
/// A UAC prompt, the lock screen, a mode change and an unplugged monitor all take
/// the duplication away, and rebuilding it fails for as long as the cause lasts.
/// Retrying without a pause pegged a core and wrote the same line to the log
/// until nothing else was left in it.
/// </remarks>
public sealed class CaptureRecovery(long secureDesktopLimitMs = CaptureRecovery.SecureDesktopLimitMs,
                                    long faultLimitMs = CaptureRecovery.FaultLimitMs)
{
    /// <summary>Longer than the two minutes Windows gives a UAC prompt.</summary>
    public const long SecureDesktopLimitMs = 180_000;
    /// <summary>Time for a mode change, a driver restart or a cable.</summary>
    public const long FaultLimitMs = 20_000;
    /// <summary>How long capture must work before the next loss counts as new.</summary>
    private const long SettledMs = 1000;

    private static readonly int[] DelaysMs = [0, 100, 250, 500, 1000];

    private int _attempts;
    private long? _failingSinceMs;
    private long? _workingSinceMs;
    private bool _secureDesktop;

    public bool IsLost { get; private set; }

    /// <summary>
    /// Capture failed, or an attempt to get it back did. True the first time, for
    /// the one log line this is worth.
    /// </summary>
    public bool Failed(long nowMs, bool secureDesktop)
    {
        bool isNew = !IsLost && _attempts == 0;
        // The two causes have different limits, so the clock starts again when
        // one turns into the other.
        if (_failingSinceMs is null || secureDesktop != _secureDesktop) _failingSinceMs = nowMs;
        _secureDesktop = secureDesktop;
        _workingSinceMs = null;
        IsLost = true;
        return isNew;
    }

    /// <summary>How long to wait before the next attempt.</summary>
    public int NextDelayMs() => DelaysMs[Math.Min(_attempts++, DelaysMs.Length - 1)];

    /// <summary>The desktop was rebuilt. Not yet proof that it works.</summary>
    public void Rebuilt() => IsLost = false;

    /// <summary>
    /// Capture answered normally. True once, when it has done so for long enough
    /// to call the incident over.
    /// </summary>
    public bool Worked(long nowMs)
    {
        _failingSinceMs = null;
        if (_attempts == 0) return false;
        _workingSinceMs ??= nowMs;
        // Straight back to zero would undo the pacing for a desktop that is
        // handed back and taken away again several times a second.
        if (nowMs - _workingSinceMs < SettledMs) return false;
        _attempts = 0;
        return true;
    }

    public bool ShouldGiveUp(long nowMs) =>
        IsLost && _failingSinceMs is { } since
        && nowMs - since >= (_secureDesktop ? secureDesktopLimitMs : faultLimitMs);
}
