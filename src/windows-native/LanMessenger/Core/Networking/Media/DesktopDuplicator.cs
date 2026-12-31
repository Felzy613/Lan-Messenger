using LanMessenger.Core.Services;
using SharpGen.Runtime;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;

namespace LanMessenger.Core.Networking.Media;

// Windows screen capture, via DXGI Desktop Duplication.
//
// The counterpart of ScreenCaptureSource.swift, and it shares that file's most
// important property: **it is change-driven, not 30 fps**. DXGI_ERROR_WAIT_TIMEOUT
// means nothing on screen changed. It is not an error, it is not a dropped
// frame, and it is not a reason to emit anything. A screen nobody is touching
// produces no frames indefinitely, and every layer above has to treat that as
// normal — which is why the keepalive and stats sub-channels exist.
//
// Three DXGI failures need distinct handling and look alike if you do not know
// them apart:
//
//   WAIT_TIMEOUT   (0x887A0027) nothing changed. Normal. Try again.
//   ACCESS_LOST    (0x887A0026) desktop switch or mode change. Full
//                               re-enumeration, not just a re-acquire.
//   ACCESS_DENIED  (0x887A002B, or E_ACCESSDENIED 0x80070005 from
//                               DuplicateOutput) the secure desktop is up — a
//                               UAC prompt or the lock screen. Persists. Back
//                               off and retry; this is also what host_state
//                               reports to the viewer.
//   UNSUPPORTED    (0x887A0004) the device was created on the wrong adapter for
//                               this output. CaptureTargetSelector exists to
//                               make this unreachable.
//
// Rebuilding can fail too, and during a UAC prompt it always does: ACCESS_LOST
// arrives as the secure desktop comes up, and DuplicateOutput is then refused
// until it goes. So a failure here only reports Lost. The capture loop owns the
// retries, their pacing and the decision to give up — see CaptureRecovery.
//
// The pointer is the other asymmetry with macOS. ScreenCaptureKit composites the
// cursor into the frame when asked; Desktop Duplication excludes it and hands
// the shape over separately — and only when it *changes*, which the WS0 probe
// showed as pointerShapeBytes=0 on the first acquire. A loop that reads the
// shape per frame draws nothing on most frames, so the last one has to be cached.

public sealed class DesktopCaptureException(string message) : Exception(message);

/// One captured frame, already converted to the NV12 the encoder wants.
public sealed class CapturedFrame
{
    public required byte[] Nv12 { get; init; }
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required int Stride { get; init; }
    public required ulong CaptureUs { get; init; }

    /// The same picture with a new timestamp, for a screen that has not changed
    /// since. Shares the buffer.
    public CapturedFrame At(ulong captureUs) => new()
    {
        Nv12 = Nv12, Width = Width, Height = Height, Stride = Stride, CaptureUs = captureUs,
    };

    // Nv12 above is a shared buffer, reused for every frame, and is valid only
    // until the next picture is converted. The encoder copies it into an MF
    // sample before returning, and the capture loop offers it again only while
    // it is still the last one.
}

public sealed class DesktopDuplicator : IRemoteCaptureSource
{
    private const int DXGI_ERROR_WAIT_TIMEOUT  = unchecked((int)0x887A0027);
    private const int DXGI_ERROR_ACCESS_LOST   = unchecked((int)0x887A0026);
    private const int DXGI_ERROR_ACCESS_DENIED = unchecked((int)0x887A002B);
    private const int E_ACCESSDENIED           = unchecked((int)0x80070005);

    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private IDXGIOutputDuplication? _duplication;
    private ColorConverter? _converter;
    /// The last picture that arrived before its slot, on the GPU. Copying one
    /// there is cheap; converting it is not, which is the point of waiting.
    private ID3D11Texture2D? _kept;
    private bool _hasKept;
    private ulong _keptCaptureUs;

    private readonly string? _preferredDisplay;
    private CaptureTarget? _target;
    private volatile CaptureSurface _surface = new(0, 0, 0, 0);

    /// True while the secure desktop is up. Surfaced to the viewer as
    /// host_state rather than left as a frozen picture with no explanation.
    public bool SecureDesktopActive { get; private set; }

