using LanMessenger.Core.Networking.Media;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

// The session's own decisions, with the screen, the encoder and the decoder
// played by the test. Mirror of RemoteDesktopSessionTests.swift where the two
// platforms share a behaviour; the capture loop is Windows only.
[TestClass]
public class RemoteDesktopSessionTests
{
    private readonly List<FakeCapture> _captures = [];
    private readonly List<FakeEncoder> _encoders = [];
    private readonly FakeDecoder _decoder = new();
    private readonly List<MediaControlMessage> _control = [];
    private readonly List<RemoteAuditRecord> _audit = [];
    private readonly List<RemoteStopReason> _ended = [];
    private readonly List<SyntheticInput> _injected = [];
    private bool _encoderFails;
    private RemoteDesktopSession? _session;

    [TestCleanup]
    public void Cleanup() => _session?.Dispose();

    private FakeCapture Capture => _captures[^1];
    private FakeEncoder Encoder => _encoders[^1];

    private RemoteDesktopSession MakeSession()
    {
        var session = new RemoteDesktopSession(
            record => { lock (_audit) _audit.Add(record); },
            _ => { var c = new FakeCapture(); _captures.Add(c); return c; },
            (width, height) =>
            {
                if (_encoderFails) throw new InvalidOperationException("no encoder");
                // The old one has to be gone before the next starts: a frame of
                // the old size after one of the new is a garbled picture.
                Assert.IsTrue(_encoders.All(e => e.Disposed), "two encoders at once");
                var e = new FakeEncoder(width, height);
                _encoders.Add(e);
                return e;
            },
            () => _decoder,
            input => { lock (_injected) _injected.Add(input); });
        session.OnControlMessage = message => { lock (_control) _control.Add(message); };
        session.OnEnded = reason => { lock (_ended) _ended.Add(reason); };
        _session = session;
        return session;
    }

    private RemoteDesktopSession Hosting()
    {
        var session = MakeSession();
        session.StartHosting("Mac");
        return session;
    }

    private List<MediaControlMessage> Sent(string type)
    {
        lock (_control) return _control.Where(m => m.Type == type).ToList();
    }

    private int EndedCount { get { lock (_ended) return _ended.Count; } }

    // ---- The desktop going away --------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public void AUacPromptPausesTheSessionAndTellsTheViewer()
    {
        Hosting();
        Capture.Change(1);
        Wait.Until(() => Encoder.Encoded.Count == 1, "nothing was captured to begin with");

        Capture.Lose(secureDesktop: true);
        Wait.Until(() => Sent("host_state").Count == 1, "the viewer was not told");
        Assert.IsTrue(Sent("host_state")[0].State!.SecureDesktop);

        // Retrying without a pause took a whole core and filled the log.
        Thread.Sleep(700);
        Assert.IsTrue(Capture.RecoverAttempts is > 1 and < 10,
                      $"{Capture.RecoverAttempts} attempts in 700ms");

        Capture.CanRecover = true;
        Wait.Until(() => Encoder.Encoded.Any(e => e.Picture == 0xEE), "the picture never came back");
        Wait.Until(() => Sent("host_state").Count == 2, "the viewer still thinks it is up");
        Assert.IsFalse(Sent("host_state")[1].State!.SecureDesktop);
        Assert.AreEqual(1, _encoders.Count, "the size had not changed");
        Assert.AreEqual(0, EndedCount);
    }

    [TestMethod]
    [Timeout(30_000)]
    public void ADesktopThatNeverComesBackEndsTheSessionOnce()
    {
        var session = MakeSession();
        session.CaptureFaultLimitMs = 300;
        session.StartHosting("Mac");
        Capture.Lose(secureDesktop: false);

        Wait.Until(() => EndedCount > 0, "it retried for ever");
        Thread.Sleep(100);
        CollectionAssert.AreEqual(new[] { RemoteStopReason.Error }, _ended);
        Assert.IsFalse(session.IsRunning);
        Assert.IsTrue(Capture.Disposed);
        Assert.IsTrue(Encoder.Disposed);
    }

    [TestMethod]
    [Timeout(30_000)]
    public void StoppingWhileTheDesktopIsGoneDoesNotWaitForTheRetry()
    {
        var session = Hosting();
        Capture.Lose(secureDesktop: true);
        Wait.Until(() => Capture.RecoverAttempts >= 4, "it stopped retrying");
        var clock = System.Diagnostics.Stopwatch.StartNew();
        session.Stop(RemoteStopReason.UserStopped);
        Assert.IsTrue(clock.ElapsedMilliseconds < 400, $"Stop took {clock.ElapsedMilliseconds}ms");
    }

