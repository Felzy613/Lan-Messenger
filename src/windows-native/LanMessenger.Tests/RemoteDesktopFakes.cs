using LanMessenger.Core.Networking.Media;
using LanMessenger.UI.RemoteDesktop;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using System.Diagnostics;

namespace LanMessenger.Tests;

// Stand-ins for the parts of a remote-desktop session that need a desktop, a
// video encoder or a window. The machine that runs these tests has none of them.

internal static class Wait
{
    public static void Until(Func<bool> condition, string message, int timeoutMs = 5000)
    {
        var clock = Stopwatch.StartNew();
        while (!condition())
        {
            if (clock.ElapsedMilliseconds > timeoutMs) Assert.Fail(message);
            Thread.Sleep(5);
        }
    }
}

/// <summary>A screen whose changes the test makes.</summary>
internal sealed class FakeCapture : IRemoteCaptureSource
{
    private readonly object _gate = new();
    private byte? _change;
    private byte? _kept;
    private bool _lost;
    private bool _secure;

    public CaptureSurface Surface { get; private set; } = new(0, 0, 64, 48);
    public bool SecureDesktopActive { get; private set; }
    public string LastFailure => "gone";
    public string StatsSummary => "";

    /// What the display will be once it comes back.
    public CaptureSurface? NextSurface { get; set; }
    public bool CanRecover { get; set; }
    public int RecoverAttempts;
    public volatile bool Disposed;
    public Exception? Throws { get; set; }

    public void Change(byte picture)
    {
        lock (_gate) { _change = picture; Monitor.PulseAll(_gate); }
    }

    public void Lose(bool secureDesktop)
    {
        lock (_gate) { _lost = true; _secure = secureDesktop; Monitor.PulseAll(_gate); }
    }

    public CaptureOutcome TryCapture(int timeoutMs, Func<bool> due, out CapturedFrame? frame)
    {
        frame = null;
        lock (_gate)
        {
            if (Throws is { } ex) throw ex;
            if (_change is null && !_lost) Monitor.Wait(_gate, timeoutMs);
            if (_lost)
            {
                SecureDesktopActive = _secure;
                return CaptureOutcome.Lost;
            }
            if (_change is not { } picture) return CaptureOutcome.Unchanged;
            _change = null;
            SecureDesktopActive = false;
            if (!due()) { _kept = picture; return CaptureOutcome.Kept; }
            _kept = null;
            frame = Picture(picture);
            return CaptureOutcome.Frame;
        }
    }

    public CapturedFrame? ConvertKept()
    {
        lock (_gate)
        {
            if (_kept is not { } picture) return null;
            _kept = null;
            return Picture(picture);
        }
    }

    public bool TryRecover()
    {
        Interlocked.Increment(ref RecoverAttempts);
        lock (_gate)
        {
            if (!CanRecover) return false;
            _lost = false;
            if (NextSurface is { } next) Surface = next;
            // A new duplication starts with the whole screen.
            _change = 0xEE;
            return true;
        }
    }

    private CapturedFrame Picture(byte picture) => new()
    {
        Nv12 = [picture], Width = Surface.Width, Height = Surface.Height, Stride = Surface.Width,
        CaptureUs = MediaClock.NowUs(),
    };

    public void Dispose() => Disposed = true;
}

internal sealed class FakeEncoder(int width, int height) : IRemoteVideoEncoder
{
    private readonly object _gate = new();
    private readonly List<(byte Picture, ulong CaptureUs, bool Keyframe)> _encoded = [];
    private int _keyframe;

    public int Width { get; } = width;
    public int Height { get; } = height;
    public Action<EncodedVideoFrame>? OnEncodedFrame { get; set; }
    public Action<string>? OnFatalError { get; set; }
    public bool KeyframePending => Volatile.Read(ref _keyframe) == 1;
    public volatile bool Disposed;
    /// How many frames to turn away before taking one.
    public int Refusals;
    public ulong LastRefusedCaptureUs;

    public List<(byte Picture, ulong CaptureUs, bool Keyframe)> Encoded
    {
        get { lock (_gate) return [.. _encoded]; }
    }

    public void LatchKeyframe() => Interlocked.Exchange(ref _keyframe, 1);

    public bool Encode(ReadOnlySpan<byte> nv12, int stride, ulong captureUs)
    {
        if (Refusals > 0)
        {
            Refusals--;
            LastRefusedCaptureUs = captureUs;
            return false;
        }
        bool keyframe = Interlocked.Exchange(ref _keyframe, 0) == 1;
        lock (_gate) _encoded.Add((nv12[0], captureUs, keyframe));
        OnEncodedFrame?.Invoke(new EncodedVideoFrame
        {
            AnnexB = [nv12[0]], IsKeyframe = keyframe, CaptureUs = captureUs,
        });
        return true;
    }

    public void Dispose() => Disposed = true;
}

internal sealed class FakeDecoder : IRemoteVideoDecoder
{
    public Action<string>? OnKeyframeNeeded { get; set; }
    public Action<int, int>? OnDimensionsChanged { get; set; }
    public int Width => 64;
    public int Height => 48;
    public List<byte> Decoded { get; } = [];
    public volatile bool Disposed;

    public void Decode(ReadOnlySpan<byte> annexB, ulong captureUs, Action<DecodedVideoFrame> onFrame)
    {
        lock (Decoded) Decoded.Add(annexB[0]);
    }

    public void Reset(string reason) { }
    public void Dispose() => Disposed = true;
}