    public string LastFailure { get; private set; } = "";

    /// <summary>What is being captured, and where it starts on the virtual desktop.</summary>
    /// <remarks>
    /// The origin is zero for a single-monitor machine, and for the primary
    /// display of most multi-monitor ones — which is exactly why assuming zero
    /// survives testing and then puts the pointer on the wrong monitor at
    /// somebody else's desk. All of it can change when the display does.
    /// </remarks>
    public CaptureSurface Surface => _surface;
    public string DisplayName => _target?.Output.DeviceName ?? "";

    public DesktopDuplicator(string? preferredDisplay = null)
    {
        _preferredDisplay = preferredDisplay;
        try { Start(); }
        catch { Release(); throw; }
        LanLogger.Remote("capture_started",
            reason: $"{DisplayName} {_surface.Width}x{_surface.Height} at ({_surface.X},{_surface.Y}) "
                  + $"adapter={_target?.Adapter.Description}");
    }

    /// <summary>One attempt to get the desktop back. The caller paces these.</summary>
    public bool TryRecover()
    {
        try
        {
            Start();
            return true;
        }
        catch (Exception ex)
        {
            // Nothing half-built is left behind to be mistaken for a working one.
            Release();
            NoteLost(ex is SharpGenException sharp ? sharp.ResultCode.Code : 0, ex.Message);
            return false;
        }
    }

    private void NoteLost(int code, string detail)
    {
        LastFailure = code == 0 ? detail : $"0x{code:X8}";
        if (code is DXGI_ERROR_ACCESS_DENIED or E_ACCESSDENIED) SecureDesktopActive = true;
        // ACCESS_LOST says the desktop changed, not which one is up now.
        else if (code != DXGI_ERROR_ACCESS_LOST) SecureDesktopActive = false;
    }

    /// Builds the device and duplication. Also the recovery path: ACCESS_LOST
    /// requires full re-enumeration because the output itself may be gone.
    private void Start()
    {
        Release();

        var adapters = EnumerateAdapters();
        var result = CaptureTargetSelector.Select(adapters, _preferredDisplay);
        if (!result.Success)
        {
            throw new DesktopCaptureException($"nothing to capture: {result.Failure}");
        }

        var target = result.Target!.Value;
        _target = target;

        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        if (factory.EnumAdapters1((uint)target.Adapter.Index, out IDXGIAdapter1 adapter).Failure)
        {
            throw new DesktopCaptureException($"adapter {target.Adapter.Index} vanished");
        }

        using (adapter)
        {
            // The device MUST be created on the adapter that owns this output.
            // Creating on adapter 0 regardless is what fails with
            // DXGI_ERROR_UNSUPPORTED on every hybrid-graphics laptop.
            var hr = D3D11.D3D11CreateDevice(
                adapter, DriverType.Unknown,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                [FeatureLevel.Level_11_1, FeatureLevel.Level_11_0],
                out ID3D11Device? device);

            if (hr.Failure || device is null)
            {
                throw new DesktopCaptureException($"D3D11CreateDevice 0x{hr.Code:X8}");
            }
            _device = device;
            _context = device.ImmediateContext;

            // Media Foundation calls in from its own threads. Without this the
            // driver crashes sporadically, with no useful diagnostic.
            using (var multithread = device.QueryInterfaceOrNull<ID3D11Multithread>())
            {
                multithread?.SetMultithreadProtected(true);
            }

            IDXGIOutput? output = null;
            for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput candidate).Success; o++)
            {
                if (candidate.Description.DeviceName == target.Output.DeviceName)
                {
                    output = candidate;
                    break;
                }
                candidate.Dispose();
            }
            if (output is null) throw new DesktopCaptureException("the output vanished");

            int originX, originY;
            using (output)
            using (var output1 = output.QueryInterface<IDXGIOutput1>())
            {
                // Where this display sits on the virtual desktop. Needed by the
                // input injector: a normalized coordinate means "somewhere on
                // the shared display", and turning that into a virtual-desktop
                // pixel is impossible without knowing where the display starts.
                var coordinates = output.Description.DesktopCoordinates;
                originX = coordinates.Left;
                originY = coordinates.Top;

                _duplication = output1.DuplicateOutput(device);
            }

