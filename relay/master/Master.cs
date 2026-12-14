// Discovery, rendezvous and liveness for the remoteflash relay. The data plane
// never passes through this process: hosts register their public endpoint,
// clients look a device id up, and both sides receive the forwarder address
// plus each other's UDP endpoint so they can punch through NAT directly.

using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;

namespace Remoteflash.Master;

internal sealed class IpWindow
{
    public int Count;
    public long StartMs;
}

public sealed class HostStatus
{
    public string Id { get; set; } = "";
    public string Endpoint { get; set; } = "";
    public long LastSeenSeconds { get; set; }
    public string Key { get; set; } = "";
    public bool Account { get; set; }
    public ushort MaxBitrateMbps { get; set; }
}

public sealed class ForwarderStatus
{
    public string Endpoint { get; set; } = "";
    public long LastSeenSeconds { get; set; }
    public string Region { get; set; } = "";
    /// <summary>Active relay pairings: reported by the forwarder, or recent assignments for older forwarders.</summary>
    public int Load { get; set; }
    public bool LoadReported { get; set; }
    public bool Healthy { get; set; }
    public bool Draining { get; set; }
    public ulong Assigned { get; set; }
}

public sealed record HealthCheck(string Name, bool Ok, string State, string Detail);

public sealed record HealthReport(bool Ok, long Time, List<HealthCheck> Checks);

public sealed class StatusResponse
{
    public long UptimeSeconds { get; set; }
    public ulong Pairs { get; set; }
    public int Bindings { get; set; }
    public List<HostStatus> HostsUdp { get; set; } = [];
    public List<HostStatus> HostsTcp { get; set; } = [];
    public List<ForwarderStatus> ForwardersUdp { get; set; } = [];
    public List<ForwarderStatus> ForwardersTcp { get; set; } = [];
    public List<string> DrainingForwarders { get; set; } = [];
    public bool AccountConfigured { get; set; }
    public bool CreateUsers { get; set; }
    public bool EnterpriseSessions { get; set; }
    /// <summary>Where join links point; empty means registration links are unavailable.</summary>
    public string PublicOrigin { get; set; } = "";
    public HealthReport? Health { get; set; }
}

public sealed class Master
{
    public const long RegistrationTtlMs = 35_000;
    public const long ForwarderTtlMs = 20_000;
    /// <summary>Two missed 5 s hellos take a forwarder out of scheduling before it expires.</summary>
    public const long ForwarderHealthyMs = 12_000;
    public const long RecentAssignmentMs = 90_000;
    public const long SweeperStallMs = 15_000;
    public const int MaxRegistrations = 4096;
    public const int MaxControlPerIp = 60;
    public const long ControlWindowMs = 1000;
    public const int MaxTcpRecords = 128;
    public const int MaxRequestProofs = 524_288;
    public const int RegisterProofSkewSeconds = 30;

    private readonly record struct ControlPeer(IPEndPoint? Udp, TcpPeer? Tcp)
    {
        public EndPoint? RemoteEndPoint => Tcp?.RemoteEndPoint ?? Udp;
        public string Transport => Tcp is null ? "udp" : "tcp";
        public bool Matches(ControlPeer other) =>
            Tcp is not null ? Tcp == other.Tcp : Udp!.Equals(other.Udp);
    }

    private sealed record Registration(ControlPeer Peer, long LastSeenMs, byte[] HostKey, ushort MaxBitrate);
    private sealed class Forwarder(IPEndPoint endpoint)
    {
        private readonly Queue<long> _recent = new();
        private int _sinceReport;

        public IPEndPoint Endpoint { get; } = endpoint;
        public TcpPeer? Tcp { get; set; }
        public long LastSeenMs { get; set; }
        public string Region { get; set; } = "";
        public int? ReportedPairs { get; private set; }
        public ulong Assigned { get; private set; }

        public void Report(int? pairs)
        {
            ReportedPairs = pairs;
            _sinceReport = 0;
        }

        public void NoteAssigned(long nowMs)
        {
            Assigned++;
            _sinceReport++;
            _recent.Enqueue(nowMs);
        }

        /// <summary>
        /// The last reported pairings plus the ones assigned since that report;
        /// forwarders without the hello extension count recent assignments.
        /// </summary>
        public int Load(long nowMs)
        {
            while (_recent.Count > 0 && nowMs - _recent.Peek() > RecentAssignmentMs)
            {
                _recent.Dequeue();
            }
            return ReportedPairs is int pairs ? pairs + _sinceReport : _recent.Count;
        }
    }

