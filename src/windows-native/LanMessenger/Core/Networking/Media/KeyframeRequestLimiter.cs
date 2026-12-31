namespace LanMessenger.Core.Networking.Media;

// At most one keyframe a second, and never a lost request.
//
// A damaged picture stays damaged until the next IDR, so somebody has to ask
// for one: the viewer when its decoder stalls, and the host itself when it had
// to drop a frame that later ones were predicted from. An IDR is also the
// largest thing on the link, so asking on every fault turns a moment of
// congestion into a stream of nothing but keyframes.
//
// So a request inside the interval is delayed, not refused. The decoder and the
// presenter ask only once per stall — a refused request is never repeated, and
// the picture would stay broken.
//
// Pure, with the clock passed in, so the schedule is asserted rather than waited
// out. Mirror of KeyframeRequestLimiter.swift. Not thread-safe: the owner locks.
public sealed class KeyframeRequestLimiter
{
    public const long IntervalMs = 1000;

    private long? _lastTakenMs;

    public bool IsPending { get; private set; }

    /// <summary>
    /// Notes that a keyframe is needed. Returns how long to wait before calling
    /// <see cref="TakeDue"/>, or null when an earlier request is already waiting.
    /// </summary>
    public long? Request(long nowMs)
    {
        if (IsPending) return null;
        IsPending = true;
        return _lastTakenMs is { } last ? Math.Max(0, last + IntervalMs - nowMs) : 0;
    }

    /// <summary>True once, when a noted request may go out.</summary>
    public bool TakeDue(long nowMs)
    {
        if (!IsPending) return false;
        if (_lastTakenMs is { } last && nowMs - last < IntervalMs) return false;
        IsPending = false;
        _lastTakenMs = nowMs;
        return true;
    }
}
