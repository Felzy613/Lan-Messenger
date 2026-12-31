using LanMessenger.Core.Crypto;
using LanMessenger.Core.Networking.Media;
using LanMessenger.Core.Services;
using LanMessenger.UI.RemoteDesktop;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace LanMessenger.Tests;

// Which session a click, a prompt or a fault belongs to, and whether everything
// goes when it goes. The transport is real, over an in-memory connection; the
// windows, the screen and the codec are not.
[TestClass]
public class RemoteDesktopControllerTests
{
    private readonly FakeShell _shell = new();
    private readonly RemoteDesktopController _controller;
    private readonly List<(string SessionId, RemoteStopReason Reason)> _announced = [];
    private readonly List<string> _sessions = [];

    public RemoteDesktopControllerTests()
    {
        _controller = new RemoteDesktopController(_shell);
        _controller.AnnounceEnd = (id, _, reason) => { lock (_announced) _announced.Add((id, reason)); };
    }

    [TestCleanup]
    public void Cleanup()
    {
        _controller.Stop(RemoteStopReason.AppQuit);
        foreach (string id in _sessions) Registry.Remove(id);
    }

    private static RemoteSessionRegistry Registry => RemoteDesktopService.Shared.Registry;

    private static RemoteSessionKeys Keys() => new(
        new byte[32], new byte[32], new byte[4], new byte[4], new byte[32]);

    /// <summary>A viewer's end of a connection that this host has accepted.</summary>
    private sealed class Peer
    {
        public required string SessionId { get; init; }
        public required string Key { get; init; }
        public required MediaSession Host { get; init; }
        public required MediaSession Media { get; init; }
        public required PipeLink HostLink { get; init; }
        public List<string> Received { get; } = [];
        public int Pictures;

        public void Say(MediaControlMessage message) => Media.Submit(
            new MediaOutboundFrame(MediaChannel.Control, MediaControlCodec.Encode(message), 0));
        public int Heard(string type) { lock (Received) return Received.Count(t => t == type); }
    }

    /// <summary>Everything up to and including the peer's media_attach.</summary>
    private Peer Attach(string name = "Mac", bool armed = true)
    {
        string id = RemoteSessionCrypto.NewSessionId();
        string key = Convert.ToBase64String(Guid.NewGuid().ToByteArray().Concat(new byte[16]).ToArray());
        _sessions.Add(id);

        Registry.Open(id, key, "10.0.0.2", RemoteSessionRole.Responder, Keys());
        if (armed) _controller.ArmHosting(id, name, "10.0.0.2");
        Registry.Admit(id, key);

        var (ours, theirs) = PipeLink.Pair();
        var host = new MediaSession(id, key, "10.0.0.2", RemoteSessionRole.Responder, Keys(), ours);
        // As RemoteDesktopService.AttachInbound does it.
        host.OnClosed = _ => Registry.Remove(id);
        Registry.Register(host);
        host.Start();

        var media = new MediaSession(id, key, "10.0.0.1", RemoteSessionRole.Initiator, Keys(), theirs);
        var peer = new Peer { SessionId = id, Key = key, Host = host, Media = media, HostLink = ours };
        media.OnFrame = frame =>
        {
            if (frame.Channel == MediaChannel.Video) Interlocked.Increment(ref peer.Pictures);
            if (frame.Channel != MediaChannel.Control || frame.Payload.Length == 0) return;
            string type = MediaControlCodec.Decode(frame.Payload).Type;
            lock (peer.Received) peer.Received.Add(type);
        };
        media.Start();
        return peer;
    }

    private Peer Host(string name = "Mac")
    {
        var peer = Attach(name);
        _controller.BeginHosting(peer.SessionId, peer.Host);
        Assert.IsTrue(_controller.IsRunning);
        return peer;
    }

    private void AssertNothingIsLeft(Peer peer)
    {
        Assert.IsFalse(_controller.IsRunning);
        Assert.IsFalse(_controller.IsBusy);
        Assert.IsFalse(peer.Host.IsRunning, "the channel was left open");
        Assert.IsTrue(peer.HostLink.IsClosed);
        Assert.IsNull(Registry.InFlightSessionId(peer.Key), "the peer's next invite would be refused");
        Assert.IsNull(Registry.Session(peer.SessionId));
        Assert.IsTrue(_shell.Captures.All(c => c.Disposed), "the screen is still being read");
        Assert.IsTrue(_shell.Guards.All(g => g.Disposed));
        Assert.IsTrue(_shell.Indicators.All(i => !i.IsShown));
        Assert.IsTrue(_shell.Prompts.All(p => !p.IsOpen));
    }