internal sealed class FakeViewer : IRemoteViewer
{
    public Action<string>? OnKeyframeNeeded { get; set; }
    public Action? OnClosed { get; set; }
    public Action<IReadOnlyList<RemoteInputRecord>>? OnInput { get; set; }
    public Action? OnRequestControl { get; set; }
    public bool IsCapturing { get; set; }
    public RemoteHostState? HostState;
    public volatile bool IsOpen;
    public void Present(DecodedVideoFrame frame) { }
    public void Flush() { }
    public void Clear() { }
    public void SetPeerClockOffset(long offsetUs) { }
    public void ShowHostState(RemoteHostState state) => HostState = state;
    public void Activate() => IsOpen = true;
    public void Close() => IsOpen = false;
}

internal sealed class FakeIndicator : IRemoteHostIndicator
{
    public Action? OnStopSharing { get; set; }
    public Action? OnStopControl { get; set; }
    public RemoteGrant Grant = RemoteGrant.Viewing;
    public volatile bool IsShown;
    public void ApplyGrant(string peerName, RemoteGrant grant) => Grant = grant;
    public void Activate() => IsShown = true;
    public void Hide() => IsShown = false;
}

/// <summary>Answers once, like the real window, and only when told to.</summary>
internal sealed class FakePrompt(RemoteConsentRequest request, Action<RemoteConsentOutcome> onOutcome)
    : IRemotePrompt
{
    public RemoteConsentRequest Request { get; } = request;
    public bool IsOpen { get; private set; }
    public void Activate() => IsOpen = true;
    public void Finish(RemoteConsentOutcome outcome)
    {
        if (!IsOpen) return;
        IsOpen = false;
        onOutcome(outcome);
    }

    /// An answer that was already on its way when the window closed.
    public void AnswerLate(RemoteConsentOutcome outcome) => onOutcome(outcome);
}

internal sealed class FakeGuard : IRemoteGuard
{
    public bool HotkeyRegistered => true;
    public Action<RemoteStopReason>? OnStop;
    public volatile bool Disposed;
    public void Arm(Action<RemoteStopReason> onStop) => OnStop = onStop;
    public void Dispose() => Disposed = true;
}

/// <summary>A controller's world, with every window and device in it recorded.</summary>
internal sealed class FakeShell : IRemoteDesktopShell
{
    private readonly object _ui = new();

    public List<FakeCapture> Captures { get; } = [];
    public List<FakeEncoder> Encoders { get; } = [];
    public List<FakeDecoder> Decoders { get; } = [];
    public List<FakeViewer> Viewers { get; } = [];
    public List<FakeIndicator> Indicators { get; } = [];
    public List<FakePrompt> Prompts { get; } = [];
    public List<FakeGuard> Guards { get; } = [];
    public List<RemoteAuditRecord> Audit { get; } = [];
    public List<SyntheticInput> Injected { get; } = [];
    public Exception? CaptureFails { get; set; }

    public bool Run(Action work)
    {
        lock (_ui) work();
        return true;
    }

    public IRemoteViewer MakeViewer(string peerName) => Added(Viewers, new FakeViewer());
    public IRemoteHostIndicator MakeIndicator(string peerName, DateTime startedAt) =>
        Added(Indicators, new FakeIndicator());
    public IRemotePrompt MakePrompt(RemoteConsentRequest request,
                                    Action<RemoteConsentOutcome> onOutcome) =>
        Added(Prompts, new FakePrompt(request, onOutcome));
    public IRemoteGuard MakeGuard() => Added(Guards, new FakeGuard());

    public RemoteDesktopSession MakeSession(Action<RemoteAuditRecord> appendAudit) => new(
        record => { lock (Audit) Audit.Add(record); appendAudit(record); },
        _ => CaptureFails is { } ex ? throw ex : Added(Captures, new FakeCapture()),
        (width, height) => Added(Encoders, new FakeEncoder(width, height)),
        () => Added(Decoders, new FakeDecoder()),
        input => { lock (Injected) Injected.Add(input); });

    private static T Added<T>(List<T> list, T item)
    {
        lock (list) list.Add(item);
        return item;
    }
}

/// <summary>Two ends of one connection, in memory.</summary>
internal sealed class PipeLink : IMediaLink
{
    private readonly object _gate = new();
    private readonly Queue<byte> _inbox = [];
    private PipeLink? _other;
    private bool _closed;

    public string PeerIP { get; private init; } = "";
    public bool IsClosed { get { lock (_gate) return _closed; } }

    public static (PipeLink A, PipeLink B) Pair()
    {
        var a = new PipeLink { PeerIP = "10.0.0.1" };
        var b = new PipeLink { PeerIP = "10.0.0.2", _other = a };
        a._other = b;
        return (a, b);
    }

    public MediaLinkRead ReadExact(byte[] buffer, int count)
    {
        lock (_gate)
        {
            while (_inbox.Count < count && !_closed) Monitor.Wait(_gate);
            if (_inbox.Count < count) return MediaLinkRead.Closed;
            for (int i = 0; i < count; i++) buffer[i] = _inbox.Dequeue();
            return MediaLinkRead.Ok;
        }
    }

    public bool WriteAll(ReadOnlySpan<byte> bytes)
    {
        if (IsClosed) return false;
        var other = _other!;
        lock (other._gate)
        {
            if (other._closed) return false;
            foreach (byte b in bytes) other._inbox.Enqueue(b);
            Monitor.PulseAll(other._gate);
            return true;
        }
    }

    public void ShutdownAndClose()
    {
        Close();
        _other!.Close();
    }

    private void Close() { lock (_gate) { _closed = true; Monitor.PulseAll(_gate); } }
}