    [TestMethod]
    [Timeout(30_000)]
    public void AResolutionChangeRebuildsTheEncoderAndMovesTheClicks()
    {
        var session = Hosting();
        session.GrantControl();
        Assert.AreEqual(1, Sent("video_config").Count);

        Capture.NextSurface = new CaptureSurface(100, 50, 32, 24);
        Capture.CanRecover = true;
        Capture.Lose(secureDesktop: false);

        Wait.Until(() => _encoders.Count == 2 && Encoder.Encoded.Count > 0,
                   "the new size was never encoded");
        Assert.AreEqual((32, 24), (Encoder.Width, Encoder.Height));
        Assert.IsTrue(_encoders[0].Disposed);
        Assert.AreEqual((32, 24), (Sent("video_config")[^1].Config!.Width,
                                   Sent("video_config")[^1].Config!.Height));
        Assert.AreEqual((32, 24), (session.Width, session.Height));

        // A late fault from the encoder that was replaced is not this one's.
        _encoders[0].OnFatalError?.Invoke("late");
        Thread.Sleep(100);
        Assert.IsTrue(session.IsRunning);
    }

    [TestMethod]
    [Timeout(30_000)]
    public void AMoveWithoutAResizeKeepsTheEncoder()
    {
        Hosting();
        Capture.NextSurface = new CaptureSurface(-64, 0, 64, 48);
        Capture.CanRecover = true;
        Capture.Lose(secureDesktop: false);
        Wait.Until(() => Encoder.Encoded.Count > 0, "it never came back");
        Assert.AreEqual(1, _encoders.Count);
    }

    // ---- Faults ------------------------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public void AnEncoderFaultEndsTheSession()
    {
        var session = Hosting();
        Encoder.OnFatalError!.Invoke("stopped producing frames");
        Wait.Until(() => EndedCount == 1, "the session outlived its encoder");
        Assert.AreEqual(RemoteStopReason.Error, _ended[0]);
        Assert.IsFalse(session.IsRunning);
    }

    [TestMethod]
    public void ASessionThatCannotStartLeavesNothingBehind()
    {
        _encoderFails = true;
        var session = MakeSession();
        Assert.ThrowsException<InvalidOperationException>(() => session.StartHosting("Mac"));

        Assert.IsFalse(session.IsRunning);
        Assert.IsTrue(Capture.Disposed);
        session.Stop(RemoteStopReason.Error);
        Assert.AreEqual(0, _audit.Count, "it never shared a screen, so it never stopped");
    }

    // ---- Every change arrives ----------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public void TheLastChangeOfABurstIsSent()
    {
        // Two changes inside one slot, then stillness. The second was thrown away
        // and the viewer looked at the first for as long as nothing moved.
        Hosting();
        for (byte picture = 1; picture <= 9; picture += 2)
        {
            byte last = (byte)(picture + 1);
            Capture.Change(picture);
            Wait.Until(() => Encoder.Encoded.Any(e => e.Picture == picture), "the first was not sent");
            Capture.Change(last);
            Wait.Until(() => Encoder.Encoded.Any(e => e.Picture == last),
                       $"change {last} was dropped", 1000);
        }
    }

    [TestMethod]
    [Timeout(30_000)]
    public void AFrameTheEncoderHadNoRoomForIsOfferedAgain()
    {
        Hosting();
        Encoder.Refusals = 2;
        Capture.Change(7);
        Wait.Until(() => Encoder.Encoded.Count == 1, "the refused frame was never sent");
        Assert.AreEqual(7, Encoder.Encoded[0].Picture);
        Assert.AreEqual(Encoder.LastRefusedCaptureUs, Encoder.Encoded[0].CaptureUs,
                        "it is as old as it is, and the latency figure should say so");
        Thread.Sleep(200);
        Assert.AreEqual(1, Encoder.Encoded.Count, "once is enough");
    }

    // ---- Keyframes ---------------------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public void AKeyframeIsSentEvenWhenNothingOnScreenMoves()
    {
        var session = Hosting();
        Capture.Change(3);
        Wait.Until(() => Encoder.Encoded.Count == 1, "nothing was captured");

        session.AcceptControl(MediaControlMessage.KeyframeRequest("stalled"));
        Wait.Until(() => Encoder.Encoded.Count == 2, "the viewer is still waiting for it");
        Assert.AreEqual(((byte)3, true), (Encoder.Encoded[1].Picture, Encoder.Encoded[1].Keyframe));
        Assert.IsTrue(Encoder.Encoded[1].CaptureUs > Encoder.Encoded[0].CaptureUs);
    }

