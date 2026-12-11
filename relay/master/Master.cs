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

internal readonly record struct RegisterAuth(bool Account, byte[]? TenantId, ushort MaxBitrate, byte[]? HostHash = null);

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
            Tcp is not null ? Tcp == other.Tcp : Udp!.ToString() == other.Udp!.ToString();
    }

    private sealed record Registration(ControlPeer Peer, long LastSeenMs, byte[] HostKey, RegisterAuth Auth);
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
    private readonly Dictionary<string, IpWindow> _controlByIp = new(StringComparer.Ordinal);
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
                _ = Task.Run(() => RunProbeAsync(probeSocket, _shutdown.Token), CancellationToken.None);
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

    private (ReplyStatus Status, bool Ok) UpdateBinding(string id, byte[] hostKey, bool account)
    {
        lock (_mu)
        {
            if (!_bindings.TryGetValue(id, out byte[]? bound))
            {
                _bindings[id] = hostKey;
                PersistBindingLocked(id, hostKey);
                return (ReplyStatus.Ok, true);
            }
            if (bound.AsSpan().SequenceEqual(hostKey))
            {
                return (ReplyStatus.Ok, true);
            }
            if (!account)
            {
                return (ReplyStatus.IdMismatch, false);
            }
            _bindings[id] = hostKey;
            PersistBindingLocked(id, hostKey);
            return (ReplyStatus.Ok, true);
        }
    }

    private bool AllowControl(string ip)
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
        List<Forwarder> nodes = [];
        List<ForwarderCandidate> candidates = [];
        foreach (var (key, node) in forwarders)
        {
            if (nowMs - node.LastSeenMs <= ForwarderHealthyMs && !_drainingForwarders.Contains(key))
            {
                nodes.Add(node);
                candidates.Add(new ForwarderCandidate(key, node.Region, node.Load(nowMs)));
            }
        }
        int index = ForwarderScheduler.Pick(candidates, hostRegion, clientRegion, ref next);
        if (index < 0)
        {
            return null;
        }
        nodes[index].NoteAssigned(nowMs);
        return nodes[index];
    }

    private bool RememberRequest(ReadOnlySpan<byte> message, ulong expires)
    {
        string digest = Convert.ToHexString(SHA256.HashData(message));
        lock (_mu)
        {
            if (_requestProofs.ContainsKey(digest) || _requestProofs.Count >= MaxRequestProofs)
            {
                return false;
            }
            _requestProofs[digest] = expires;
            return true;
        }
    }

    private (RegisterAuth Auth, ReplyStatus Status, bool Ok) AuthorizeRegister(
        byte[] message, string id, ReadOnlySpan<byte> hostKey)
    {
        byte[] credential = message;
        if (_config.AccountPublicKey.Length > 0)
        {
            int accountRegisterSize = Wire.RegisterSize + Wire.AuthHeaderSize + Wire.DeviceCertSize;
            if (message.Length != accountRegisterSize + Wire.RegisterProofSize)
            {
                return (default, ReplyStatus.Unauthorized, false);
            }
            credential = message[..accountRegisterSize];
        }
        if (!Protocol.TryVerifyAuth(credential, Wire.RegisterSize, _config.AccessKey,
                _config.AccountPublicKey, out AuthInfo info))
        {
            return (default, ReplyStatus.Unauthorized, false);
        }

        if (_config.AccountPublicKey.Length > 0)
        {
            if (info.Mode != AuthMode.Account)
            {
                return (default, ReplyStatus.Unauthorized, false);
            }
            DeviceCertificate? cert = Protocol.DecodeDeviceCert(info.Payload);
            ulong now = Protocol.NowSeconds();
            if (cert is null || cert.DeviceId != id ||
                !cert.HostKey.AsSpan().SequenceEqual(hostKey) ||
                cert.IssuedAt > now + Wire.AuthTimestampSkewSeconds ||
                cert.NotAfter <= cert.IssuedAt || cert.NotAfter < now)
            {
                return (default, ReplyStatus.Unauthorized, false);
            }
            if ((Account is not null && Account.RevokedCert(cert.DeviceId, cert.TenantId, cert.IssuedAt)) ||
                (_config.Enterprise && Organizations?.RegisteredDevice(cert.DeviceId, cert.HostKey) != true))
            {
                return (default, ReplyStatus.Unauthorized, false);
            }
            if (info.Timestamp < now - RegisterProofSkewSeconds ||
                info.Timestamp > now + RegisterProofSkewSeconds)
            {
                return (default, ReplyStatus.Unauthorized, false);
            }
            ReadOnlySpan<byte> unsigned = message.AsSpan(0, message.Length - Wire.SignatureSize);
            ReadOnlySpan<byte> signature = message.AsSpan(message.Length - Wire.SignatureSize);
            if (!Ed25519Ops.Verify(hostKey, unsigned, signature))
            {
                return (default, ReplyStatus.Unauthorized, false);
            }
            if (!RememberRequest(unsigned, info.Timestamp + RegisterProofSkewSeconds))
            {
                return (default, ReplyStatus.Discard, false);
            }
            return (new RegisterAuth(true, cert.TenantId, cert.MaxBitrate), ReplyStatus.Ok, true);
        }

        if (_config.AccessKey.Length > 0 && info.Mode != AuthMode.AccessKey)
        {
            return (default, ReplyStatus.Unauthorized, false);
        }
        if (info.Mode == AuthMode.AccessKey &&
            !RememberRequest(message, info.Timestamp + Wire.AuthTimestampSkewSeconds))
        {
            return (default, ReplyStatus.Discard, false);
        }
        return (default, ReplyStatus.Ok, true);
    }

    private (RegisterAuth Auth, ReplyStatus Status, bool Ok) AuthorizeLookup(byte[] message, string id)
    {
        if (!Protocol.TryVerifyAuth(message, Wire.LookupIdSize, _config.AccessKey,
                _config.AccountPublicKey, out AuthInfo info))
        {
            return (default, ReplyStatus.Unauthorized, false);
        }
        if (_config.AccountPublicKey.Length > 0)
        {
            if (info.Mode != AuthMode.Account)
            {
                return (default, ReplyStatus.Unauthorized, false);
            }
            ulong now = Protocol.NowSeconds();
            if (_config.Enterprise)
            {
                var grant = SessionGrant.DecodeVerified(info.Payload, _config.AccountPublicKey, _config.DeploymentId, id, now);
                if (grant is null || Organizations?.MayUseGrant(grant, id) != true)
                    return (default, ReplyStatus.Unauthorized, false);
                return (new RegisterAuth(true, Convert.FromHexString(grant.Organization), 0, grant.HostHash), ReplyStatus.Ok, true);
            }
            SessionTicket? ticket = Protocol.DecodeSessionTicket(info.Payload);
            if (ticket is null || ticket.DeviceId != id ||
                ticket.IssuedAt > now + Wire.AuthTimestampSkewSeconds ||
                ticket.NotAfter <= ticket.IssuedAt || ticket.NotAfter < now)
            {
                return (default, ReplyStatus.Unauthorized, false);
            }
            if (Account is not null &&
                Account.RevokedTicket(ticket.DeviceId, ticket.UserId, ticket.TenantId, ticket.IssuedAt))
            {
                return (default, ReplyStatus.Unauthorized, false);
            }
            return (new RegisterAuth(true, ticket.TenantId, ticket.MaxBitrate), ReplyStatus.Ok, true);
        }
        if (_config.AccessKey.Length > 0 && info.Mode != AuthMode.AccessKey)
        {
            return (default, ReplyStatus.Unauthorized, false);
        }
        if (info.Mode == AuthMode.AccessKey &&
            !RememberRequest(message, info.Timestamp + Wire.AuthTimestampSkewSeconds))
        {
            return (default, ReplyStatus.Discard, false);
        }
        return (default, ReplyStatus.Ok, true);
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

    private async Task RunUdpAsync(Socket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                SocketReceiveFromResult result = await socket.ReceiveFromAsync(
                    buffer, SocketFlags.None, remote, cancellationToken).ConfigureAwait(false);
                if (result.ReceivedBytes == 0)
                {
                    continue;
                }
                byte[] message = buffer.AsSpan(0, result.ReceivedBytes).ToArray();
                await HandleUdpAsync(message, (IPEndPoint)result.RemoteEndPoint).ConfigureAwait(false);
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
                Log.Warn("udp read failed", ("error", error.Message));
            }
        }
    }

    private async Task RunProbeAsync(Socket socket, CancellationToken cancellationToken)
    {
        var buffer = new byte[2048];
        EndPoint remote = new IPEndPoint(IPAddress.Any, 0);
        while (!cancellationToken.IsCancellationRequested)
        {
            try
            {
                SocketReceiveFromResult result = await socket.ReceiveFromAsync(
                    buffer, SocketFlags.None, remote, cancellationToken).ConfigureAwait(false);
                if (result.ReceivedBytes < Wire.NatProbeSize || !Protocol.IsControl(buffer.AsSpan(0, result.ReceivedBytes)) ||
                    (MessageType)buffer[4] != MessageType.NatProbe)
                {
                    continue;
                }
                HandleNatProbe(buffer.AsSpan(0, result.ReceivedBytes).ToArray(),
                    (IPEndPoint)result.RemoteEndPoint, secondary: true);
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
                Log.Warn("probe udp read failed", ("error", error.Message));
            }
        }
    }

    private Task HandleUdpAsync(byte[] data, IPEndPoint from)
    {
        if (data.Length < Wire.HeaderSize || !Protocol.IsControl(data) || !AllowControl(from.Address.ToString()))
        {
            return Task.CompletedTask;
        }
        return HandleControlAsync(data, new ControlPeer(from, null));
    }

    private Task HandleControlAsync(byte[] data, ControlPeer from, TcpConnectionState? state = null)
    {
        switch ((MessageType)data[4])
        {
            case MessageType.Register:
                return HandleRegisterAsync(data, from, state);
            case MessageType.LookupId:
                return HandleLookupAsync(data, from);
            case MessageType.ForwarderHello:
                HandleForwarderHello(data, from);
                break;
            case MessageType.NatProbe when from.Udp is not null:
                HandleNatProbe(data, from.Udp, secondary: false);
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

    private async Task HandleRegisterAsync(byte[] data, ControlPeer from, TcpConnectionState? state)
    {
        if (data.Length < Wire.RegisterSize)
        {
            return;
        }
        string id = Encoding.ASCII.GetString(data, 5, Wire.IdSize);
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
        ReadOnlySpan<byte> hostKey = data.AsSpan(5 + Wire.IdSize, Wire.IdentityKeySize);
        (RegisterAuth auth, ReplyStatus status, bool ok) = AuthorizeRegister(data, id, hostKey);
        if (!ok)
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
        byte[] key = hostKey.ToArray();
        (status, ok) = UpdateBinding(id, key, auth.Account);
        if (!ok)
        {
            await SendControlAsync(from, Protocol.WriteRegisterAck(status)).ConfigureAwait(false);
            if (!tcp)
            {
                Log.Info("udp registration identity key mismatch", ("id", id));
            }
            return;
        }

        var hosts = tcp ? _hostsTcp : _hostsUdp;
        bool exists;
        bool collision;
        bool full;
        lock (_mu)
        {
            exists = hosts.TryGetValue(id, out Registration? existing);
            collision = existing is not null && !existing.Peer.Matches(from) &&
                Environment.TickCount64 - existing.LastSeenMs < 10_000;
            full = !exists && hosts.Count >= MaxRegistrations;
            if (!collision && !full)
            {
                hosts[id] = new Registration(from, Environment.TickCount64, key, auth);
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

    private async Task HandleLookupAsync(byte[] data, ControlPeer from)
    {
        if (data.Length < Wire.LookupIdSize)
        {
            return;
        }
        string id = Encoding.ASCII.GetString(data, 5, Wire.IdSize);
        bool tcp = from.Tcp is not null;
        (RegisterAuth auth, ReplyStatus status, bool ok) = AuthorizeLookup(data, id);
        if (!ok)
        {
            if (status != ReplyStatus.Discard)
            {
                await SendControlAsync(from, Protocol.WriteLookupReply(status)).ConfigureAwait(false);
                if (!tcp)
                {
                    Log.Info("udp lookup rejected", ("id", id), ("remote", from.Udp));
                }
            }
            return;
        }

        Registration? host;
        Forwarder? forwarder = null;
        lock (_mu)
        {
            var hosts = tcp ? _hostsTcp : _hostsUdp;
            if (!hosts.TryGetValue(id, out host) || Environment.TickCount64 - host.LastSeenMs > RegistrationTtlMs)
            {
                status = ReplyStatus.NotFound;
            }
            else if (auth.HostHash is not null && !SHA256.HashData(host.HostKey).AsSpan().SequenceEqual(auth.HostHash))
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
        byte[] address = peer.Address.GetAddressBytes();
        if (address.Length != 4)
        {
            return;
        }
        byte[] port = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(port, (ushort)peer.Port);
        SendUdp(_udpSocket, Protocol.WritePeerInfo(address, port), destination);
    }

    private void HandleForwarderHello(byte[] data, ControlPeer from)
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
            if (!existed && from.Tcp is not null)
            {
                Log.Info("tcp forwarder joined", ("endpoint", key));
            }
        }
        if (!existed && from.Tcp is null)
        {
            Log.Info("udp forwarder joined", ("endpoint", key));
        }
    }

    private static bool TryForwarderEndpoint(byte[] data, IPAddress source, out IPEndPoint? endpoint)
    {
        endpoint = null;
        int port = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(5, 2));
        IPAddress advertised = new(data.AsSpan(7, 4));
        if (advertised.Equals(IPAddress.Any))
        {
            advertised = source;
        }
        byte[] bytes = advertised.GetAddressBytes();
        if (bytes.Length != 4)
        {
            return false;
        }
        endpoint = new IPEndPoint(advertised, port);
        return true;
    }

    private void HandleNatProbe(byte[] data, IPEndPoint from, bool secondary)
    {
        if (data.Length < Wire.NatProbeSize)
        {
            return;
        }
        byte[] address = from.Address.GetAddressBytes();
        if (address.Length != 4)
        {
            return;
        }
        byte[] port = new byte[2];
        BinaryPrimitives.WriteUInt16BigEndian(port, (ushort)from.Port);
        byte[] reply = Protocol.WriteNatReply(data.AsSpan(5, 4), address, port);
        if (secondary)
        {
            SendUdp(_probeSocket, reply, from);
            return;
        }
        SendUdp(_udpSocket, reply, from);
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
                if (!Protocol.IsControl(record.AsSpan(0, size)))
                {
                    return;
                }
                byte[] message = record.AsSpan(0, size).ToArray();
                await HandleControlAsync(message, new ControlPeer(null, peer), state).ConfigureAwait(false);
            }
        }
        catch (EndOfStreamException)
        {
        }
        catch (IOException)
        {
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (SocketException)
        {
        }
        finally
        {
            peer.Close();
            OnTcpClosed(peer);
            _tcpPeers.TryRemove(peer, out _);
        }
    }

    private void OnTcpClosed(TcpPeer peer)
    {
        lock (_mu)
        {
            foreach (string id in _hostsTcp
                         .Where(entry => entry.Value.Peer.Tcp == peer).Select(entry => entry.Key).ToList())
            {
                _hostsTcp.Remove(id);
            }
            foreach (string key in _fwdTcp
                         .Where(entry => entry.Value.Tcp == peer).Select(entry => entry.Key).ToList())
            {
                _fwdTcp.Remove(key);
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
        List<string> expiredHosts;
        List<string> expiredTcpHosts;
        List<string> expiredUdpForwarders;
        List<string> expiredTcpForwarders;
        List<TcpPeer> closingPeers = [];
        lock (_mu)
        {
            foreach (string digest in _requestProofs
                         .Where(entry => entry.Value < nowSeconds).Select(entry => entry.Key).ToList())
            {
                _requestProofs.Remove(digest);
            }
            expiredHosts = RemoveExpired(_hostsUdp, entry => entry.LastSeenMs, entry => entry.Peer.Tcp,
                nowMs - RegistrationTtlMs, closingPeers);
            expiredTcpHosts = RemoveExpired(_hostsTcp, entry => entry.LastSeenMs, entry => entry.Peer.Tcp,
                nowMs - RegistrationTtlMs, closingPeers);
            expiredUdpForwarders = RemoveExpired(_fwdUdp, entry => entry.LastSeenMs, entry => entry.Tcp,
                nowMs - ForwarderTtlMs, closingPeers);
            expiredTcpForwarders = RemoveExpired(_fwdTcp, entry => entry.LastSeenMs, entry => entry.Tcp,
                nowMs - ForwarderTtlMs, closingPeers);
            foreach (string ip in _controlByIp
                         .Where(entry => nowMs - entry.Value.StartMs > ControlWindowMs * 5)
                         .Select(entry => entry.Key).ToList())
            {
                _controlByIp.Remove(ip);
            }
        }
        foreach (TcpPeer peer in closingPeers.Distinct())
        {
            peer.Close();
        }
        foreach (string id in expiredHosts)
        {
            Log.Info("udp registration expired", ("id", id));
        }
        foreach (string id in expiredTcpHosts)
        {
            Log.Info("tcp registration expired", ("id", id));
        }
        foreach (string key in expiredUdpForwarders)
        {
            Log.Info("udp forwarder expired", ("endpoint", key));
        }
        foreach (string key in expiredTcpForwarders)
        {
            Log.Info("tcp forwarder expired", ("endpoint", key));
        }
    }

    private static List<string> RemoveExpired<T>(Dictionary<string, T> entries, Func<T, long> lastSeen,
        Func<T, TcpPeer?> tcpPeer, long cutoff, List<TcpPeer> closingPeers)
    {
        List<string> expired = [];
        foreach (var (key, entry) in entries)
        {
            if (lastSeen(entry) < cutoff)
            {
                expired.Add(key);
                if (tcpPeer(entry) is { } peer)
                {
                    closingPeers.Add(peer);
                }
            }
        }
        foreach (string key in expired)
        {
            entries.Remove(key);
        }
        return expired;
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
                CreateUsers = _config.Enterprise && _config.OidcIssuer.Length == 0,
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
                Account = entry.Value.Auth.Account,
                MaxBitrateMbps = entry.Value.Auth.MaxBitrate,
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
            await Stream.FlushAsync().ConfigureAwait(false);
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
