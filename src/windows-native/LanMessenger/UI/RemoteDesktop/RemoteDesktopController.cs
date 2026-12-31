using LanMessenger.Core.Crypto;
using LanMessenger.Core.Networking.Media;
using LanMessenger.Core.Persistence;
using System.Collections.Generic;
using System.Linq;
using System.Net.Sockets;
using LanMessenger.Core.Services;
using System;

namespace LanMessenger.UI.RemoteDesktop;

// What the interface talks to. One object owning the session, its windows and
// the guard, so no call site has to know the order those come up and go down in.
//
// The macOS side puts this ordering inside RemoteDesktopSession itself; here the
// session is deliberately free of WinUI, so that the capture, encode and decode
// path stays compilable and testable without a UI thread. The windows are this
// class's business instead.
//
// Everything that belongs to one session lives in one Live, and everything that
// can end a session names the Live it means. Callbacks arrive late — a socket
// closing, a prompt answered, a fault on the encoder's thread — and by then
// another session may be running, which must not be the one they stop or grant.

public sealed class RemoteDesktopController
{
    public static RemoteDesktopController Shared { get; } = new(WinUIRemoteDesktopShell.Shared);

    private sealed class Live
    {
        public required RemoteDesktopSession Session { get; init; }
        /// The transport, present for the whole life of a running session.
        public required MediaSession Media { get; init; }
        public required string PeerName { get; init; }
        public required string PeerIP { get; init; }
        public DateTime StartedAt { get; } = DateTime.UtcNow;
        public IRemoteGuard? Guard;
        // UI thread only.
        public IRemoteViewer? Viewer;
        public IRemoteHostIndicator? Indicator;
    }

    private sealed class Prompt
    {
        // UI thread only.
        public IRemotePrompt? Window;
    }

    private readonly IRemoteDesktopShell _shell;
    private readonly object _gate = new();
    private Live? _live;
    /// The prompts that are up or on their way up, one per session and question.
    private readonly Dictionary<(string SessionId, RemoteConsentKind Kind), Prompt> _prompts = [];

    /// <summary>Where audit records go: (peer identity key, record). Set by AppModel.</summary>
    /// <remarks>
    /// Carries the key because history is filed by it and the session never
    /// learns it — never the address, which DHCP may have handed to somebody
    /// else by the time the record lands. Each session's sink captures its own
    /// peer's key, so a record raised late, such as SessionEnded from a teardown
    /// on the socket thread, still lands in that peer's thread. Raised on
    /// whatever thread the event happened on.
    /// </remarks>
    public Action<string, RemoteAuditRecord>? AppendAudit { get; set; }

    /// <summary>Tells the peer why a session ended. Set by AppModel.</summary>
    public Action<string, string, RemoteStopReason>? AnnounceEnd { get; set; }
    public Action? OnChanged { get; set; }

    public bool IsRunning => _live?.Session.IsRunning ?? false;

    /// <summary>
    /// Whether there is no room for another session: one is live or starting, or
    /// this screen has been promised to somebody who may still attach.
    /// </summary>
    public bool IsBusy
    {
        get
        {
            string? armed;
            lock (_gate)
            {
                if (_live is not null) return true;
                armed = _armedHosting?.SessionId;
            }
            return armed is not null && RemoteDesktopService.Shared.Registry.HasWindow(armed);
        }
    }

    public string Summary => _live is { } live && live.Session.IsRunning
        ? $"{live.PeerName} · {live.Session.Width}x{live.Session.Height}"
        : "";

    public RemoteDesktopController(IRemoteDesktopShell shell) => _shell = shell;

    private bool IsCurrent(Live live) { lock (_gate) return ReferenceEquals(_live, live); }

    /// What a host has agreed to share but not yet started sharing.
    ///
    /// The gap between remote_accept and the peer's media_attach is real time —
    /// a network round trip plus a connect — and capture must not begin until
    /// they actually arrive. A viewer that changes its mind therefore never
    /// causes this screen to be read at all.
    private (string SessionId, string PeerName, string PeerIP)? _armedHosting;

    // ---- Prompts -----------------------------------------------------------

