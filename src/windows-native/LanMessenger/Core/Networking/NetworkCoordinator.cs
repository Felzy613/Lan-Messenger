using LanMessenger.Core.Crypto;
using LanMessenger.Core.Protocol;
using LanMessenger.Core.Services;
using Microsoft.UI.Dispatching;
using System.Net;
using System.Net.Sockets;

namespace LanMessenger.Core.Networking;

// Owns all PeerSessions, the DiscoveryService, and the NetworkInterfaceMonitor.
// Routes validated packets to callbacks (MessagingService / FileTransferService).
// Manages the TCP listener for inbound connections from peers.
// Callbacks are dispatched to the UI thread via the stored DispatcherQueue.
public sealed class NetworkCoordinator : IDisposable
{
    public event Action<ValidatedPacket>?         PacketReceived;
    public event Action<DiscoveryPacket, string>? PeerDiscovered;
    public event Action<string, string>?          PeerDeparted;   // (publicKeyB64, fromIP)
    public event Action?                          NetworkAvailabilityChanged;

    // Extra unicast beacon targets (last-known IPs of saved contacts that are
    // not currently online). Supplied by AppModel; lets discovery reach peers
    // that broadcast/multicast can't — different subnets, APs with broadcast
    // isolation, or a peer whose beacons are firewalled while unicast works.
    // Invoked on the beacon timer thread; DiscoveryService guards the call.
    public Func<IEnumerable<string>>? UnicastHints { get; set; }

    public readonly NetworkInterfaceMonitor Network  = new();
    public readonly DiscoveryService        Discovery;
    private readonly Dictionary<string, PeerSession> _sessions = [];
    private readonly InboundConnectionGate _inbound = new();
    private TcpListener? _listener;
    private CancellationTokenSource _cts = new();
    private bool _running;
    private DispatcherQueue? _dispatcherQueue;

    private const int TcpPort = 54232;

    public bool IsLocalNetworkAvailable => Network.IsLocalNetworkAvailable;

    private string OwnPublicKeyB64 => KeyManager.Shared.PublicKeyB64;

    public NetworkCoordinator()
    {
        Discovery = new DiscoveryService(Network);
    }

    public void Start(DispatcherQueue dispatcherQueue)
    {
        if (_running) return;
        _running = true;
        _cts = new CancellationTokenSource();
        _dispatcherQueue = dispatcherQueue;

        // Monitor must be running BEFORE Discovery so the first beacon sees a
        // populated interface set.
        Network.Start();
        Network.Changed += () =>
            _dispatcherQueue?.TryEnqueue(() => NetworkAvailabilityChanged?.Invoke());

        // Configure discovery — read the username fresh on every beacon so
        // changes the user makes in Settings propagate without needing to
        // restart the network stack.
        Discovery.OwnPublicKeyB64 = OwnPublicKeyB64;
        Discovery.BuildPayload    = () => new DiscoveryPacket
        {
            Type         = "discovery",
            Username     = LanMessenger.Core.Persistence.ConfigStore.Shared.Config.Username,
            Port         = TcpPort,
            PublicKeyB64 = OwnPublicKeyB64,
            Ips          = [.. Network.LocalIPs],
            // relay_id_hash lets peers know where to send cloud-relay messages
            // destined for us. It is SHA256(relay_id) and safe to publish.
            RelayIdHash  = LanMessenger.Core.Services.RelayClient.Shared.RelayIdHash(),
            Caps         = ProtocolCapability.Advertised,
        };
        Discovery.ExtraTargets = () => UnicastHints?.Invoke() ?? [];
        Discovery.PeerDiscovered += (pkt, ip) =>
            Post("discovery", () => PeerDiscovered?.Invoke(pkt, ip));
        Discovery.PeerDeparted += (key, ip) =>
            Post("goodbye", () => PeerDeparted?.Invoke(key, ip));
        Discovery.Start();

        StartTcpListener();

        LanLogger.Info("Net",
            $"coordinator started user='{LanMessenger.Core.Persistence.ConfigStore.Shared.Config.Username}' tcp={TcpPort} udp=54231 " +
            $"interfaces={Network.Adapters.Count} available={Network.IsLocalNetworkAvailable}");
    }

    public void Stop()
    {
        _running = false;
        _cts.Cancel();
        Discovery.Stop();
        Network.Stop();
        lock (_sessions)
        {
            foreach (var s in _sessions.Values) s.Stop();
            _sessions.Clear();
        }
        // Detached media sockets are owned by RemoteDesktopService, not by
        // _sessions, so they need their own reach-through or they outlive the
        // network stack that produced them.
        Services.RemoteDesktopService.Shared.StopAll();
        try { _listener?.Stop(); } catch { }
        _listener = null;
    }

    public void Dispose() => Stop();