    // ---- Every end is the whole end ----------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public void AnEncoderFaultClosesTheChannelToo()
    {
        // It used to close the windows and nothing else: the peer went on
        // watching a dead channel, and its next invite was refused as busy.
        var peer = Host();
        Assert.IsTrue(_shell.Indicators[0].IsShown);
        _shell.Encoders[0].OnFatalError!("stopped producing frames");

        Wait.Until(() => { lock (_announced) return _announced.Count == 1; }, "the peer was not told");
        Wait.Until(() => _shell.Guards[0].Disposed && !_shell.Indicators[0].IsShown, "half ended");
        Assert.AreEqual((peer.SessionId, RemoteStopReason.Error), _announced[0]);
        AssertNothingIsLeft(peer);
    }

    [TestMethod]
    [Timeout(30_000)]
    public void ACaptureFaultClosesTheChannelToo()
    {
        var peer = Host();
        _shell.Captures[0].Throws = new InvalidOperationException("device removed");
        Wait.Until(() => { lock (_announced) return _announced.Count == 1; }, "the peer was not told");
        Wait.Until(() => _shell.Guards[0].Disposed && !_shell.Indicators[0].IsShown, "half ended");
        AssertNothingIsLeft(peer);
    }

    [TestMethod]
    [Timeout(30_000)]
    public void AViewerThatLeavesEndsTheSession()
    {
        var peer = Host();
        peer.Media.Stop();
        Wait.Until(() => !_controller.IsBusy, "nobody is watching and it is still shared");
        Wait.Until(() => _shell.Guards[0].Disposed && !_shell.Indicators[0].IsShown, "half ended");
        AssertNothingIsLeft(peer);

        // And the next one starts.
        var again = Host();
        Assert.IsTrue(_shell.Indicators[^1].IsShown);
        _shell.Indicators[^1].OnStopSharing!();
        AssertNothingIsLeft(again);
    }

    [TestMethod]
    [Timeout(30_000)]
    public void AViewerThatIsAlreadyGoneIsNeverCapturedFor()
    {
        var peer = Attach();
        peer.Media.Stop();
        Wait.Until(() => !peer.Host.IsRunning, "the closed connection was not noticed");

        _controller.BeginHosting(peer.SessionId, peer.Host);
        Assert.AreEqual(0, _shell.Captures.Count, "the screen was read for nobody");
        Assert.AreEqual(0, _shell.Audit.Count);
        AssertNothingIsLeft(peer);
    }

    [TestMethod]
    [Timeout(30_000)]
    public void AHostThatCannotCaptureSaysSoAndLeavesNoTrace()
    {
        _shell.CaptureFails = new InvalidOperationException("no display");
        var peer = Attach();
        _controller.BeginHosting(peer.SessionId, peer.Host);

        CollectionAssert.AreEqual(new[] { (peer.SessionId, RemoteStopReason.Error) }, _announced);
        Assert.AreEqual(0, _shell.Audit.Count, "history said the screen had been shared");
        AssertNothingIsLeft(peer);
    }

    // ---- One session at a time ---------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public void ASecondViewerIsRefusedWithoutDisturbingTheFirst()
    {
        var first = Host();
        var second = Attach("Somebody else");
        _controller.BeginHosting(second.SessionId, second.Host);

        Assert.IsTrue(second.HostLink.IsClosed, "the refused viewer was left waiting");
        Assert.IsNull(Registry.InFlightSessionId(second.Key));
        Assert.IsTrue(_controller.IsRunning);
        Assert.IsTrue(first.Host.IsRunning);
        Assert.AreEqual(1, _shell.Indicators.Count);

        _shell.Captures[0].Change(5);
        Wait.Until(() => first.Pictures > 0, "the first viewer lost its picture");
        Assert.AreEqual(0, second.Pictures);
    }

