using LanMessenger.Core.Protocol;
using LanMessenger.Core.Services;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text.Json;

namespace LanMessenger.Core.Networking;

// UDP discovery on port 54231.
//
// Architecture: one shared receive socket bound to INADDR_ANY:54231, with the
// 239.255.42.99 multicast group joined explicitly per interface (so multi-homed
// boxes — VPN + Wi-Fi + Hyper-V/WSL — actually receive multicast on the real
// LAN adapter, not just the OS default-route interface). For sending, one
// dedicated socket per interface is bound to that interface's local IP, with
// IP_MULTICAST_IF set so multicast and limited-broadcast (255.255.255.255)
// beacons leave the box via every interface, not just the lowest-metric one.
//
// On network change (adapter add/remove, Wi-Fi reconnect, VPN toggle, sleep/
// resume), the NetworkInterfaceMonitor fires Changed and this service tears
// down stale sockets and rebuilds the per-interface set. This is the only
// reliable way to keep discovery alive across the kinds of transitions that
// previously poisoned the single shared socket.
//
// Wire-protocol invariants from PROTOCOL.md are preserved exactly: port 54231,
// multicast group 239.255.42.99, TTL 1, 1.5 s beacon interval, JSON shape.
public sealed class DiscoveryService : IDisposable
{
    public delegate void PeerDiscoveredHandler(DiscoveryPacket packet, string fromIP);
    public event PeerDiscoveredHandler? PeerDiscovered;

    // A peer announced it is leaving (clean quit / sleep / network loss).
    public delegate void PeerDepartedHandler(string publicKeyB64, string fromIP);
    public event PeerDepartedHandler? PeerDeparted;

    // Set before Start()
    public Func<DiscoveryPacket>?  BuildPayload  { get; set; }
    public Func<IEnumerable<string>>? ExtraTargets { get; set; }
    public string OwnPublicKeyB64 { get; set; } = "";

    private const int      DiscoveryPort  = 54231;
    private const string   MulticastGroup = "239.255.42.99";
    private static readonly IPAddress MulticastAddr = IPAddress.Parse(MulticastGroup);
    private const double   IntervalMs     = 1500;

    // Windows-specific: turn off SIO_UDP_CONNRESET so an ICMP "port unreachable"
    // from a peer that went offline doesn't poison the socket with WSAECONNRESET
    // (10054) on the next operation. Documented here:
    // https://learn.microsoft.com/en-us/windows/win32/winsock/wsaioctl-2
    private const int SIO_UDP_CONNRESET = unchecked((int)0x9800000C);
    private static readonly byte[] DisableConnReset = [0, 0, 0, 0];

    // Each beacon is emitted to three targets (subnet-bcast, multicast, limited-bcast) per
    // interface, so the shared receive socket sees 2–3 copies per peer per cycle. Suppress
    // duplicates within a window shorter than the 1.5 s beacon interval.
    private readonly ConcurrentDictionary<string, long> _lastSeen = new();
    private const long DedupWindowMs = 1200;

    // Separate, shorter throttle for discovery replies — see HandleReceived.
    private readonly ConcurrentDictionary<string, long> _lastReplied = new();
    private const long ReplyThrottleMs = 400;

    private readonly NetworkInterfaceMonitor _monitor;
    private readonly Dictionary<string, Socket> _sendSockets = [];   // keyed by interface LocalIP
    private Socket?      _recvSocket;
    private Timer?       _beaconTimer;
    private Timer?       _healTimer;
    private CancellationTokenSource _cts = new();
    private readonly object _socketLock = new();
    private bool _running;

    // Bumped on every socket rebuild. A rebuild closes the receive socket out
    // from under the in-flight ReceiveFromAsync, which surfaces as an
    // OperationAborted SocketException. Without this counter the loop treated
    // its own teardown as a spontaneous socket fault, logged it at error level,
    // and kicked off a *second* rebuild — so every 5-minute periodic heal
    // produced a duplicate rebuild and a scary-looking error pair in the log.
    private long _socketGeneration;

    // Health counters — see EmitHealthSummary. Mirrors the macOS implementation
    // so a support bundle from either platform greps the same way.
    private readonly object _countersLock = new();
    private long _txBeacons, _txReplies, _txFailures;
    private readonly Dictionary<string, long> _rxByType = [];
    private Timer? _healthTimer;
    private const int HealthIntervalMs = 60_000;