    /// <summary>
    /// Raises a consent prompt on the UI thread. Answers at most once, and not at
    /// all when it was dismissed or the same question is already on screen.
    /// </summary>
    /// <remarks>
    /// The coordinator runs on whatever thread the packet arrived on, and a
    /// WinUI Window may only be created on the thread that owns the dispatcher
    /// — so the hop is not optional.
    /// </remarks>
    public void PresentConsent(RemoteConsentRequest request, Action<RemoteConsentOutcome> onOutcome)
    {
        var key = (request.SessionId, request.Kind);
        var prompt = new Prompt();
        // Taken before the hop, so two requests in one burst are one prompt.
        lock (_gate)
        {
            if (!_prompts.TryAdd(key, prompt)) return;
        }

        void Answer(RemoteConsentOutcome outcome)
        {
            lock (_gate)
            {
                if (!_prompts.TryGetValue(key, out var current) || current != prompt) return;
                _prompts.Remove(key);
            }
            onOutcome(outcome);
        }

        bool queued = _shell.Run(() =>
        {
            lock (_gate)
            {
                // Dismissed before it could be shown.
                if (!_prompts.TryGetValue(key, out var current) || current != prompt) return;
            }
            try
            {
                prompt.Window = _shell.MakePrompt(request, Answer);
                prompt.Window.Activate();
            }
            catch (Exception ex)
            {
                // A prompt that could not be shown is a decline, not a hang.
                // Leaving the peer waiting on a dialog that never appeared is
                // the one outcome with no way out on either side.
                LanLogger.Remote("error", peer: request.PeerIP, sessionId: request.SessionId,
                                 reason: $"consent prompt failed: {ex.Message}");
                Answer(RemoteConsentOutcome.Declined());
            }
        });
        if (!queued) Answer(RemoteConsentOutcome.Declined());
    }

    /// <summary>
    /// Takes down whatever is being asked about a session that is over. Whoever
    /// asked is not told: there is nobody left to answer.
    /// </summary>
    public void DismissConsent(string sessionId)
    {
        foreach (var kind in new[] { RemoteConsentKind.Viewing, RemoteConsentKind.Control })
        {
            Prompt? prompt;
            lock (_gate)
            {
                if (!_prompts.Remove((sessionId, kind), out prompt)) continue;
            }
            _shell.Run(() => prompt.Window?.Finish(RemoteConsentOutcome.Declined()));
        }
    }

    // ---- Viewing -----------------------------------------------------------

    /// <summary>
    /// The peer accepted and their media channel is open. Show it. UI thread only.
    /// </summary>
    public void StartViewing(string peerName, string peerIP, RemoteAttachedChannel channel)
    {
        if (channel.Connection is not TcpClient client)
        {
            LanLogger.Remote("error", peer: peerIP, sessionId: channel.SessionId,
                             reason: "attached channel carried no connection");
            return;
        }

        StartViewing(peerName, new MediaSession(
            channel.SessionId, channel.PeerPublicKeyB64, peerIP, RemoteSessionRole.Initiator,
            channel.Keys, new SocketMediaLink(client, peerIP)));
    }

    /// <summary>The same, with the transport already built but not yet started.</summary>
    public void StartViewing(string peerName, MediaSession media)
    {
        if (Reserve(media, peerName, media.PeerIP) is not { } live)
        {
            LanLogger.Remote("view_ignored", peer: media.PeerIP, sessionId: media.SessionId,
                             reason: "already in a session");
            media.Stop();
            return;
        }

        var session = live.Session;
        try
        {
            var viewer = _shell.MakeViewer(peerName);
            live.Viewer = viewer;
            viewer.OnClosed = () => End(live, RemoteStopReason.UserStopped);
            viewer.OnInput = records =>
            {
                // Silently dropped without a grant, so a keystroke already
                // in flight when control is revoked cannot still arrive.
                if (session.Grant != RemoteGrant.Control) return;
                byte[] payload = RemoteInputCodec.Encode(records);
                if (payload.Length == 0) return;
                media.Submit(new MediaOutboundFrame(MediaChannel.Input, payload, 0));
            };
            viewer.OnRequestControl = () =>
            {
                // Asking is all a viewer may do. The host's second consent
                // prompt decides, and nothing here can pre-empt it.
                Send(media, MediaControlMessage.ControlRequest());
                LanLogger.Remote("control_request_sent", peer: media.PeerIP);
            };

            // Pictures arrive from the socket rather than a local encoder.
            // Delivered on the media session's read thread; AcceptVideo decodes
            // there and the presenter marshals to the UI itself.
            Wire(live);
            session.OnChanged = () =>
            {
                _shell.Run(() =>
                {
                    if (IsCurrent(live)) viewer.IsCapturing = session.Grant == RemoteGrant.Control;
                });
                OnChanged?.Invoke();
            };
            session.OnHostState = viewer.ShowHostState;
            // Only a viewer has a latency to report, so only a viewer's
            // presenter is told. The host measures the same offset and uses
            // it for the round-trip figure in its own log line.
            session.OnClockSynced = sync =>
            {
                if (sync.OffsetUs is { } offset) viewer.SetPeerClockOffset(offset);
            };

            RemoteDesktopService.Shared.Registry.Register(media);
            // The decoder first and the socket second: the first frame is the
            // keyframe, and one read before there is a decoder is thrown away.
            session.StartViewing(peerName, viewer);
            media.Start();
            viewer.Activate();
        }
        catch (Exception ex)
        {
            LanLogger.Remote("error", peer: media.PeerIP, sessionId: media.SessionId,
                             reason: $"viewer start failed: {ex.Message}");
            End(live, RemoteStopReason.Error);
            return;
        }
        FinishStarting(live);
    }