    [TestMethod]
    [Timeout(30_000)]
    public void AnAttachNobodyAgreedToIsClosed()
    {
        var peer = Attach(armed: false);
        _controller.BeginHosting(peer.SessionId, peer.Host);
        Assert.AreEqual(0, _shell.Captures.Count);
        AssertNothingIsLeft(peer);
    }

    [TestMethod]
    public void AScreenThatHasBeenPromisedIsBusyUntilTheOfferRunsOut()
    {
        string id = RemoteSessionCrypto.NewSessionId();
        _sessions.Add(id);
        Registry.Open(id, id, "10.0.0.2", RemoteSessionRole.Responder, Keys());
        _controller.ArmHosting(id, "Mac", "10.0.0.2");
        Assert.IsTrue(_controller.IsBusy);
        // Expired, or withdrawn by the peer. Either way the window goes.
        Registry.Cancel(id);
        Assert.IsFalse(_controller.IsBusy);
    }

    // ---- Control prompts ---------------------------------------------------

    [TestMethod]
    [Timeout(30_000)]
    public void AskingTenTimesIsOnePrompt()
    {
        var peer = Host();
        for (int i = 0; i < 10; i++) peer.Say(MediaControlMessage.ControlRequest());
        Wait.Until(() => _shell.Prompts.Count > 0, "no prompt");
        Thread.Sleep(150);
        Assert.AreEqual(1, _shell.Prompts.Count);
        Assert.AreEqual(peer.SessionId, _shell.Prompts[0].Request.SessionId);
        Assert.AreEqual(peer.Key, _shell.Prompts[0].Request.PeerPublicKeyB64);

        _shell.Prompts[0].Finish(RemoteConsentOutcome.Accepted);
        Wait.Until(() => peer.Heard("control_grant") == 1, "the viewer was not told");
        Assert.AreEqual(RemoteGrant.Control, _shell.Indicators[0].Grant);
        Assert.IsTrue(peer.Host.InputArmed);

        _shell.Indicators[0].OnStopControl!();
        Wait.Until(() => peer.Heard("control_revoke") == 1, "the viewer still thinks it has control");
        Assert.AreEqual(RemoteGrant.Viewing, _shell.Indicators[0].Grant);
        Assert.IsFalse(peer.Host.InputArmed);
    }

    [TestMethod]
    [Timeout(30_000)]
    public void AnOldPromptCannotGiveControlToTheNextViewer()
    {
        var first = Host("First");
        first.Say(MediaControlMessage.ControlRequest());
        Wait.Until(() => _shell.Prompts.Count == 1, "no prompt");
        var stale = _shell.Prompts[0];

        _controller.Stop(RemoteStopReason.UserStopped);
        Assert.IsFalse(stale.IsOpen, "the prompt outlived the session it was about");

        var second = Host("Second");
        // The click that was already on its way when the window closed.
        stale.AnswerLate(RemoteConsentOutcome.Accepted);
        Thread.Sleep(100);
        Assert.AreEqual(0, second.Heard("control_grant"), "Second was given First's permission");
        Assert.IsFalse(second.Host.InputArmed);
        Assert.AreEqual(RemoteGrant.Viewing, _shell.Indicators[^1].Grant);
    }

    [TestMethod]
    public void ADismissedInvitePromptClosesAndIsNotAnswered()
    {
        string id = RemoteSessionCrypto.NewSessionId();
        int answers = 0;
        _controller.PresentConsent(new RemoteConsentRequest(
            id, RemoteConsentKind.Viewing, "Mac", "10.0.0.2", "", default!,
            DateTime.UtcNow.AddSeconds(45)), _ => answers++);
        Assert.IsTrue(_shell.Prompts[0].IsOpen);
        _controller.DismissConsent(id);
        Assert.IsFalse(_shell.Prompts[0].IsOpen);
        Assert.AreEqual(0, answers);
    }

    // ---- Watching ----------------------------------------------------------

