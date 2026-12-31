namespace LanMessenger.Core.Networking.Media;

// The three pieces of a session that need real hardware, behind interfaces, so
// the session's own decisions — pacing, recovery, resizing, teardown — can be
// tested on a machine with no desktop to capture.

/// <summary>What one attempt to capture produced.</summary>
public enum CaptureOutcome
{
    /// <summary>Nothing new on screen. The ordinary case, and never a fault.</summary>
    Unchanged,
    /// <summary>A new picture, converted and ready to encode.</summary>
    Frame,
    /// <summary>A new picture that arrived too soon. Held for
    /// <see cref="IRemoteCaptureSource.ConvertKept"/>.</summary>
    Kept,
    /// <summary>The desktop has been taken away. Nothing more will arrive until
    /// <see cref="IRemoteCaptureSource.TryRecover"/> succeeds.</summary>
    Lost,
}

/// <summary>
/// The captured display on the virtual desktop, in pixels. Replaced as a whole
/// and never edited: the input injector reads it from another thread, and half of
/// an old one with half of a new one is a click on the wrong monitor.
/// </summary>
public sealed record CaptureSurface(int X, int Y, int Width, int Height);

public interface IRemoteCaptureSource : IDisposable
{
    CaptureSurface Surface { get; }
    /// <summary>True while a UAC prompt or the lock screen is up.</summary>
    bool SecureDesktopActive { get; }
    /// <summary>What went wrong last, for the log.</summary>
    string LastFailure { get; }
    /// <summary>Timings for the periodic stats line.</summary>
    string StatsSummary { get; }

    /// <summary><paramref name="due"/> is asked once a picture has arrived, not
    /// before waiting for it: the wait can be longer than the slot.</summary>
    CaptureOutcome TryCapture(int timeoutMs, Func<bool> due, out CapturedFrame? frame);
    CapturedFrame? ConvertKept();
    bool TryRecover();
}

public interface IRemoteVideoEncoder : IDisposable
{
    Action<EncodedVideoFrame>? OnEncodedFrame { get; set; }
    Action<string>? OnFatalError { get; set; }
    /// <summary>A keyframe has been asked for and no frame has carried it yet.</summary>
    bool KeyframePending { get; }
    void LatchKeyframe();
    /// <summary>False when the frame was not taken. The caller still owes it.</summary>
    bool Encode(ReadOnlySpan<byte> nv12, int stride, ulong captureUs);
}

public interface IRemoteVideoDecoder : IDisposable
{
    Action<string>? OnKeyframeNeeded { get; set; }
    Action<int, int>? OnDimensionsChanged { get; set; }
    int Width { get; }
    int Height { get; }
    void Decode(ReadOnlySpan<byte> annexB, ulong captureUs, Action<DecodedVideoFrame> onFrame);
    void Reset(string reason);
}

/// <summary>The NV12 layout the encoder is told about: no padding anywhere.</summary>
/// <remarks>
/// A mapped GPU texture pads each row for alignment, and the padding depends on
/// the width and the driver. The encoder's input type has no stride in it, so
/// Media Foundation reads the buffer as rows of exactly the picture's width —
/// and a padded buffer comes out sheared, with the chroma read from the wrong
/// place as well.
/// </remarks>
public static class Nv12Layout
{
    public static int PackedLength(int width, int height) => width * height * 3 / 2;

    public static void CopyPacked(ReadOnlySpan<byte> source, int stride, int width, int height,
                                  Span<byte> destination)
    {
        int length = PackedLength(width, height);
        if (stride == width)
        {
            // The source buffer is reused and may be longer than the picture.
            source[..length].CopyTo(destination);
            return;
        }
        // Luma rows, then half as many rows of interleaved chroma at the same pitch.
        int rows = height * 3 / 2;
        for (int row = 0; row < rows; row++)
        {
            source.Slice(row * stride, width).CopyTo(destination[(row * width)..]);
        }
    }
}
