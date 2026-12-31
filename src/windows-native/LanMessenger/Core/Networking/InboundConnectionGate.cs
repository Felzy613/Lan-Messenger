using LanMessenger.Core.Services;

namespace LanMessenger.Core.Networking;

/// <summary>
/// Limits what inbound TCP connections can hold.
///
/// Anybody on the LAN can open connections, and each one costs a socket and
/// whatever the frame it announces needs. There was no limit on either.
///
/// A new connection is let in and the one quiet for longest is hung up, rather
/// than the new one being refused. A real peer coming back online opens one short
/// connection per queued message and receipt, so a refusal would lose messages its
/// sender believes it sent, while the longest-quiet connection is almost never one
/// that anybody is using. The Swift twin is InboundConnectionGate.swift.
/// </summary>
public sealed class InboundConnectionGate(
    int maxTotal      = InboundConnectionGate.MaxTotal,
    int maxPerAddress = InboundConnectionGate.MaxPerAddress,
    int maxClosing    = InboundConnectionGate.MaxClosing)
{
    /// One open connection. Belongs to the task reading it.
    public sealed class Slot
    {
        internal Slot(string address, long now, Action hangUp)
        {
            Address = address;
            LastFrame = now;
            HangUp = hangUp;
        }

        public string Address { get; }
        internal Action HangUp { get; }
        internal long LastFrame { get; set; }
        internal bool Evicted { get; set; }
        internal bool ReadingLargeFrame { get; set; }
    }

    /// Room for a full history's worth of receipts arriving at once. The same
    /// numbers as on macOS, where 256 descriptors are all an app gets.
    public const int MaxTotal      = 128;
    public const int MaxPerAddress = 64;
    /// Hung up but not yet closed. Normally none; this is what finally refuses.
    public const int MaxClosing    = 32;

    /// Ordinary frames are far smaller. Each of these can grow to 50 MiB, so only
    /// a few may be on their way in at a time.
    public const int LargeFrame               = 1024 * 1024;
    public const int MaxLargeFrames           = 4;
    public const int MaxLargeFramesPerAddress = 2;

    /// How long a frame of <paramref name="length"/> bytes may take to arrive: a
    /// minute, plus enough for a link as slow as 64 KiB a second.
    public static TimeSpan TimeAllowed(int length) => TimeSpan.FromSeconds(60 + length / 65_536.0);

    private readonly object _lock = new();
    private readonly List<Slot> _open = [];
    private int _closing;
    // A counter rather than a clock: only the order matters.
    private long _clock;
    private int _evictedSinceLog;
    private DateTime _lastLog = DateTime.MinValue;

    public int OpenCount { get { lock (_lock) return _open.Count; } }

    /// <summary>
    /// Admits a connection, hanging up another if there is no room, or returns null
    /// if this one has to be closed instead.
    /// </summary>
    /// <remarks>
    /// <paramref name="hangUp"/> must end the read in progress. It is never called
    /// after <see cref="Release"/>, so it cannot reach a connection that has been
    /// handed to a media session.
    /// </remarks>
    public Slot? Admit(string address, Action hangUp)
    {
        lock (_lock)
        {
            Slot? victim = null;
            if (_open.Count(s => s.Address == address) >= maxPerAddress)
            {
                victim = _open.Where(s => s.Address == address).MinBy(s => s.LastFrame);
            }
            else if (_open.Count >= maxTotal)
            {
                // Whoever holds the most pays, so one host cannot push out another.
                var counts = _open.GroupBy(s => s.Address).ToDictionary(g => g.Key, g => g.Count());
                var most = counts.Values.Max();
                victim = _open.Where(s => counts[s.Address] == most).MinBy(s => s.LastFrame);
            }
            if (victim is not null)
            {
                if (_closing >= maxClosing) return null;
                victim.Evicted = true;
                _closing++;
                _open.Remove(victim);
                try { victim.HangUp(); } catch { }
                NoteEviction(victim.Address);
            }

            var slot = new Slot(address, ++_clock, hangUp);
            _open.Add(slot);
            return slot;
        }
    }

    /// A whole frame arrived, so this connection is in use.
    public void FrameArrived(Slot slot)
    {
        lock (_lock) slot.LastFrame = ++_clock;
    }

    /// Gives the slot back. Call before disposing the connection or handing it on.
    /// False means the connection has already been hung up.
    public bool Release(Slot slot)
    {
        lock (_lock)
        {
            if (slot.Evicted)
            {
                _closing--;
                return false;
            }
            _open.Remove(slot);
            return true;
        }
    }

    /// Asks to read a frame longer than LargeFrame. Pair with EndLargeFrame.
    public bool BeginLargeFrame(Slot slot)
    {
        lock (_lock)
        {
            var reading = _open.Where(s => s.ReadingLargeFrame).ToList();
            if (reading.Count >= MaxLargeFrames ||
                reading.Count(s => s.Address == slot.Address) >= MaxLargeFramesPerAddress)
                return false;
            slot.ReadingLargeFrame = true;
            return true;
        }
    }

    public void EndLargeFrame(Slot slot)
    {
        lock (_lock) slot.ReadingLargeFrame = false;
    }

    // At most one line every ten seconds: a flood must not also flush the log.
    private void NoteEviction(string address)
    {
        _evictedSinceLog++;
        if (DateTime.UtcNow - _lastLog < TimeSpan.FromSeconds(10)) return;
        LanLogger.Warn("Net", $"too many inbound connections ({_open.Count + 1} open) — hung up {_evictedSinceLog}, last from {address}");
        _lastLog = DateTime.UtcNow;
        _evictedSinceLog = 0;
    }
}