    /// <summary>This side watching, and the other end of the connection.</summary>
    private (MediaSession Host, List<string> Heard, FakeViewer Viewer) Watch()
    {
        string id = RemoteSessionCrypto.NewSessionId();
        _sessions.Add(id);
        var (ours, theirs) = PipeLink.Pair();
        var heard = new List<string>();
        var host = new MediaSession(id, id, "10.0.0.1", RemoteSessionRole.Responder, Keys(), theirs)
        {
            InputArmed = true,
        };
        host.OnFrame = frame =>
        {
            if (frame.Channel == MediaChannel.Input) { lock (heard) heard.Add("input"); return; }
            if (frame.Channel != MediaChannel.Control || frame.Payload.Length == 0) return;
            lock (heard) heard.Add(MediaControlCodec.Decode(frame.Payload).Type);
        };
        host.Start();
        _controller.StartViewing("Mac", new MediaSession(
            id, id, "10.0.0.2", RemoteSessionRole.Initiator, Keys(), ours)
        {
            KeepaliveInterval = TimeSpan.FromMilliseconds(100),
        });
        Assert.IsTrue(_controller.IsRunning);
        return (host, heard, _shell.Viewers[^1]);
    }

    private static bool Heard(List<string> heard, string type) { lock (heard) return heard.Contains(type); }

    [TestMethod]
    [Timeout(30_000)]
    public void AViewersPingsAndKeyframeRequestsReachTheHost()
    {
        // Nothing was connected on the viewing side, so neither ever left: the
        // latency figure was always relative, and a damaged picture stayed.
        var (host, heard, _) = Watch();
        Wait.Until(() => Heard(heard, "ping"), "the viewer never pinged");

        _shell.Decoders[0].OnKeyframeNeeded!("stalled");
        Wait.Until(() => Heard(heard, "keyframe_request"), "the viewer never asked");

        host.Submit(new MediaOutboundFrame(MediaChannel.Control,
            MediaControlCodec.Encode(MediaControlMessage.Ping(1, 1)), 0));
        Wait.Until(() => Heard(heard, "pong"), "the host's own ping went unanswered");
        host.Stop();
    }

    [TestMethod]
    [Timeout(30_000)]
    public void AViewerIsToldWhyThePictureStopped()
    {
        var (host, _, viewer) = Watch();
        host.Submit(new MediaOutboundFrame(MediaChannel.Control, MediaControlCodec.Encode(
            MediaControlMessage.Host(new RemoteHostState { SecureDesktop = true })), 0));
        Wait.Until(() => viewer.HostState?.SecureDesktop == true, "host_state was ignored");
        host.Stop();
    }

    [TestMethod]
    [Timeout(30_000)]
    public void ClosingTheViewerWindowEndsItAndLettingTheHostGoClosesTheWindow()
    {
        var (host, _, viewer) = Watch();
        viewer.OnClosed!();
        Wait.Until(() => !host.IsRunning, "the host is still sharing with a closed window");
        Assert.IsFalse(_controller.IsBusy);

        var (host2, _, viewer2) = Watch();
        Assert.IsTrue(viewer2.IsOpen);
        host2.Stop();
        Wait.Until(() => !viewer2.IsOpen, "the window outlived the session");
        Assert.IsTrue(_shell.Decoders.All(d => d.Disposed));
    }

    [TestMethod]
    [Timeout(30_000)]
    public void AViewerThatIsRefusedHasItsConnectionClosed()
    {
        Watch();
        var (ours, theirs) = PipeLink.Pair();
        string id = RemoteSessionCrypto.NewSessionId();
        _controller.StartViewing("Dell", new MediaSession(
            id, id, "10.0.0.2", RemoteSessionRole.Initiator, Keys(), ours));
        Assert.AreEqual(1, _shell.Viewers.Count);
        Assert.IsTrue(theirs.IsClosed, "the other machine was left waiting");
        Assert.IsTrue(_controller.IsRunning);
    }

    [TestMethod]
    [Timeout(30_000)]
    public void InputIsSentOnlyWithTheHostsPermission()
    {
        var (host, heard, viewer) = Watch();
        IReadOnlyList<RemoteInputRecord> press =
            [RemoteInputRecord.PointerButton(RemotePointerButton.Left, true, 0.5f, 0.5f)];
        viewer.OnInput!(press);
        host.Submit(new MediaOutboundFrame(MediaChannel.Control,
            MediaControlCodec.Encode(MediaControlMessage.ControlGrant()), 0));
        Wait.Until(() => viewer.IsCapturing, "the grant did not arrive");
        Assert.IsFalse(Heard(heard, "input"));
        viewer.OnInput!(press);
        Wait.Until(() => Heard(heard, "input"), "the click did not arrive");
        host.Stop();
    }
}