    // ---- Hosting -----------------------------------------------------------

    /// <summary>We accepted an invite. Be ready, but do not capture yet.</summary>
    public void ArmHosting(string sessionId, string peerName, string peerIP)
    {
        lock (_gate) { _armedHosting = (sessionId, peerName, peerIP); }
        LanLogger.Remote("hosting_armed", peer: peerIP, sessionId: sessionId);
    }

    /// <summary>
    /// The viewer we agreed to has attached. Start reading this screen.
    ///
    /// Called from the media channel's arrival, not from the accept — which is
    /// the point: everything before this moment is an agreement, and nothing
    /// before it captures a pixel.
    /// </summary>
    public void BeginHosting(string sessionId, MediaSession media)
    {
        (string SessionId, string PeerName, string PeerIP)? armed = null;
        lock (_gate)
        {
            if (_armedHosting is { } pending && pending.SessionId == sessionId)
            {
                armed = pending;
                _armedHosting = null;
            }
        }
        var live = armed is { } agreed ? Reserve(media, agreed.PeerName, agreed.PeerIP) : null;
        if (live is null)
        {
            LanLogger.Remote("host_ignored", sessionId: sessionId,
                             reason: armed is null ? "attach with no armed accept"
                                                   : "already in a session");
            // Closed, not left open: their viewer would wait on it, and it would
            // go on counting as a session here.
            media.Stop();
            return;
        }

        var session = live.Session;
        try
        {
            Wire(live);
            session.OnChanged = () => OnChanged?.Invoke();

            // Encoded frames go to the peer instead of looping back.
            session.OnEncodedFrame = frame =>
            {
                var verdict = media.Submit(new MediaOutboundFrame(
                    MediaChannel.Video, frame.AnnexB, frame.CaptureUs, frame.IsKeyframe));
                if (verdict.Kind == MediaSubmissionKind.DroppedStaleVideo)
                    session.NoteVideoDropped(replacedByKeyframe: frame.IsKeyframe);
            };

            // The peer asked for the keyboard and mouse. A second prompt,
            // never an escalation of the first — PROTOCOL.md makes the
            // two-stage grant a requirement, not an interface nicety.
            session.OnControlRequested = () => PresentControlConsent(live);
            session.OnInputArmedChanged = armedNow => media.InputArmed = armedNow;

            // The socket has been read since it was accepted, so the viewer may
            // be gone already — before there was anyone to tell. Nobody's screen
            // is captured for a peer that is not there.
            if (!media.IsRunning)
            {
                End(live, RemoteStopReason.PeerEnded);
                return;
            }
            session.StartHosting(live.PeerName);
        }
        catch (Exception ex)
        {
            LanLogger.Remote("error", peer: live.PeerIP, sessionId: sessionId,
                             reason: $"host start failed: {ex.Message}");
            End(live, RemoteStopReason.Error);
            return;
        }
        ShowIndicator(live);
        FinishStarting(live);
    }

    // ---- One session -------------------------------------------------------

    /// <summary>
    /// Takes the one place there is, or answers null. Everything the running
    /// session owns is untouched by a refusal.
    /// </summary>
    private Live? Reserve(MediaSession media, string peerName, string peerIP)
    {
        lock (_gate)
        {
            if (_live is not null) return null;
            var peerKey = media.PeerPublicKeyB64;
            return _live = new Live
            {
                Session = _shell.MakeSession(record => AppendAudit?.Invoke(peerKey, record)),
                Media = media, PeerName = peerName, PeerIP = peerIP,
            };
        }
    }