            var bounds = target.Output;
            _converter = new ColorConverter(_device!, _context!, bounds.Width, bounds.Height);
            // Last, and all at once: until now the old one is still the truth.
            _surface = new CaptureSurface(originX, originY, bounds.Width, bounds.Height);
        }
    }

    private static List<GpuAdapterInfo> EnumerateAdapters()
    {
        var adapters = new List<GpuAdapterInfo>();
        using var factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();

        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1 adapter).Success; a++)
        {
            using (adapter)
            {
                var desc = adapter.Description1;
                var outputs = new List<DisplayOutputInfo>();
                for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput output).Success; o++)
                {
                    using (output)
                    {
                        var od = output.Description;
                        outputs.Add(new DisplayOutputInfo(
                            (int)o, od.DeviceName,
                            od.DesktopCoordinates.Right - od.DesktopCoordinates.Left,
                            od.DesktopCoordinates.Bottom - od.DesktopCoordinates.Top,
                            od.AttachedToDesktop));
                    }
                }
                adapters.Add(new GpuAdapterInfo((int)a, desc.Description?.Trim() ?? "",
                                                (uint)desc.VendorId,
                                                (long)desc.DedicatedVideoMemory, outputs));
            }
        }
        return adapters;
    }

    /// Everything a capturable display list needs, for the display_list control
    /// message.
    public static List<RemoteDisplayInfo> EnumerateDisplays()
    {
        var capturable = CaptureTargetSelector.EnumerateCapturable(EnumerateAdapters());
        var displays = new List<RemoteDisplayInfo>();
        foreach (var d in capturable)
        {
            displays.Add(new RemoteDisplayInfo
            {
                DisplayId = (uint)d.Index, Width = d.Width, Height = d.Height,
                IsPrimary = displays.Count == 0, Name = d.DeviceName,
            });
        }
        return displays;
    }

    /// Desktop frames the compositor produced since we last asked. Anything
    /// above 1 is screen updates we are not sending — the cost of pacing.
    public uint AccumulatedFrames { get; private set; }

    /// How old the last frame already was when we collected it, in
    /// microseconds. Pure waiting: it happened before we touched the frame.
    public ulong FrameAgeUs { get; private set; }

    /// How long the last frame spent in colour conversion, in microseconds.
    /// Read by the capture loop for its stats line: this is the single most
    /// expensive step per frame and the first place to look when the loop
    /// cannot make its slot.
    public ulong ConvertUs { get; private set; }

    public string StatsSummary =>
        $"accum={AccumulatedFrames} age_ms={FrameAgeUs / 1000} convert_us={ConvertUs}";

    private static ulong NowUs() =>
        (ulong)(Stopwatch.GetTimestamp() / (Stopwatch.Frequency / 1_000_000L));

    /// Acquires the next desktop frame.
    ///
    /// Unchanged is the ordinary case and must not be treated as failure.
    /// `timeoutMs` bounds the wait so the caller's loop stays responsive to a
    /// stop request.
    ///
    /// Whether to pay for the colour conversion is decided by `due`, after the
    /// frame has arrived. Duplication has to be drained either way — a frame
    /// that is not released blocks the next acquire — and the conversion is the
    /// expensive half. A frame that is not due is kept on the GPU, never thrown
    /// away: it may be the last one for minutes.
    public CaptureOutcome TryCapture(int timeoutMs, Func<bool> due, out CapturedFrame? frame)
    {
        frame = null;
        var duplication = _duplication;
        if (duplication is null) return CaptureOutcome.Lost;

        IDXGIResource? resource = null;
        bool acquired = false;
        try
        {
            var hr = duplication.AcquireNextFrame((uint)timeoutMs, out var info, out resource);

            if (hr.Code == DXGI_ERROR_WAIT_TIMEOUT)
            {
                // Nothing changed. Not an error, not a dropped frame.
                return CaptureOutcome.Unchanged;
            }
            if (hr.Failure)
            {
                // Whatever it was, this duplication is finished: every failure
                // other than a timeout repeats until it is built again.
                NoteLost(hr.Code, "");
                return CaptureOutcome.Lost;
            }
            acquired = true;
            SecureDesktopActive = false;
            if (resource is null) return CaptureOutcome.Unchanged;

            // The compositor's own timestamp for this desktop frame, not the
            // moment we got round to collecting it.
            //
            // AcquireNextFrame returns the newest frame, which may already be
            // most of an interval old — we only ask 30 times a second, and the
            // desktop composes faster than that. Stamping "now" hides that age,
            // and it is real latency: the user is comparing against when the
            // screen actually changed, which is what LastPresentTime records.
            //
            // It is a QPC value, the same clock and units Stopwatch uses here,
            // so no conversion beyond the divide. Zero means nothing was
            // presented — a mouse-only update — and then "now" is the honest
            // answer rather than 1601.
            ulong captureUs = info.LastPresentTime > 0
                ? (ulong)(info.LastPresentTime / (Stopwatch.Frequency / 1_000_000L))
                : NowUs();
            AccumulatedFrames = info.AccumulatedFrames;
            FrameAgeUs = NowUs() - captureUs;

            using var texture = resource.QueryInterface<ID3D11Texture2D>();
            if (!due())
            {
                // Zero means only the pointer moved, and the pointer is not in
                // the picture: whatever is owed or was sent is still right.
                if (info.LastPresentTime == 0) return CaptureOutcome.Unchanged;
                Keep(texture, captureUs);
                return CaptureOutcome.Kept;
            }

            // Newer than anything kept.
            _hasKept = false;
            frame = Convert(texture, captureUs);
            return frame is null ? CaptureOutcome.Unchanged : CaptureOutcome.Frame;
        }
        catch (SharpGenException ex)
        {
            NoteLost(ex.ResultCode.Code, "");
            return CaptureOutcome.Lost;
        }
        finally
        {
            resource?.Dispose();
            if (acquired)
            {
                try { duplication.ReleaseFrame(); } catch { /* lost; the next acquire says so */ }
            }
        }
    }

    private void Keep(ID3D11Texture2D texture, ulong captureUs)
    {
        if (_kept is null)
        {
            var source = texture.Description;
            _kept = _device!.CreateTexture2D(new Texture2DDescription
            {
                Width = source.Width, Height = source.Height, MipLevels = 1, ArraySize = 1,
                Format = source.Format,
                SampleDescription = new SampleDescription(1, 0),
                Usage = ResourceUsage.Default,
                // What the video processor asks of a texture it reads from.
                BindFlags = BindFlags.RenderTarget | BindFlags.ShaderResource,
                CPUAccessFlags = CpuAccessFlags.None,
            });
        }
        _context!.CopyResource(_kept, texture);
        _keptCaptureUs = captureUs;
        _hasKept = true;
    }

    /// <summary>The picture that arrived too soon, now that its slot has come.</summary>
    public CapturedFrame? ConvertKept()
    {
        if (!_hasKept || _kept is null) return null;
        _hasKept = false;
        return Convert(_kept, _keptCaptureUs);
    }

    private CapturedFrame? Convert(ID3D11Texture2D texture, ulong captureUs)
    {
        ulong started = NowUs();
        var nv12 = _converter!.Convert(texture, out int stride);
        if (nv12 is null) return null;
        // From here, not from the frame's own timestamp — otherwise this
        // silently includes the frame's age and reads three times too high.
        ConvertUs = NowUs() - started;

        return new CapturedFrame
        {
            Nv12 = nv12, Width = _surface.Width, Height = _surface.Height, Stride = stride,
            // The host clock in microseconds, carried verbatim into the
            // media frame header. Taken at acquire rather than at delivery:
            // the difference is the time the frame spent being converted,
            // which is exactly the latency the measurement exists to catch.
            CaptureUs = captureUs,
        };
    }

    private void Release()
    {
        _converter?.Dispose(); _converter = null;
        _kept?.Dispose(); _kept = null;
        _hasKept = false;
        _duplication?.Dispose(); _duplication = null;
        _context?.Dispose(); _context = null;
        _device?.Dispose(); _device = null;
    }

    public void Dispose() => Release();
}