    [TestMethod]
    [Timeout(30_000)]
    public void ADroppedFrameIsRepairedOnceASecond()
    {
        var session = Hosting();
        Capture.Change(3);
        Wait.Until(() => Encoder.Encoded.Count == 1, "nothing was captured");

        session.NoteVideoDropped(replacedByKeyframe: true);
        Thread.Sleep(200);
        Assert.AreEqual(1, Encoder.Encoded.Count, "a keyframe took its place already");

        // A congested link drops frame after frame, and a keyframe is the
        // largest thing there is to send on it.
        for (int i = 0; i < 6; i++)
        {
            session.NoteVideoDropped(replacedByKeyframe: false);
            Thread.Sleep(50);
        }
        Assert.AreEqual(1, Encoder.Encoded.Count(e => e.Keyframe));
        Wait.Until(() => Encoder.Encoded.Count(e => e.Keyframe) == 2, "the later ones were forgotten");
    }

    [TestMethod]
    [Timeout(30_000)]
    public void AViewerAsksForAKeyframeAtMostOnceASecond()
    {
        var session = MakeSession();
        session.StartViewing("Mac", new FakeViewer());

        for (int i = 0; i < 5; i++) _decoder.OnKeyframeNeeded!("stalled");
        Assert.AreEqual(1, Sent("keyframe_request").Count);

        // The later ones become one, a second after the first. Never none: the
        // decoder asks once per stall and does not repeat itself.
        Thread.Sleep(300);
        Assert.AreEqual(1, Sent("keyframe_request").Count);
        Wait.Until(() => Sent("keyframe_request").Count == 2, "the second stall was forgotten", 3000);
    }

    // ---- Control -----------------------------------------------------------

    [TestMethod]
    public void RevokingLiftsWhatIsHeldAndRefusesWhatFollows()
    {
        var session = Hosting();
        session.GrantControl();
        byte[] press = RemoteInputCodec.Encode([
            RemoteInputRecord.PointerButton(RemotePointerButton.Left, true, 0.5f, 0.5f),
            RemoteInputRecord.Key(0x04, true, false, RemoteInputModifiers.None),
        ]);
        session.AcceptInput(press);
        int before = _injected.Count;

        Assert.IsTrue(session.RevokeControl());
        Assert.AreEqual(1, Sent("control_revoke").Count);
        Assert.AreEqual(2, _injected.Count - before, "one key and one button to lift");

        session.AcceptInput(press);
        Assert.AreEqual(2, _injected.Count - before, "input after the revoke was used");
    }

    [TestMethod]
    public void EndingTheSessionLiftsWhatIsHeld()
    {
        var session = Hosting();
        session.GrantControl();
        session.AcceptInput(RemoteInputCodec.Encode([
            RemoteInputRecord.PointerButton(RemotePointerButton.Left, true, 0.5f, 0.5f)]));
        session.Stop(RemoteStopReason.UserStopped);
        Assert.AreEqual(0x0004u, _injected[^1].Flags, "the left button was left down");
    }

    [TestMethod]
    public void ControlIsAskedAboutOnlyWhileThereIsSomethingToAsk()
    {
        var session = Hosting();
        int asked = 0;
        session.OnControlRequested = () => asked++;
        session.AcceptControl(MediaControlMessage.ControlRequest());
        Assert.AreEqual(1, asked);
        session.GrantControl();
        session.AcceptControl(MediaControlMessage.ControlRequest());
        Assert.AreEqual(1, asked, "it already has it");
        session.Stop(RemoteStopReason.UserStopped);
        session.AcceptControl(MediaControlMessage.ControlRequest());
        Assert.AreEqual(1, asked, "there is no session to control");
    }

    [TestMethod]
    public void AViewerPassesOnWhatTheHostSaysAboutItself()
    {
        var session = MakeSession();
        var states = new List<RemoteHostState>();
        session.OnHostState = states.Add;
        session.StartViewing("Mac", new FakeViewer());
        session.AcceptControl(MediaControlMessage.Host(new RemoteHostState { Locked = true }));
        Assert.AreEqual(1, states.Count);
        Assert.IsTrue(states[0].Locked);
    }
}