    // Runs a handler for something a peer sent on the UI thread. Those handlers
    // act on input from anybody on the LAN, and one exception too many there
    // reaches App.UnhandledException, which puts up a dialog for every packet.
    private void Post(string what, Action handler) =>
        _dispatcherQueue?.TryEnqueue(() =>
        {
            try { handler(); }
            catch (Exception ex) { LanLogger.Error("Net", $"{what} handler failed", ex); }
        });

    // Send a pre-encoded frame to a peer. Uses persistent session if available,
    // else fire-and-forget TCP.
    public void Send(byte[] frame, string toIP, int port = TcpPort)
    {
        PeerSession? session;
        lock (_sessions) _sessions.TryGetValue(toIP, out session);

        if (session is not null)
        {
            session.Send(frame);
            return;
        }

        Task.Run(async () =>
        {
            try
            {
                using var tcp = new TcpClient();
                await tcp.ConnectAsync(toIP, port).WaitAsync(TimeSpan.FromSeconds(5)).ConfigureAwait(false);
                await tcp.GetStream().WriteAsync(frame).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                LanLogger.Info("Net", $"one-shot send to {toIP}:{port} failed: {ex.GetType().Name} {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Opens a connection, writes one JSON frame, and hands back the still-open
    /// client for the caller to adopt.
    /// </summary>
    /// <remarks>
    /// This is the initiator's half of the media upgrade, and the reason it
    /// cannot use Send: that disposes the TcpClient, which is precisely what
    /// must not happen here. The frame is a media_attach, and everything after
    /// it on this connection is binary media framing.
    ///
    /// Synchronous on purpose. The caller has just derived session keys and is
    /// about to build a MediaSession around the result; handing it a Task would
    /// mean either blocking on it anyway or inventing a half-attached state for
    /// the session to be in.
    ///
    /// Returns null on failure with nothing left open. On success the caller
    /// owns the client and must dispose it if it then declines to use it.
    /// </remarks>
    public TcpClient? AttachOutbound(string toIP, byte[] frame, int port = TcpPort)
    {
        TcpClient? tcp = null;
        try
        {
            tcp = new TcpClient();
            tcp.Connect(toIP, port);
            tcp.GetStream().Write(frame, 0, frame.Length);
            return tcp;
        }
        catch (Exception ex)
        {
            tcp?.Dispose();
            LanLogger.Remote("error", peer: toIP,
                             reason: $"media_attach write failed: {ex.GetType().Name} {ex.Message}");
            return null;
        }
    }

    public void Send(IEnumerable<byte[]> frames, string toIP, int port = TcpPort)
    {
        foreach (var f in frames) Send(f, toIP, port);
    }

    // Announce our departure so peers flip us offline immediately.
    public void SendGoodbye() => Discovery.SendGoodbye();

    // Actively reconfirm a quiet peer before declaring it offline.
    public void Probe(string ip) => Discovery.Probe(ip);

    // Ensure a persistent session exists for this peer.
    public void EnsureSession(string ip, int port)
    {
        lock (_sessions)
        {
            if (_sessions.ContainsKey(ip)) return;
            var session = new PeerSession(ip, port) { OwnPublicKeyB64 = OwnPublicKeyB64 };
            session.OnPacket += pkt =>
                Post("packet", () => PacketReceived?.Invoke(pkt));
            session.OnDisconnect += s => { lock (_sessions) _sessions.Remove(s.PeerIP); };
            _sessions[ip] = session;
            session.Start();
        }
    }

    // MARK: - TCP Listener (inbound connections)

    private void StartTcpListener()
    {
        _listener = new TcpListener(IPAddress.Any, TcpPort);
        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
        _listener.Start(backlog: 128); // throws SocketException if port is already bound
        Task.Run(() => AcceptLoop(_cts.Token));
        LanLogger.Info("Net", $"TCP listener bound on 0.0.0.0:{TcpPort}");
    }

    private async Task AcceptLoop(CancellationToken ct)
    {
        var consecutiveFailures = 0;
        var aborted = 0;
        while (!ct.IsCancellationRequested && _running)
        {
            try
            {
                var client = await _listener!.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                consecutiveFailures = 0;
                aborted = 0;
                string fromIP;
                try { fromIP = ((IPEndPoint)client.Client.RemoteEndPoint!).Address.ToString(); }
                catch { client.Dispose(); continue; }   // already gone
                _ = Task.Run(() => HandleInbound(client, fromIP, ct));
            }
            catch (OperationCanceledException) { break; }
            // The caller hung up before we got to it. Nothing is wrong with the
            // listener, and backing off would let anybody stall it by connecting
            // and resetting in a loop. A dead listener can answer the same thing
            // for ever, though.
            catch (SocketException ex) when (aborted < 100 &&
                ex.SocketErrorCode is SocketError.ConnectionReset or SocketError.ConnectionAborted)
            {
                aborted++;
            }
            catch (Exception ex)
            {
                aborted = 0;
                LanLogger.Info("Net", $"accept failed: {ex.GetType().Name} {ex.Message}");
                // A dead listener (driver reset, socket error) would otherwise
                // spin this loop at 100% CPU and silently stop all inbound
                // messaging — the "can receive nothing until app restart"
                // failure mode. Back off, then try rebuilding the listener.
                consecutiveFailures++;
                try { await Task.Delay(Math.Min(consecutiveFailures, 10) * 500, ct).ConfigureAwait(false); }
                catch (OperationCanceledException) { break; }
                if (consecutiveFailures >= 3 && _running)
                {
                    try
                    {
                        try { _listener?.Stop(); } catch { }
                        _listener = new TcpListener(IPAddress.Any, TcpPort);
                        _listener.Server.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
                        _listener.Start(backlog: 128);
                        consecutiveFailures = 0;
                        LanLogger.Info("Net", $"TCP listener rebuilt on 0.0.0.0:{TcpPort}");
                    }
                    catch (Exception rebuildEx)
                    {
                        LanLogger.Warn("Net", $"TCP listener rebuild failed: {rebuildEx.GetType().Name} {rebuildEx.Message}");
                    }
                }
            }
        }
    }

    private async Task HandleInbound(TcpClient client, string fromIP, CancellationToken ct)
    {
        // Ownership of this connection is single-owner but no longer
        // unconditional: a media_attach hands it to the media subsystem, which
        // then owns it for the rest of its life. Disposing it here as well would
        // pull the socket out from under a live session.
        bool detached = false;
        // Dispose, not Shutdown: it ends the pending read, and the finally below
        // may dispose again without harm.
        if (_inbound.Admit(fromIP, client.Dispose) is not { } slot)
        {
            client.Dispose();
            return;
        }
        bool released = false;
        try
        {
            try
            {
                // Per-frame idle timeout so half-open / abandoned connections are
                // released promptly. (Socket.ReceiveTimeout only applies to
                // synchronous reads — it silently does nothing for the async
                // reads used here, which previously left crashed-peer sockets
                // alive indefinitely.)
                var stream = client.GetStream();
                var reportedInvalid = false;
                while (!ct.IsCancellationRequested)
                {
                    using var idleCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    idleCts.CancelAfter(TimeSpan.FromSeconds(60));
                    byte[]? frameData;
                    try
                    {
                        frameData = await FrameCodec.ReadFrameAsync(stream, idleCts.Token, length =>
                        {
                            if (length > InboundConnectionGate.LargeFrame && !_inbound.BeginLargeFrame(slot))
                                return false;
                            // The minute covers the wait; a big frame on a slow
                            // link needs longer than that to arrive.
                            idleCts.CancelAfter(InboundConnectionGate.TimeAllowed(length));
                            return true;
                        }).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                    {
                        LanLogger.Info("Net", $"inbound from {fromIP} idle-timed out");
                        break;
                    }
                    finally { _inbound.EndLargeFrame(slot); }
                    if (frameData is null) break;
                    _inbound.FrameArrived(slot);

                    var pkt = PacketValidator.Validate(frameData, fromIP, OwnPublicKeyB64);
                    if (pkt is null)
                    {
                        // Once per connection: nothing else limits how many of
                        // these a peer can make us write.
                        if (!reportedInvalid)
                            LanLogger.Warn("Net", $"dropped invalid frame from {fromIP} bytes={frameData.Length}");
                        reportedInvalid = true;
                        continue;
                    }

                    // Decided HERE, synchronously, on this task. The dispatcher
                    // hop below is asynchronous; by the time it landed, this loop
                    // would already have read the first 22 binary header bytes of
                    // the media stream and interpreted them as a JSON length
                    // prefix.
                    if (pkt is ValidatedMediaAttach attach)
                    {
                        // Out of the gate first. A media channel is quiet for as
                        // long as the shared screen is still, and must never be
                        // the one hung up.
                        released = true;
                        if (!_inbound.Release(slot)) return;
                        if (Services.RemoteDesktopService.Shared.AttachInbound(
                                attach.Packet, client, fromIP)
                            == Services.RemoteDesktopService.AttachOutcome.Detached)
                        {
                            detached = true;
                        }
                        // `return`, never `break`: the loop must not touch this
                        // connection again either way.
                        return;
                    }

                    Post(pkt.GetType().Name, () => PacketReceived?.Invoke(pkt));
                }
            }
            catch (Exception ex)
            {
                // The gate logs the ones it hangs up, a few lines a minute at most.
                if (!slot.Evicted)
                    LanLogger.Warn("Net", $"inbound from {fromIP} ended: {ex.GetType().Name} {ex.Message}");
            }
        }
        finally
        {
            if (!released) _inbound.Release(slot);
            if (!detached) client.Dispose();
        }
    }
}