    public DiscoveryService(NetworkInterfaceMonitor monitor)
    {
        _monitor = monitor;
    }

    public HashSet<string> OwnIPs => _monitor.LocalIPs;

    public void Start()
    {
        if (_running) return;
        _running = true;
        _cts = new CancellationTokenSource();

        RebuildSockets(reason: "start");
        _monitor.Changed += OnInterfacesChanged;

        // Timer callbacks run on the thread pool: an escaped exception there
        // takes down the entire process. Everything inside must be guarded.
        _beaconTimer = new Timer(_ => Guarded(SendBeacon, "beacon"), null,
            TimeSpan.Zero, TimeSpan.FromMilliseconds(IntervalMs));

        // Safety-net periodic rebuild: Windows power management and NIC driver
        // resets can silently kill UDP sockets without firing any network-change
        // event. RebuildSockets is cheap and self-healing, so doing it every few
        // minutes guarantees recovery even without an OS event.
        _healTimer = new Timer(_ => Guarded(() => { if (_running) RebuildSockets("periodic-heal"); }, "heal"),
            null, TimeSpan.FromMinutes(5), TimeSpan.FromMinutes(5));

        _healthTimer = new Timer(_ => Guarded(EmitHealthSummary, "health"), null,
            TimeSpan.FromMilliseconds(HealthIntervalMs), TimeSpan.FromMilliseconds(HealthIntervalMs));

        Task.Run(() => ReceiveLoop(_cts.Token));

        LanLogger.Info("Discovery",
            $"started port={DiscoveryPort} group={MulticastGroup} interval={IntervalMs}ms " +
            $"interfaces={_monitor.Adapters.Count}");
    }

    public void Stop()
    {
        _running = false;
        _cts.Cancel();
        _monitor.Changed -= OnInterfacesChanged;
        _beaconTimer?.Dispose(); _beaconTimer = null;
        _healTimer?.Dispose(); _healTimer = null;
        _healthTimer?.Dispose(); _healthTimer = null;
        TeardownSockets();
        LanLogger.Info("Discovery", "stopped");
    }

    public void Dispose() => Stop();

    // Crash shield for thread-pool timer callbacks — an unhandled exception in
    // a System.Threading.Timer callback terminates the process.
    private static void Guarded(Action action, string label)
    {
        try { action(); }
        catch (Exception ex)
        {
            LanLogger.Error("Discovery", $"{label} tick threw: {ex.GetType().Name} {ex.Message}");
        }
    }

    // Force an immediate socket rebuild — used by the app on resume-from-sleep
    // where the OS may have silently invalidated the sockets without firing a
    // network-change event.
    public void RebuildNow(string reason) => Guarded(() => RebuildSockets(reason), "rebuild");

    // Send a single UDP datagram (used by NetworkCoordinator for one-off unicast
    // discovery replies). Goes out the send socket on the interface that owns
    // the most-specific route to toIP; falls back to the first available send
    // socket if no interface match (e.g. cross-subnet unicast).
    public void SendUdp(byte[] data, string toIP, int port)
    {
        if (!IPAddress.TryParse(toIP, out var dest))
        {
            LanLogger.Warn("Discovery", $"SendUdp: bad target IP '{toIP}'");
            return;
        }

        Socket? socket = PickSocketForTarget(dest);
        if (socket is null)
        {
            LanLogger.Warn("Discovery", $"SendUdp: no send socket available for {toIP}");
            return;
        }

        CountTx(beacon: false);
        try { socket.SendTo(data, new IPEndPoint(dest, port)); }
        catch (Exception ex)
        {
            CountTxFailure();
            LanLogger.Warn("Discovery", $"SendUdp to {toIP}:{port} failed: {ex.GetType().Name} {ex.Message}");
        }
    }