    private readonly Config _config;
    private readonly object _mu = new();
    private readonly object _drainMu = new();
    private readonly Dictionary<string, Registration> _hostsUdp = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Registration> _hostsTcp = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Forwarder> _fwdUdp = new(StringComparer.Ordinal);
    private readonly Dictionary<string, Forwarder> _fwdTcp = new(StringComparer.Ordinal);
    private readonly Dictionary<string, byte[]> _bindings = new(StringComparer.Ordinal);
    private readonly Dictionary<IPAddress, IpWindow> _controlByIp = [];
    private readonly Dictionary<string, ulong> _requestProofs = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<TcpPeer, byte> _tcpPeers = new();
    private readonly HashSet<string> _drainingForwarders = new(StringComparer.Ordinal);
    private int _nextFwdUdp;
    private int _nextFwdTcp;
    private ulong _pairs;
    private readonly long _startedMs = Environment.TickCount64;

    private Socket? _udpSocket;
    private Socket? _probeSocket;
    private TcpListener? _tcpListener;
    private CancellationTokenSource? _shutdown;
    private Task? _sweeper;
    private Task? _udpLoop;
    private Task? _tcpLoop;
    private long _lastSweepMs;
    private string? _databaseError;

    public Master(Config config)
    {
        _config = config;
    }

    public Config Config => _config;
    public EnterpriseDirectory? Organizations { get; init; }
    public Store? Store { get; set; }
    public AccountService? Account { get; set; }
    public AuditLog Audit { get; } = new();
    public LoginLimiter Logins { get; } = new();
    public RequestLimiter Requests { get; } = new();

    // -------------------------------------------------------------- lifecycle

    public void LoadBindings()
    {
        if (Store is null)
        {
            return;
        }
        Dictionary<string, byte[]> bindings = Store.LoadBindings();
        lock (_mu)
        {
            foreach (var (id, key) in bindings)
            {
                _bindings[id] = key;
            }
        }
        if (bindings.Count > 0)
        {
            Log.Info("loaded device id bindings", ("count", bindings.Count), ("database", Store.Path));
        }
    }

    public void LoadForwarderDrains()
    {
        if (Store is null)
        {
            return;
        }
        HashSet<string> drains = Store.LoadForwarderDrains();
        lock (_mu)
        {
            _drainingForwarders.UnionWith(drains);
        }
    }

    /// <summary>
    /// A draining forwarder keeps relaying its current sessions but gets no new
    /// pairings. The flag outlives restarts of the forwarder and the master.
    /// Returns false when the endpoint is not an IPv4 host:port.
    /// </summary>
    public bool SetForwarderDraining(string endpoint, bool draining)
    {
        if (!IPEndPoint.TryParse(endpoint, out IPEndPoint? parsed) ||
            parsed.AddressFamily != AddressFamily.InterNetwork || parsed.Port == 0)
        {
            return false;
        }
        string key = parsed.ToString();
        // Serialized so the stored flag and the scheduler always end in the same state.
        lock (_drainMu)
        {
            Store?.SetForwarderDrain(key, draining);
            lock (_mu)
            {
                if (draining)
                {
                    _drainingForwarders.Add(key);
                }
                else
                {
                    _drainingForwarders.Remove(key);
                }
            }
        }
        Log.Info(draining ? "forwarder draining" : "forwarder enabled", ("endpoint", key));
        return true;
    }

    public bool ForgetId(string id)
    {
        lock (_mu)
        {
            if (!_bindings.Remove(id))
            {
                return false;
            }
            PersistBindingLocked(id, null);
            return true;
        }
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _shutdown = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);