    /// <summary>What both roles need connected, and neither may start without.</summary>
    private void Wire(Live live)
    {
        var (session, media) = (live.Session, live.Media);

        // However it ended, including on its own: a capture or encoder fault
        // raises this and nothing else. It used to close the windows only, which
        // left the channel open, the peer waiting, and the next invite refused.
        session.OnEnded = reason => End(live, reason);

        // For a viewer too. Unassigned there, its pings, its answers to the
        // host's, and every request for a keyframe went nowhere.
        session.OnControlMessage = message => Send(media, message);

        // Routed by channel. Sending everything to AcceptVideo worked only while
        // nothing else was being sent: a control message handed to the decoder
        // is not an error anywhere, it simply produces no picture.
        media.OnFrame = frame => Route(session, frame);

        // The clock estimate rides the keepalive rather than owning a timer:
        // that tick already runs on the media session's timer context, which is
        // the one context guaranteed not to be the read loop. A ping scheduled
        // onto the read loop would never be dequeued, which is the failure this
        // project has had three times.
        media.OnKeepaliveTick = session.SendPing;

        // Composed, not replaced. AttachInbound already puts a handler here that
        // frees the registry entry, and overwriting it leaves the peer marked
        // in-flight forever — the next invite is then refused as busy with no
        // session actually running, which is exactly the "it will not start
        // again" symptom.
        var previous = media.OnClosed;
        media.OnClosed = error =>
        {
            previous?.Invoke(error);
            // A clean close is the peer pressing Stop or closing its window, not
            // a fault, and the audit trail should not call it one.
            End(live, RemoteStopReasonExtensions.ForChannelClose(error, RemoteStopReason.Error));
        };
    }

    /// <summary>The guard, and one last look at whether this is still wanted.</summary>
    private void FinishStarting(Live live)
    {
        var guard = _shell.MakeGuard();
        guard.Arm(reason => End(live, reason));
        if (!guard.HotkeyRegistered)
        {
            LanLogger.Remote("error",
                reason: $"{RemoteKillSwitch.Shortcut.DisplayName} unavailable; "
                      + "the indicator's Stop button is the only exit");
        }

        bool ended;
        lock (_gate)
        {
            ended = !ReferenceEquals(_live, live);
            if (!ended) live.Guard = guard;
        }
        if (ended)
        {
            // The peer left while this side was starting. The teardown may have
            // run before there was anything to tear down.
            guard.Dispose();
            live.Session.Stop(RemoteStopReason.PeerEnded);
        }
        OnChanged?.Invoke();
    }

    public void Stop(RemoteStopReason reason)
    {
        Live? live;
        lock (_gate) live = _live;
        if (live is not null) End(live, reason);
    }

    /// <summary>
    /// The one way a session ends here, whatever ended it. Only the first call
    /// for a session does anything, and a call about an old one does nothing to
    /// the new one.
    /// </summary>
    private void End(Live live, RemoteStopReason reason)
    {
        lock (_gate)
        {
            if (!ReferenceEquals(_live, live)) return;
            _live = null;
        }

        // Capture first, always. A host whose screen is still being read after
        // they pressed Stop is the worst possible ordering bug.
        live.Session.Stop(reason);

        // remote_end goes over TCP 54232 rather than the media channel, so
        // it still works when the media channel is what broke. The socket
        // closing is the signal that always arrives; this supplies the
        // reason alongside it.
        var media = live.Media;
        try { AnnounceEnd?.Invoke(media.SessionId, media.PeerIP, reason); }
        catch (Exception ex)
        {
            LanLogger.Remote("error", reason: $"announcing the end failed: {ex.Message}");
        }

        // The channel goes with the session. A media socket left reading after
        // the session it fed has gone is exactly what the watchdog exists to
        // catch, and closing it here means the watchdog never has to.
        media.Stop();
        RemoteDesktopService.Shared.Registry.Remove(media.SessionId);
        RemoteDesktopService.Shared.Registry.Cancel(media.SessionId);

        live.Guard?.Dispose();
        DismissConsent(media.SessionId);
        CloseWindows(live);
        OnChanged?.Invoke();
    }

    // ---- Control -----------------------------------------------------------