    // True when `dest` is worth attempting from the interface bound to `localIP`:
    // either they share a subnet, or no interface at all owns that subnet (in
    // which case the hint is a genuine cross-subnet guess and every interface is
    // a fair attempt). Interfaces on unrelated private ranges — virtual switches
    // especially — are skipped, because those sends can only ever fail.
    private bool CanReachFrom(IPAddress dest, string localIP)
    {
        var destBytes = dest.GetAddressBytes();
        NetworkAdapterSnapshot? owner = null;
        foreach (var adapter in _monitor.Adapters)
        {
            if (SameSubnet(destBytes, adapter.LocalIP.GetAddressBytes(), adapter.SubnetMask.GetAddressBytes()))
            {
                owner = adapter;
                break;
            }
        }
        if (owner is null) return true;                       // cross-subnet hint: try everywhere
        return owner.LocalIP.ToString() == localIP;           // otherwise only the owning interface
    }

    private Socket? PickSocketForTarget(IPAddress dest)
    {
        lock (_socketLock)
        {
            if (_sendSockets.Count == 0) return null;

            // Prefer the socket on the same subnet as the target — that guarantees
            // the packet exits via the correct interface for routed unicast.
            var destBytes = dest.GetAddressBytes();
            foreach (var adapter in _monitor.Adapters)
            {
                if (!SameSubnet(destBytes, adapter.LocalIP.GetAddressBytes(), adapter.SubnetMask.GetAddressBytes()))
                    continue;
                if (_sendSockets.TryGetValue(adapter.LocalIP.ToString(), out var s)) return s;
            }
            // Multicast and limited-broadcast targets reach any socket — return the first.
            return _sendSockets.Values.FirstOrDefault();
        }
    }

    private static bool SameSubnet(byte[] a, byte[] b, byte[] mask)
    {
        if (a.Length != 4 || b.Length != 4 || mask.Length != 4) return false;
        for (var i = 0; i < 4; i++)
            if ((a[i] & mask[i]) != (b[i] & mask[i])) return false;
        return true;
    }

    // MARK: - Socket lifecycle

    private void OnInterfacesChanged() => RebuildSockets(reason: "iface-change");

    private void RebuildSockets(string reason)
    {
        if (!_running && reason != "start") return;
        lock (_socketLock)
        {
            Interlocked.Increment(ref _socketGeneration);
            TeardownSocketsLocked();
            SetupReceiveSocketLocked();
            SetupSendSocketsLocked();
        }
        LanLogger.Info("Discovery",
            $"sockets rebuilt ({reason}): send={_sendSockets.Count} recv={(_recvSocket is null ? 0 : 1)}");
    }

    private void TeardownSockets()
    {
        lock (_socketLock) TeardownSocketsLocked();
    }

    private void TeardownSocketsLocked()
    {
        foreach (var s in _sendSockets.Values)
        {
            try { s.Close(); } catch { /* best-effort */ }
        }
        _sendSockets.Clear();
        try { _recvSocket?.Close(); } catch { }
        _recvSocket = null;
    }

    private void SetupReceiveSocketLocked()
    {
        try
        {
            var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            sock.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            try { sock.IOControl(SIO_UDP_CONNRESET, DisableConnReset, null); }
            catch (Exception ex) { LanLogger.Warn("Discovery", $"recv: disable WSAECONNRESET failed: {ex.Message}"); }

            // Bind to INADDR_ANY:54231 so unicast, broadcast, and multicast
            // traffic from any interface all land here. Multicast still needs
            // explicit per-interface joins below.
            sock.Bind(new IPEndPoint(IPAddress.Any, DiscoveryPort));
            _recvSocket = sock;

            JoinMulticastOnAllInterfacesLocked();
        }
        catch (Exception ex)
        {
            LanLogger.Error("Discovery", $"recv socket setup failed: {ex.GetType().Name} {ex.Message}");
            _recvSocket = null;
        }
    }