        var udpSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            udpSocket.Bind(new IPEndPoint(IPAddress.Any, _config.Port));
        }
        catch (SocketException error)
        {
            udpSocket.Dispose();
            throw new InvalidOperationException($"bind UDP 0.0.0.0:{_config.Port}: {error.Message}", error);
        }
        _udpSocket = udpSocket;
        Log.Info($"remoteflash_master listening on UDP {_config.Port} (discovery only)");
        _udpLoop = Task.Run(() => RunUdpAsync(udpSocket, _shutdown.Token), CancellationToken.None);

        int probePort = _config.Port + 2;
        if (probePort <= 65535)
        {
            var probeSocket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            try
            {
                probeSocket.Bind(new IPEndPoint(IPAddress.Any, probePort));
                _probeSocket = probeSocket;
                Log.Info($"nat probe socket listening on UDP {probePort}");
                _ = Task.Run(() => RunUdpAsync(probeSocket, _shutdown.Token, probeOnly: true), CancellationToken.None);
            }
            catch (SocketException error)
            {
                probeSocket.Dispose();
                Log.Warn("cannot bind NAT probe socket, probing degraded",
                    ("port", probePort), ("error", error.Message));
            }
        }

        try
        {
            var listener = new TcpListener(IPAddress.Any, _config.Port);
            listener.Start();
            _tcpListener = listener;
            Log.Info($"remoteflash_master listening on TCP {_config.Port} (registration/lookup)");
            _tcpLoop = Task.Run(() => RunTcpAsync(listener, _shutdown.Token), CancellationToken.None);
        }
        catch (SocketException error)
        {
            Log.Warn("cannot listen on TCP, TCP rendezvous unavailable",
                ("port", _config.Port), ("error", error.Message));
        }

        Interlocked.Exchange(ref _lastSweepMs, Environment.TickCount64);
        _sweeper = Task.Run(() => RunSweeperAsync(_shutdown.Token), CancellationToken.None);
        return Task.CompletedTask;
    }

    public async Task StopAsync()
    {
        _shutdown?.Cancel();
        _udpSocket?.Dispose();
        _probeSocket?.Dispose();
        _tcpListener?.Stop();
        foreach (TcpPeer peer in _tcpPeers.Keys)
        {
            peer.Close();
        }
        if (_sweeper is not null)
        {
            try
            {
                await _sweeper.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
            }
        }
    }

    // ------------------------------------------------------------ registrations

    private void PersistBindingLocked(string id, byte[]? key)
    {
        if (Store is null)
        {
            return;
        }
        try
        {
            if (key is null)
            {
                Store.DeleteBinding(id);
            }
            else
            {
                Store.SaveBinding(id, key);
            }
        }
        catch (Exception error)
        {
            Log.Error("cannot persist binding", ("id", id), ("error", error.Message));
        }
    }

    private bool AllowControl(IPAddress ip)
    {
        long now = Environment.TickCount64;
        lock (_mu)
        {
            if (!_controlByIp.TryGetValue(ip, out IpWindow? entry) || now - entry.StartMs > ControlWindowMs)
            {
                _controlByIp[ip] = new IpWindow { Count = 1, StartMs = now };
                return true;
            }
            if (entry.Count >= MaxControlPerIp)
            {
                return false;
            }
            entry.Count++;
            return true;
        }
    }

    /// <summary>
    /// Region- and load-aware choice among forwarders with a recent hello that
    /// are not draining (see <see cref="ForwarderScheduler"/>). Callers hold
    /// <see cref="_mu"/>.
    /// </summary>
    private Forwarder? PickForwarderLocked(Dictionary<string, Forwarder> forwarders, ref int next,
        string hostRegion, string clientRegion)
    {
        long nowMs = Environment.TickCount64;
        List<ForwarderCandidate> candidates = [];
        foreach (var (key, node) in forwarders)
        {
            if (nowMs - node.LastSeenMs <= ForwarderHealthyMs && !_drainingForwarders.Contains(key))
            {
                candidates.Add(new ForwarderCandidate(key, node.Region, node.Load(nowMs)));
            }
        }
        int index = ForwarderScheduler.Pick(candidates, hostRegion, clientRegion, ref next);
        if (index < 0)
        {
            return null;
        }
        Forwarder chosen = forwarders[candidates[index].Key];
        chosen.NoteAssigned(nowMs);
        return chosen;
    }

    private bool RememberRequest(ReadOnlySpan<byte> message, ulong expires)
    {
        Span<byte> hash = stackalloc byte[SHA256.HashSizeInBytes];
        SHA256.HashData(message, hash);
        string digest = Convert.ToHexString(hash);
        lock (_mu)
        {
            return _requestProofs.Count < MaxRequestProofs && _requestProofs.TryAdd(digest, expires);
        }
    }

    /// <summary>
    /// Verifies the account tail of a complete Register message. The tail
    /// covers the credential part only: the host-signed register proof that
    /// follows it is outside the account signature, so the whole message must
    /// never be handed to the tail verifier.
    /// </summary>
    internal static bool TryVerifyRegisterTail(ReadOnlySpan<byte> message, ReadOnlySpan<byte> accountPublicKey,
        out AuthInfo info)
    {
        int accountRegisterSize = Wire.RegisterSize + Wire.AuthHeaderSize + Wire.DeviceCertSize;
        info = default;
        return message.Length == accountRegisterSize + Wire.RegisterProofSize &&
               Protocol.TryVerifyAuth(message[..accountRegisterSize], Wire.RegisterSize, accountPublicKey, out info);
    }

    private (DeviceCertificate? Cert, ReplyStatus Status) AuthorizeRegister(
        ReadOnlySpan<byte> message, string id, ReadOnlySpan<byte> hostKey)
    {
        // Register carries a device certificate from the account control plane
        // plus a proof of possession signed by the host key. Nothing else is
        // accepted: this master has no open or access-key mode.
        if (!TryVerifyRegisterTail(message, _config.AccountPublicKey, out AuthInfo info))
        {
            return (null, ReplyStatus.Unauthorized);
        }
        DeviceCertificate? cert = Protocol.DecodeDeviceCert(info.Payload);
        ulong now = Protocol.NowSeconds();
        if (cert is null || cert.DeviceId != id ||
            !cert.HostKey.AsSpan().SequenceEqual(hostKey) ||
            cert.IssuedAt > now + Wire.AuthTimestampSkewSeconds ||
            cert.NotAfter <= cert.IssuedAt || cert.NotAfter < now)
        {
            return (null, ReplyStatus.Unauthorized);
        }
        if ((Account is not null && Account.RevokedCert(cert.DeviceId, cert.TenantId, cert.IssuedAt)) ||
            Organizations?.RegisteredDevice(cert.DeviceId, cert.HostKey) != true)
        {
            return (null, ReplyStatus.Unauthorized);
        }
        if (info.Timestamp < now - RegisterProofSkewSeconds ||
            info.Timestamp > now + RegisterProofSkewSeconds)
        {
            return (null, ReplyStatus.Unauthorized);
        }
        ReadOnlySpan<byte> unsigned = message[..^Wire.SignatureSize];
        ReadOnlySpan<byte> signature = message[^Wire.SignatureSize..];
        if (!Ed25519Ops.Verify(hostKey, unsigned, signature))
        {
            return (null, ReplyStatus.Unauthorized);
        }
        if (!RememberRequest(unsigned, info.Timestamp + RegisterProofSkewSeconds))
        {
            return (null, ReplyStatus.Discard);
        }
        return (cert, ReplyStatus.Ok);
    }

    private SessionGrant.Claims? AuthorizeLookup(ReadOnlySpan<byte> message, string id)
    {
        if (!Protocol.TryVerifyAuth(message, Wire.LookupIdSize, _config.AccountPublicKey, out AuthInfo info))
        {
            return null;
        }
        var grant = SessionGrant.DecodeVerified(info.Payload, _config.AccountPublicKey, _config.DeploymentId, id,
            Protocol.NowSeconds());
        return grant is not null && Organizations?.MayUseGrant(grant, id) == true ? grant : null;
    }

    // --------------------------------------------------------------------- UDP

    private void SendUdp(Socket? socket, byte[] message, IPEndPoint? destination)
    {
        if (socket is null || destination is null)
        {
            return;
        }
        try
        {
            socket.SendTo(message, SocketFlags.None, destination);
        }
        catch (SocketException error)
        {
            Log.Warn("udp send failed", ("addr", destination), ("error", error.Message));
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private async Task RunUdpAsync(Socket socket, CancellationToken cancellationToken, bool probeOnly = false)
    {
        var buffer = new byte[2048];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                SocketReceiveFromResult result = await socket.ReceiveFromAsync(
                    buffer, SocketFlags.None, remote, cancellationToken).ConfigureAwait(false);
                var data = buffer.AsMemory(0, result.ReceivedBytes);
                if (data.Length < Wire.HeaderSize || !Protocol.IsControl(data.Span))
                {
                    continue;
                }
                var from = (IPEndPoint)result.RemoteEndPoint;
                if (probeOnly)
                {
                    if ((MessageType)data.Span[4] == MessageType.NatProbe)
                    {
                        HandleNatProbe(data.Span, from, secondary: true);
                    }
                }
                else if (AllowControl(from.Address))
                {
                    // Finish processing before reusing this socket's receive buffer.
                    await HandleControlAsync(data, new ControlPeer(from, null)).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException error)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                Log.Warn(probeOnly ? "probe udp read failed" : "udp read failed", ("error", error.Message));
            }
        }
    }

    private Task HandleControlAsync(ReadOnlyMemory<byte> data, ControlPeer from, TcpConnectionState? state = null)
    {
        switch ((MessageType)data.Span[4])
        {
            case MessageType.Register:
                return HandleRegisterAsync(data, from, state);
            case MessageType.LookupId:
                return HandleLookupAsync(data, from);
            case MessageType.ForwarderHello:
                HandleForwarderHello(data.Span, from);
                break;
            case MessageType.NatProbe when from.Udp is not null:
                HandleNatProbe(data.Span, from.Udp, secondary: false);
                break;
        }
        return Task.CompletedTask;
    }

    private Task SendControlAsync(ControlPeer destination, byte[] message)
    {
        if (destination.Tcp is not null)
        {
            return destination.Tcp.WriteRecordAsync(message);
        }
        SendUdp(_udpSocket, message, destination.Udp);
        return Task.CompletedTask;
    }

    private async Task HandleRegisterAsync(ReadOnlyMemory<byte> data, ControlPeer from, TcpConnectionState? state)
    {
        if (data.Length < Wire.RegisterSize)
        {
            return;
        }
        string id = Encoding.ASCII.GetString(data.Span.Slice(Wire.HeaderSize, Wire.IdSize));
        if (!Protocol.ValidId(id))
        {
            return;
        }
        if (state is not null && state.RegisteredId.Length > 0 && state.RegisteredId != id)
        {
            Log.Info("tcp connection attempted a second id, closing", ("id", id));
            from.Tcp!.Close();
            return;
        }
        bool tcp = from.Tcp is not null;
        var (cert, status) = AuthorizeRegister(data.Span, id,
            data.Span.Slice(Wire.HeaderSize + Wire.IdSize, Wire.IdentityKeySize));
        if (cert is null)
        {
            if (status != ReplyStatus.Discard)
            {
                await SendControlAsync(from, Protocol.WriteRegisterAck(status)).ConfigureAwait(false);
                if (!tcp)
                {
                    Log.Info("udp registration rejected", ("id", id), ("remote", from.Udp));
                }
            }
            return;
        }
        var hosts = tcp ? _hostsTcp : _hostsUdp;
        bool exists;
        bool collision;
        bool full;
        lock (_mu)
        {
            // Only a verified account certificate can establish or rotate a binding.
            if (!_bindings.TryGetValue(id, out var bound) || !bound.AsSpan().SequenceEqual(cert.HostKey))
            {
                _bindings[id] = cert.HostKey;
                PersistBindingLocked(id, cert.HostKey);
            }
            exists = hosts.TryGetValue(id, out Registration? existing);
            collision = existing is not null && !existing.Peer.Matches(from) &&
                Environment.TickCount64 - existing.LastSeenMs < 10_000;
            full = !exists && hosts.Count >= MaxRegistrations;
            if (!collision && !full)
            {
                hosts[id] = new Registration(from, Environment.TickCount64, cert.HostKey, cert.MaxBitrate);
            }
        }
        if (collision)
        {
            await SendControlAsync(from, Protocol.WriteRegisterAck(ReplyStatus.IdCollision)).ConfigureAwait(false);
            return;
        }
        if (full)
        {
            if (from.Tcp is not null)
            {
                from.Tcp.Close();
            }
            else
            {
                Log.Info("udp registration table full", ("id", id));
            }
            return;
        }
        if (state is not null)
        {
            state.RegisteredId = id;
        }
        if (!exists)
        {
            Log.Info($"{from.Transport} registered", ("id", id), ("remote", from.RemoteEndPoint));
        }
        await SendControlAsync(from, Protocol.WriteRegisterAck(ReplyStatus.Ok)).ConfigureAwait(false);
    }

    private async Task HandleLookupAsync(ReadOnlyMemory<byte> data, ControlPeer from)
    {
        if (data.Length < Wire.LookupIdSize)
        {
            return;
        }
        string id = Encoding.ASCII.GetString(data.Span.Slice(Wire.HeaderSize, Wire.IdSize));
        bool tcp = from.Tcp is not null;
        var grant = AuthorizeLookup(data.Span, id);
        if (grant is null)
        {
            await SendControlAsync(from, Protocol.WriteLookupReply(ReplyStatus.Unauthorized)).ConfigureAwait(false);
            if (!tcp)
            {
                Log.Info("udp lookup rejected", ("id", id), ("remote", from.Udp));
            }
            return;
        }

        ReplyStatus status;
        Registration? host;
        Forwarder? forwarder = null;
        lock (_mu)
        {
            var hosts = tcp ? _hostsTcp : _hostsUdp;
            if (!hosts.TryGetValue(id, out host) || Environment.TickCount64 - host.LastSeenMs > RegistrationTtlMs)
            {
                status = ReplyStatus.NotFound;
            }
            else if (!SHA256.HashData(host.HostKey).AsSpan().SequenceEqual(grant.HostHash))
            {
                status = ReplyStatus.Unauthorized;
            }
            else
            {
                string hostRegion = _config.Regions.Resolve((host.Peer.RemoteEndPoint as IPEndPoint)?.Address);
                string clientRegion = _config.Regions.Resolve((from.RemoteEndPoint as IPEndPoint)?.Address);
                forwarder = tcp
                    ? PickForwarderLocked(_fwdTcp, ref _nextFwdTcp, hostRegion, clientRegion)
                    : PickForwarderLocked(_fwdUdp, ref _nextFwdUdp, hostRegion, clientRegion);
                status = forwarder is null ? ReplyStatus.NoForwarder : ReplyStatus.Ok;
                if (forwarder is not null)
                {
                    _pairs++;
                }
            }
        }
        if (status != ReplyStatus.Ok)
        {
            await SendControlAsync(from, Protocol.WriteLookupReply(status)).ConfigureAwait(false);
            if (!tcp && status == ReplyStatus.NotFound)
            {
                Log.Info("udp lookup miss", ("id", id), ("remote", from.Udp));
            }
            return;
        }

        byte[] token = RandomNumberGenerator.GetBytes(Wire.TokenSize);
        byte[]? mac = _config.TokenSecret.Length > 0 ? Protocol.TokenMac(token, _config.TokenSecret) : null;
        IPEndPoint endpoint = forwarder!.Endpoint;
        byte[] forwarderIp = endpoint.Address.GetAddressBytes();
        if (forwarderIp.Length != 4)
        {
            if (!tcp)
            {
                Log.Warn("forwarder has no IPv4 address", ("endpoint", endpoint));
            }
            return;
        }
        byte[] forwarderPort = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(forwarderPort, (ushort)endpoint.Port);
        await SendControlAsync(from,
            Protocol.WriteLookupReplyOk(token, mac, forwarderIp, forwarderPort, host!.HostKey)).ConfigureAwait(false);
        await SendControlAsync(host.Peer,
            Protocol.WritePairOffer(token, mac, forwarderIp, forwarderPort)).ConfigureAwait(false);
        if (from.Udp is { } client && host.Peer.Udp is { } hostAddress)
        {
            SendPeerInfo(client, hostAddress);
            SendPeerInfo(hostAddress, client);
            Log.Info("udp paired", ("client", client), ("id", id), ("host", hostAddress), ("forwarder", endpoint));
        }
        else
        {
            Log.Info("tcp paired", ("id", id), ("forwarder", endpoint));
        }
    }

    private void SendPeerInfo(IPEndPoint destination, IPEndPoint peer)
    {
        Span<byte> address = stackalloc byte[4];
        if (peer.Address.TryWriteBytes(address, out _))
        {
            Span<byte> port = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(port, (ushort)peer.Port);
            SendUdp(_udpSocket, Protocol.WritePeerInfo(address, port), destination);
        }
    }

    private void HandleForwarderHello(ReadOnlySpan<byte> data, ControlPeer from)
    {
        if (data.Length < Wire.ForwarderHelloSize ||
            !Protocol.VerifyForwarderHello(data, _config.ForwarderSecret))
        {
            if (from.Tcp is not null)
            {
                Log.Warn("rejected unauthenticated tcp forwarder hello");
                from.Tcp.Close();
            }
            else
            {
                Log.Warn("rejected unauthenticated forwarder hello", ("remote", from.Udp));
            }
            return;
        }
        if (from.RemoteEndPoint is not IPEndPoint remote ||
            !TryForwarderEndpoint(data, remote.Address, out IPEndPoint? endpoint))
        {
            return;
        }
        string key = endpoint!.ToString();
        var forwarders = from.Tcp is null ? _fwdUdp : _fwdTcp;
        bool extended = Protocol.TryReadForwarderHelloExt(data, _config.ForwarderSecret, out ushort pairs,
            out string region);
        bool existed;
        lock (_mu)
        {
            existed = forwarders.TryGetValue(key, out Forwarder? forwarder);
            forwarder ??= forwarders[key] = new Forwarder(endpoint);
            forwarder.Tcp = from.Tcp;
            forwarder.LastSeenMs = Environment.TickCount64;
            forwarder.Region = extended ? region : "";
            forwarder.Report(extended ? pairs : null);
        }
        if (!existed)
        {
            Log.Info($"{from.Transport} forwarder joined", ("endpoint", key));
        }
    }

    private static bool TryForwarderEndpoint(ReadOnlySpan<byte> data, IPAddress source, out IPEndPoint? endpoint)
    {
        endpoint = null;
        int port = BinaryPrimitives.ReadUInt16BigEndian(data.Slice(5, 2));
        IPAddress advertised = new(data.Slice(7, 4));
        if (advertised.Equals(IPAddress.Any))
        {
            advertised = source;
        }
        if (advertised.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }
        endpoint = new IPEndPoint(advertised, port);
        return true;
    }

    private void HandleNatProbe(ReadOnlySpan<byte> data, IPEndPoint from, bool secondary)
    {
        Span<byte> address = stackalloc byte[4];
        if (data.Length < Wire.NatProbeSize || !from.Address.TryWriteBytes(address, out _))
        {
            return;
        }
        Span<byte> port = stackalloc byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(port, (ushort)from.Port);
        byte[] reply = Protocol.WriteNatReply(data.Slice(Wire.HeaderSize, 4), address, port);
        if (!secondary)
        {
            SendUdp(_udpSocket, reply, from);
        }
        SendUdp(_probeSocket, reply, from);
    }

    // --------------------------------------------------------------------- TCP

    private sealed class TcpConnectionState
    {
        public long WindowStartMs = Environment.TickCount64;
        public int Records;
        public string RegisteredId = "";
    }

    private bool AllowTcpRecord(TcpConnectionState state)
    {
        long now = Environment.TickCount64;
        if (now - state.WindowStartMs > 1000)
        {
            state.WindowStartMs = now;
            state.Records = 0;
        }
        state.Records++;
        return state.Records <= MaxTcpRecords;
    }

    private async Task RunTcpAsync(TcpListener listener, CancellationToken cancellationToken)
    {
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                TcpClient client = await listener.AcceptTcpClientAsync(cancellationToken).ConfigureAwait(false);
                var peer = new TcpPeer(client);
                _tcpPeers[peer] = 0;
                _ = Task.Run(() => HandleTcpConnectionAsync(peer, cancellationToken), CancellationToken.None);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException error)
            {
                if (cancellationToken.IsCancellationRequested)
                {
                    return;
                }
                Log.Warn("tcp accept failed", ("error", error.Message));
            }
        }
    }

    private async Task HandleTcpConnectionAsync(TcpPeer peer, CancellationToken cancellationToken)
    {
        var state = new TcpConnectionState();
        try
        {
            var header = new byte[2];
            var record = new byte[Wire.MaxRecordSize];
            while (!cancellationToken.IsCancellationRequested)
            {
                await peer.Stream.ReadExactlyAsync(header, cancellationToken).ConfigureAwait(false);
                int size = BinaryPrimitives.ReadUInt16LittleEndian(header);
                if (size == 0 || size > Wire.MaxRecordSize)
                {
                    return;
                }
                await peer.Stream.ReadExactlyAsync(record.AsMemory(0, size), cancellationToken).ConfigureAwait(false);
                if (!AllowTcpRecord(state))
                {
                    Log.Warn("tcp record flood on a control connection, closing");
                    return;
                }
                if (size < Wire.HeaderSize || !Protocol.IsControl(record.AsSpan(0, size)))
                {
                    return;
                }
                await HandleControlAsync(record.AsMemory(0, size), new ControlPeer(null, peer), state)
                    .ConfigureAwait(false);
            }
        }
        catch (Exception error) when (error is IOException or OperationCanceledException or
                                      ObjectDisposedException or SocketException)
        {
            // EOF, local shutdown or a socket failure all retire this peer.
        }
        finally
        {
            peer.Close();
            OnTcpClosed(peer, state.RegisteredId);
            _tcpPeers.TryRemove(peer, out _);
        }
    }

    private void OnTcpClosed(TcpPeer peer, string id)
    {
        lock (_mu)
        {
            if (id.Length != 0 && _hostsTcp.TryGetValue(id, out var host) && host.Peer.Tcp == peer)
            {
                _hostsTcp.Remove(id);
            }
            foreach (var (key, forwarder) in _fwdTcp)
            {
                if (forwarder.Tcp == peer)
                {
                    _fwdTcp.Remove(key);
                }
            }
        }
    }

    // ------------------------------------------------------------------ sweeper

    private async Task RunSweeperAsync(CancellationToken cancellationToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        long lastPruneMs = Environment.TickCount64;
        try
        {
            while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
            {
                // One failed pass (typically the database) must not end the
                // loop: that would leave registrations and leases unswept
                // while the process still looks alive.
                try
                {
                    Sweep();
                    Interlocked.Exchange(ref _lastSweepMs, Environment.TickCount64);
                    if (!CheckDatabase())
                    {
                        continue;
                    }
                    if (Account is not null && Environment.TickCount64 - lastPruneMs >= 60_000)
                    {
                        lastPruneMs = Environment.TickCount64;
                        Account.Prune();
                        Organizations?.PruneSessionLeases();
                    }
                }
                catch (Exception error) when (error is not OperationCanceledException)
                {
                    Log.Warn("maintenance pass failed", ("error", error.Message));
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    /// <summary>Probes the database (reconnecting if needed) and logs state changes.</summary>
    private bool CheckDatabase()
    {
        if (Store is null)
        {
            return true;
        }
        string? error = Store.CheckHealth();
        string? previous = Interlocked.Exchange(ref _databaseError, error);
        if (error is not null && previous is null)
        {
            Log.Error("database unavailable", ("error", error));
        }
        else if (error is null && previous is not null)
        {
            Log.Info("database available again");
        }
        return error is null;
    }

    public HealthReport Health()
    {
        long nowMs = Environment.TickCount64;
        List<HealthCheck> checks = [];
        if (Store is not null)
        {
            CheckDatabase();
            string? error = Volatile.Read(ref _databaseError);
            checks.Add(new HealthCheck("database", error is null, error is null ? "ok" : "unavailable", error ?? ""));
        }
        checks.Add(Loop("udp", _udpLoop));
        checks.Add(Loop("tcp", _tcpLoop));
        HealthCheck sweeper = Loop("sweeper", _sweeper);
        long sinceSweep = nowMs - Interlocked.Read(ref _lastSweepMs);
        if (sweeper.Ok && sinceSweep > SweeperStallMs)
        {
            sweeper = new HealthCheck("sweeper", false, "stalled", $"last pass {sinceSweep / 1000} s ago");
        }
        checks.Add(sweeper);
        return new HealthReport(checks.All(check => check.Ok), DateTimeOffset.UtcNow.ToUnixTimeSeconds(), checks);

        static HealthCheck Loop(string name, Task? task) => task is { IsCompleted: false }
            ? new HealthCheck(name, true, "ok", "")
            : new HealthCheck(name, false, "stopped", task?.Exception?.GetBaseException().Message ?? "not running");
    }

    private void Sweep()
    {
        long nowMs = Environment.TickCount64;
        ulong nowSeconds = Protocol.NowSeconds();
        List<(string Message, string Field, string Key)> expired = [];
        HashSet<TcpPeer> closing = [];
        lock (_mu)
        {
            foreach (var (digest, expires) in _requestProofs)
                if (expires < nowSeconds)
                    _requestProofs.Remove(digest);
            foreach (var (ip, window) in _controlByIp)
                if (nowMs - window.StartMs > ControlWindowMs * 5)
                    _controlByIp.Remove(ip);

            Expire(_hostsUdp, RegistrationTtlMs, h => (h.LastSeenMs, h.Peer.Tcp), "udp registration expired", "id");
            Expire(_hostsTcp, RegistrationTtlMs, h => (h.LastSeenMs, h.Peer.Tcp), "tcp registration expired", "id");
            Expire(_fwdUdp, ForwarderTtlMs, f => (f.LastSeenMs, f.Tcp), "udp forwarder expired", "endpoint");
            Expire(_fwdTcp, ForwarderTtlMs, f => (f.LastSeenMs, f.Tcp), "tcp forwarder expired", "endpoint");
        }
        // Socket teardown and logging must stay outside the registration lock.
        foreach (var peer in closing)
            peer.Close();
        foreach (var (message, field, key) in expired)
            Log.Info(message, (field, key));

        void Expire<T>(Dictionary<string, T> entries, long ttl, Func<T, (long, TcpPeer?)> state,
            string message, string field)
        {
            foreach (var (key, entry) in entries)
            {
                var (lastSeen, peer) = state(entry);
                if (nowMs - lastSeen <= ttl)
                    continue;
                entries.Remove(key);
                expired.Add((message, field, key));
                if (peer is not null)
                    closing.Add(peer);
            }
        }
    }

    // ------------------------------------------------------------------- status

    public StatusResponse Status()
    {
        long nowMs = Environment.TickCount64;
        StatusResponse status;
        lock (_mu)
        {
            status = new StatusResponse
            {
                UptimeSeconds = (nowMs - _startedMs) / 1000,
                Pairs = _pairs,
                Bindings = _bindings.Count,
                AccountConfigured = Account is not null,
                CreateUsers = Account?.Auth.Settings.Mode != "oidc",
                HostsUdp = HostStatuses(_hostsUdp, nowMs),
                HostsTcp = HostStatuses(_hostsTcp, nowMs),
                ForwardersUdp = ForwarderStatuses(_fwdUdp, nowMs),
                ForwardersTcp = ForwarderStatuses(_fwdTcp, nowMs),
                DrainingForwarders = _drainingForwarders.Order(StringComparer.Ordinal).ToList(),
                EnterpriseSessions = Organizations is not null,
                PublicOrigin = _config.PublicOrigin,
            };
        }
        status.Health = Health();
        return status;
    }

    private static List<HostStatus> HostStatuses(Dictionary<string, Registration> hosts, long nowMs) =>
        hosts.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => new HostStatus
            {
                Id = entry.Key,
                Endpoint = entry.Value.Peer.RemoteEndPoint?.ToString() ?? "",
                LastSeenSeconds = (nowMs - entry.Value.LastSeenMs) / 1000,
                Key = Convert.ToHexString(entry.Value.HostKey.AsSpan(0, 4)).ToLowerInvariant(),
                Account = true,
                MaxBitrateMbps = entry.Value.MaxBitrate,
            }).ToList();

    private List<ForwarderStatus> ForwarderStatuses(Dictionary<string, Forwarder> forwarders, long nowMs) =>
        forwarders.OrderBy(entry => entry.Key, StringComparer.Ordinal)
            .Select(entry => new ForwarderStatus
            {
                Endpoint = entry.Value.Endpoint.ToString(),
                LastSeenSeconds = (nowMs - entry.Value.LastSeenMs) / 1000,
                Region = entry.Value.Region,
                Load = entry.Value.Load(nowMs),
                LoadReported = entry.Value.ReportedPairs is not null,
                Healthy = nowMs - entry.Value.LastSeenMs <= ForwarderHealthyMs,
                Draining = _drainingForwarders.Contains(entry.Key),
                Assigned = entry.Value.Assigned,
            }).ToList();
}

/// <summary>One length-framed control connection (u16 little-endian records).</summary>
public sealed class TcpPeer : IDisposable
{
    private readonly TcpClient _client;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private int _closed;

    public TcpPeer(TcpClient client)
    {
        _client = client;
        _client.NoDelay = true;
        Stream = client.GetStream();
        // Captured once: the socket throws after Dispose, and /api/status can
        // still list the registration while the closed peer is being removed.
        RemoteEndPoint = client.Client.RemoteEndPoint;
    }

    public NetworkStream Stream { get; }
    public EndPoint? RemoteEndPoint { get; }

    public async Task WriteRecordAsync(byte[] record)
    {
        if (Volatile.Read(ref _closed) != 0)
        {
            return;
        }
        byte[] frame = new byte[2 + record.Length];
        BinaryPrimitives.WriteUInt16LittleEndian(frame, (ushort)record.Length);
        record.CopyTo(frame, 2);
        await _writeLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (Volatile.Read(ref _closed) != 0)
            {
                return;
            }
            await Stream.WriteAsync(frame).ConfigureAwait(false);
        }
        catch (IOException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            _writeLock.Release();
        }
    }

    public void Close()
    {
        if (Interlocked.Exchange(ref _closed, 1) != 0)
        {
            return;
        }
        try
        {
            _client.Close();
        }
        catch (IOException)
        {
        }
    }

    public void Dispose()
    {
        Close();
        Stream.Dispose();
        _writeLock.Dispose();
    }
}