    /// <summary>The second consent prompt: the peer wants keyboard and mouse.</summary>
    /// <remarks>
    /// Shows the same fingerprint the first prompt did, because the question is
    /// the same one — is this who you think it is — asked about a much larger
    /// permission. Anything other than an explicit yes leaves the grant where
    /// it was.
    /// </remarks>
    private void PresentControlConsent(Live live)
    {
        string sessionId = live.Media.SessionId;

        // The real trust, not a placeholder. Hardcoding Unknown made the second
        // prompt warn "This device is not in your contacts" about a peer that
        // IS a saved contact — a false warning on the safe path, which is
        // exactly how people learn to click through warnings.
        string peerKey = live.Media.PeerPublicKeyB64;

        var request = new RemoteConsentRequest(
            sessionId, RemoteConsentKind.Control, live.PeerName, live.PeerIP,
            peerKey, PeerKeyTrustEvaluator.Evaluate(peerKey, live.PeerIP,
                ConfigStore.Shared.Config.Contacts
                    .Select(c => new KnownContact(c.PublicKeyB64, c.Username, c.LastIP))
                    .ToList()),
            DateTime.UtcNow.AddSeconds(RemoteConsentRequest.DefaultTimeoutSeconds));

        PresentConsent(request, outcome =>
        {
            // The yes was for this peer in this session, and nobody else.
            if (outcome.Kind != RemoteConsentOutcomeKind.Accepted || !IsCurrent(live))
            {
                LanLogger.Remote("control_refused", peer: live.PeerIP, sessionId: sessionId);
                return;
            }
            // The session raises ControlGrant through OnControlMessage, which is
            // already wired to the wire — sending it here as well delivered two,
            // and the viewer logged "control granted by the host" twice.
            if (live.Session.GrantControl()) RefreshIndicator(live);
        });
    }

    private void RevokeControl(Live live)
    {
        if (live.Session.RevokeControl()) RefreshIndicator(live);
    }

    private static void Route(RemoteDesktopSession session, MediaInboundFrame frame)
    {
        switch (frame.Channel)
        {
            case MediaChannel.Video:
                session.AcceptVideo(frame.Payload, frame.CaptureUs);
                break;

            case MediaChannel.Control:
                // The keepalive is an empty control frame — MediaSession sends
                // one every 5 seconds to prove the link is alive, and a still
                // screen sends no video for anything else to prove it with.
                // Handing it to the JSON decoder produced one "control payload
                // is not JSON" every five seconds for the life of every session.
                if (frame.Payload.Length == 0) break;

                try { session.AcceptControl(MediaControlCodec.Decode(frame.Payload)); }
                catch (Exception ex)
                {
                    LanLogger.Remote("error", reason: $"undecodable control message: {ex.Message}");
                }
                break;

            case MediaChannel.Input:
                session.AcceptInput(frame.Payload);
                break;
        }
    }

    private static void Send(MediaSession media, MediaControlMessage message) =>
        media.Submit(new MediaOutboundFrame(
            MediaChannel.Control, MediaControlCodec.Encode(message), 0));

    // ---- Windows -----------------------------------------------------------

    private void ShowIndicator(Live live)
    {
        bool queued = _shell.Run(() =>
        {
            if (!IsCurrent(live)) return;
            try
            {
                var indicator = _shell.MakeIndicator(live.PeerName, live.StartedAt);
                live.Indicator = indicator;
                indicator.OnStopSharing = () => End(live, RemoteStopReason.UserStopped);
                indicator.OnStopControl = () => RevokeControl(live);
                indicator.Activate();
            }
            catch (Exception ex)
            {
                // A shared screen with nothing on it saying so is not allowed to
                // continue. PROTOCOL.md makes the indicator a requirement.
                LanLogger.Remote("error", sessionId: live.Media.SessionId,
                                 reason: $"no sharing indicator: {ex.Message}");
                End(live, RemoteStopReason.Error);
            }
        });
        if (!queued) End(live, RemoteStopReason.Error);
    }

    private void RefreshIndicator(Live live) =>
        _shell.Run(() => live.Indicator?.ApplyGrant(live.PeerName, live.Session.Grant));

    private void CloseWindows(Live live)
    {
        _shell.Run(() =>
        {
            try { live.Indicator?.Hide(); } catch { }
            live.Indicator = null;

            // The viewer's own close handler ends the session; null it first so a
            // programmatic close does not re-enter.
            var viewer = live.Viewer;
            live.Viewer = null;
            if (viewer is not null)
            {
                viewer.OnClosed = null;
                try { viewer.Close(); } catch { }
            }
        });
    }
}