    private void JoinMulticastOnAllInterfacesLocked()
    {
        if (_recvSocket is null) return;

        var joined = 0;
        foreach (var adapter in _monitor.Adapters)
        {
            try
            {
                var opt = new MulticastOption(MulticastAddr, adapter.LocalIP);
                _recvSocket.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.AddMembership, opt);
                joined++;
            }
            catch (Exception ex)
            {
                // Some interfaces (some VPN tunnels, Hyper-V virtual switches) refuse
                // multicast joins. Log and continue — the per-subnet broadcast still
                // reaches peers on those segments.
                LanLogger.Warn("Discovery",
                    $"multicast join failed on {adapter.LocalIP} ({adapter.Description}): {ex.Message}");
            }
        }
        LanLogger.Info("Discovery", $"multicast joined on {joined}/{_monitor.Adapters.Count} interfaces");
    }

    private void SetupSendSocketsLocked()
    {
        foreach (var adapter in _monitor.Adapters)
        {
            try
            {
                var sock = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
                sock.EnableBroadcast = true;
                sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 1);

                // Force multicast output to use THIS adapter regardless of routing
                // table. Without this, Windows picks the lowest-metric interface
                // (often a virtual adapter) and peers on the real LAN never see
                // the beacon.
                var ifaceBytes = adapter.LocalIP.GetAddressBytes();
                sock.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, ifaceBytes);

                // Bind to the adapter's IP so limited-broadcast (255.255.255.255)
                // and unicast packets also exit through this interface.
                sock.Bind(new IPEndPoint(adapter.LocalIP, 0));

                try { sock.IOControl(SIO_UDP_CONNRESET, DisableConnReset, null); } catch { }

                _sendSockets[adapter.LocalIP.ToString()] = sock;
                LanLogger.Info("Discovery",
                    $"send socket bound on {adapter.LocalIP} subnet={adapter.SubnetMask} bcast={adapter.BroadcastAddress} ({adapter.Description})");
            }
            catch (Exception ex)
            {
                LanLogger.Warn("Discovery",
                    $"send socket setup failed for {adapter.LocalIP} ({adapter.Description}): {ex.GetType().Name} {ex.Message}");
            }
        }
    }

    // MARK: - Beacon

    public void SendBeacon()
    {
        if (BuildPayload is null) return;
        if (!_running) return;

        byte[] data;
        try
        {
            var payload = BuildPayload();
            data = JsonSerializer.SerializeToUtf8Bytes(payload);
        }
        catch (Exception ex)
        {
            LanLogger.Warn("Discovery", $"beacon serialize failed: {ex.Message}");
            return;
        }

        var extras = SafeExtraTargets();

        lock (_socketLock)
        {
            if (_sendSockets.Count == 0)
            {
                // No interfaces yet — common during boot or after net loss.
                return;
            }
            CountTx(beacon: true);

            foreach (var (localIP, sock) in _sendSockets)
            {
                // Each interface's send socket emits the beacon to three targets:
                //   1. Its own directed-subnet broadcast (x.x.x.255) — most reliable
                //      across NICs/routers that block 255.255.255.255.
                //   2. The multicast group 239.255.42.99 — IP_MULTICAST_IF makes
                //      this exit through this specific interface.
                //   3. The limited broadcast 255.255.255.255 — Windows + most
                //      routers respect the bind address and route this out the
                //      bound interface.
                var adapter = _monitor.Adapters.FirstOrDefault(a => a.LocalIP.ToString() == localIP);
                if (adapter is not null)
                    TrySend(sock, data, adapter.BroadcastAddress, DiscoveryPort, "subnet-bcast");
                TrySend(sock, data, MulticastAddr,       DiscoveryPort, "multicast");
                TrySend(sock, data, IPAddress.Broadcast, DiscoveryPort, "limited-bcast");

                // Unicast hints (last-known IPs of known peers / contacts) help
                // cross-subnet reach where multicast/broadcast can't bridge.
                //
                // Only emit a hint through an interface that can plausibly route
                // it. Fanning every hint out of every socket meant a machine with
                // a Hyper-V/WSL virtual switch logged a guaranteed "unreachable
                // network" failure for each LAN peer every 1.5 s — thousands of
                // lines an hour that say nothing, drowning the real events.
                foreach (var target in extras)
                {
                    if (!IPAddress.TryParse(target, out var ip)) continue;
                    if (!CanReachFrom(ip, localIP)) continue;
                    TrySend(sock, data, ip, DiscoveryPort, "unicast");
                }
            }
        }
    }

    // Broadcasts a one-shot "goodbye" so peers can flip us offline instantly
    // instead of waiting out the silence timeout. Sent on clean quit, sleep, and
    // network loss. UDP is lossy and this is our only departure signal, so each
    // datagram is emitted a few times across every target.
    public void SendGoodbye()
    {
        if (BuildPayload is null) return;

        byte[] data;
        try
        {
            var src = BuildPayload();
            var payload = new DiscoveryPacket
            {
                Type         = "goodbye",
                Username     = src.Username,
                Port         = src.Port,
                PublicKeyB64 = src.PublicKeyB64,
                Ips          = src.Ips,
                RelayIdHash  = src.RelayIdHash,
                Caps         = src.Caps,
            };
            data = JsonSerializer.SerializeToUtf8Bytes(payload);
        }
        catch (Exception ex)
        {
            LanLogger.Warn("Discovery", $"goodbye serialize failed: {ex.Message}");
            return;
        }

        var extras = SafeExtraTargets();

        lock (_socketLock)
        {
            if (_sendSockets.Count == 0) return;

            for (var i = 0; i < 3; i++)
            {
                foreach (var (localIP, sock) in _sendSockets)
                {
                    var adapter = _monitor.Adapters.FirstOrDefault(a => a.LocalIP.ToString() == localIP);
                    if (adapter is not null)
                        TrySend(sock, data, adapter.BroadcastAddress, DiscoveryPort, "goodbye-bcast");
                    TrySend(sock, data, MulticastAddr,       DiscoveryPort, "goodbye-mcast");
                    TrySend(sock, data, IPAddress.Broadcast, DiscoveryPort, "goodbye-lbcast");
                    foreach (var target in extras)
                    {
                        if (!IPAddress.TryParse(target, out var ip)) continue;
                        if (!CanReachFrom(ip, localIP)) continue;
                        TrySend(sock, data, ip, DiscoveryPort, "goodbye-unicast");
                    }
                }
            }
        }
        LanLogger.Info("Discovery", $"tx goodbye to {_sendSockets.Count} iface(s), {extras.Count} extra target(s)");
    }

    // Active liveness probe: unicast a "discovery" (which elicits a
    // discovery_reply) directly to one IP. Used to reconfirm a peer that has
    // gone quiet before declaring it offline — this is what keeps the short
    // offline timeout from flickering on a lossy LAN.
    public void Probe(string ip)
    {
        if (BuildPayload is null) return;
        try
        {
            var data = JsonSerializer.SerializeToUtf8Bytes(BuildPayload());
            SendUdp(data, ip, DiscoveryPort);
        }
        catch (Exception ex)
        {
            LanLogger.Info("Discovery", $"probe to {ip} failed: {ex.Message}");
        }
    }

    // The targets provider is supplied by NetworkCoordinator and reads shared
    // UI-thread state (contact list, peer dict); this runs on a timer thread so
    // a rare concurrent mutation must degrade to "no hints this cycle", never
    // to an exception escaping into the timer.
    private List<string> SafeExtraTargets()
    {
        try { return ExtraTargets?.Invoke()?.ToList() ?? []; }
        catch { return []; }
    }

    // Instance method (not static) so it can record the failure counter that
    // feeds the per-minute health summary.
    private void TrySend(Socket sock, byte[] data, IPAddress dest, int port, string label)
    {
        try { sock.SendTo(data, new IPEndPoint(dest, port)); }
        catch (Exception ex)
        {
            CountTxFailure();
            // Don't spam — broadcast/multicast failures are noisy on locked-down
            // networks. Demote to debug-tier (Info) to leave a trail without
            // burying the actually-useful log lines.
            LanLogger.Info("Discovery", $"send {label} to {dest}:{port} via {sock.LocalEndPoint} failed: {ex.Message}");
        }
    }

    // MARK: - Health summary

    // One summary line per minute. This exists because of a real incident: the
    // macOS peer stopped transmitting beacons entirely while still answering
    // probes, and nothing in either log said so — confirming it meant hand-
    // counting tens of thousands of lines across two machines. tx_beacons=0 or
    // rx=[none] now names that failure in one greppable line.
    private void EmitHealthSummary()
    {
        if (!_running) return;

        long beacons, replies, failures;
        Dictionary<string, long> rx;
        lock (_countersLock)
        {
            beacons = _txBeacons; replies = _txReplies; failures = _txFailures;
            rx = new Dictionary<string, long>(_rxByType);
            _txBeacons = 0; _txReplies = 0; _txFailures = 0;
            _rxByType.Clear();
        }

        int sendCount;
        bool haveRecv;
        lock (_socketLock)
        {
            sendCount = _sendSockets.Count;
            haveRecv  = _recvSocket is not null;
        }

        var rxDesc = rx.Count == 0
            ? "none"
            : string.Join(",", rx.OrderBy(kv => kv.Key).Select(kv => $"{kv.Key}={kv.Value}"));

        LanLogger.Info("Discovery",
            $"health window={HealthIntervalMs / 1000}s tx_beacons={beacons} tx_replies={replies} " +
            $"tx_failures={failures} rx=[{rxDesc}] send_sockets={sendCount} " +
            $"recv_socket={(haveRecv ? 1 : 0)} interfaces={_monitor.Adapters.Count}");

        if (beacons == 0)
        {
            LanLogger.Warn("Discovery",
                $"health: no beacons transmitted in the last {HealthIntervalMs / 1000}s — " +
                "beacon timer stalled or no usable interface");
        }
        if (rx.Count == 0 && sendCount > 0)
        {
            LanLogger.Warn("Discovery",
                $"health: no discovery packets received in the last {HealthIntervalMs / 1000}s — " +
                $"inbound UDP {DiscoveryPort} may be blocked by the firewall");
        }
    }

    private void CountTx(bool beacon)
    {
        lock (_countersLock)
        {
            if (beacon) _txBeacons++; else _txReplies++;
        }
    }

    private void CountTxFailure()
    {
        lock (_countersLock) _txFailures++;
    }

    private void CountRx(string type)
    {
        lock (_countersLock)
        {
            _rxByType.TryGetValue(type, out var n);
            _rxByType[type] = n + 1;
        }
    }

    // MARK: - Receive loop

    private async Task ReceiveLoop(CancellationToken ct)
    {
        var buffer = new byte[8192];
        // Tracks consecutive null-socket polls so we can self-heal when socket
        // setup fails during a rebuild and no further network event arrives.
        int nullSocketStrikes = 0;
        // Cooldown: only force a rebuild from SocketException once per 10 s so
        // a persistently-erroring socket doesn't hammer socket creation.
        long lastErrorRebuildTick = 0;

        while (!ct.IsCancellationRequested && _running)
        {
            Socket? sock;
            long generationAtRead;
            lock (_socketLock)
            {
                sock = _recvSocket;
                generationAtRead = Interlocked.Read(ref _socketGeneration);
            }
            if (sock is null)
            {
                nullSocketStrikes++;
                // After ~5 s with no socket (setup failed during a rebuild and no
                // further network-change event fired), try to rebuild ourselves.
                if (nullSocketStrikes > 25 && _running)
                {
                    nullSocketStrikes = 0;
                    RebuildSockets("null-recovery");
                }
                try { await Task.Delay(200, ct).ConfigureAwait(false); } catch (OperationCanceledException) { break; }
                continue;
            }
            nullSocketStrikes = 0;

            EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
            int n;
            string fromIP;
            try
            {
                var result = await sock.ReceiveFromAsync(buffer, SocketFlags.None, remote, ct).ConfigureAwait(false);
                n = result.ReceivedBytes;
                fromIP = ((IPEndPoint)result.RemoteEndPoint).Address.ToString();
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { continue; }     // socket rebuilt — loop will pick up the new one
            catch (SocketException ex)
            {
                // If a rebuild ran while we were parked in ReceiveFromAsync, this
                // exception is our own teardown landing — expected, not a fault.
                // Logging it at error level and rebuilding again would double
                // every rebuild and bury real socket errors in noise.
                if (Interlocked.Read(ref _socketGeneration) != generationAtRead ||
                    ex.SocketErrorCode == SocketError.OperationAborted)
                {
                    LanLogger.Debug("Discovery",
                        $"recv wakeup during rebuild ({ex.SocketErrorCode}) — expected, continuing");
                    continue;
                }

                // Longer than any packet we read. Winsock reports it as an error
                // where macOS just truncates, but the socket is fine, and one
                // stray datagram must not cost a rebuild of all of them.
                if (ex.SocketErrorCode == SocketError.MessageSize) continue;

                // A genuine fault: network down or a reset can leave the socket
                // permanently broken. Force a rebuild so the loop doesn't spin
                // forever on a dead socket; the 10 s cooldown prevents hammering.
                LanLogger.Warn("Discovery", $"recv socket error: {ex.SocketErrorCode} {ex.Message}");
                var now = Environment.TickCount64;
                if (now - lastErrorRebuildTick > 10_000 && _running)
                {
                    lastErrorRebuildTick = now;
                    RebuildSockets("recv-error");
                }
                continue;
            }
            catch (Exception ex)
            {
                LanLogger.Warn("Discovery", $"recv loop unexpected: {ex.GetType().Name} {ex.Message}");
                continue;
            }

            if (n <= 0) continue;
            var data = new byte[n];
            Buffer.BlockCopy(buffer, 0, data, 0, n);
            HandleReceived(data, fromIP);
        }
    }

    private void HandleReceived(byte[] data, string fromIP)
    {
        var pkt = PacketValidator.ValidateDiscovery(data, fromIP, OwnPublicKeyB64, OwnIPs);
        if (pkt is null) return;

        CountRx(pkt.Type);
        var now = Environment.TickCount64;

        // Reply to "discovery" BEFORE the beacon dedup below. A peer that has
        // stopped hearing our beacons probes us with unicast "discovery" and
        // decides we're offline if no reply comes back; those probes share a
        // dedup key with the peer's regular 1.5 s beacon, so replying only
        // after the dedup gate silently ate most probe replies and made peers
        // flip us offline while we were alive. The reply has its own short
        // throttle so the 2-3 duplicate copies of one beacon still produce a
        // single reply. (Never reply to "discovery_reply" — infinite ping-pong
        // — nor to "goodbye".)
        if (pkt.Type == "discovery" && BuildPayload is not null)
        {
            if (!_lastReplied.TryGetValue(pkt.PublicKeyB64, out var lastReply) || now - lastReply >= ReplyThrottleMs)
            {
                _lastReplied[pkt.PublicKeyB64] = now;
                try
                {
                    var src = BuildPayload();
                    var reply = new DiscoveryPacket
                    {
                        Type         = "discovery_reply",
                        Username     = src.Username,
                        Port         = src.Port,
                        PublicKeyB64 = src.PublicKeyB64,
                        Ips          = src.Ips,
                        RelayIdHash  = src.RelayIdHash,
                        Caps         = src.Caps,
                    };
                    SendUdp(JsonSerializer.SerializeToUtf8Bytes(reply), fromIP, DiscoveryPort);
                }
                catch (Exception ex)
                {
                    LanLogger.Warn("Discovery", $"reply to {fromIP} failed: {ex.Message}");
                }
            }
        }

        // Suppress duplicate copies of the same beacon (we send to three targets per
        // interface so the receive socket sees each peer's beacon 2-3 times per cycle).
        var dedupKey = $"{pkt.PublicKeyB64}:{pkt.Type}";
        if (_lastSeen.TryGetValue(dedupKey, out var last) && now - last < DedupWindowMs)
            return;
        _lastSeen[dedupKey] = now;

        // A goodbye is a departure announcement: never reply, never treat it as
        // a heartbeat. Hand it straight to the handler so the peer flips offline
        // immediately instead of waiting out the silence timeout.
        if (pkt.Type == "goodbye")
        {
            LanLogger.Info("Discovery", $"rx goodbye from {fromIP} user='{pkt.Username}'");
            try { PeerDeparted?.Invoke(pkt.PublicKeyB64, fromIP); }
            catch (Exception ex)
            {
                LanLogger.Warn("Discovery", $"PeerDeparted handler threw: {ex.GetType().Name} {ex.Message}");
            }
            return;
        }

        LanLogger.Info("Discovery", $"rx {pkt.Type} from {fromIP} user='{pkt.Username}' port={pkt.Port}");
        try { PeerDiscovered?.Invoke(pkt, fromIP); }
        catch (Exception ex)
        {
            LanLogger.Warn("Discovery", $"PeerDiscovered handler threw: {ex.GetType().Name} {ex.Message}");
        }
    }
}
