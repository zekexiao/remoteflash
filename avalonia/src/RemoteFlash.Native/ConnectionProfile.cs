namespace RemoteFlash.Native;

// First-contact direct connection: the user must compare this fingerprint with
// the one shown on the host before any encrypted traffic starts.
public sealed record HostKeyPrompt(string Target, string Fingerprint);

// The values match the native RF_DEPLOYMENT_* constants. The legacy mode is
// gone, so 0 is not a valid deployment: a profile that still carries one is
// migrated to DirectIp before it reaches the native layer.
public enum ServerMode
{
    DirectIp = 1,
    Forward = 2,
    Enterprise = 3,
}

public sealed class ConnectionProfile
{
    public string Host { get; init; } = "";
    public int Port { get; init; } = 47800;
    // Device-id mode: the master resolves this id. Host is then unused.
    public string DeviceId { get; init; } = "";
    public string Password { get; init; } = "";
    public string Relay { get; init; } = "";
    public string RelayKey { get; init; } = "";
    public ServerMode ServerMode { get; init; } = ServerMode.DirectIp;
    public string DeploymentId { get; init; } = "";
    public bool ForceRelay { get; init; }
    public bool RelayTcpOnly { get; init; }
    public Uri? RelayProxy { get; init; }
    public Func<string, Uri?>? ResolveRelayProxy { get; init; }
    // kCodecCap* bitmask advertised to the host (0 = platform default).
    // Include kCodecCapH264Chroma444/kCodecCapHevcChroma444 for the codecs
    // whose 4:4:4 profile the platform decoder supports, and
    // kCodecCapAv1/kCodecCapVp9 (bits 5/6) for explicit 8-bit 4:2:0 support.
    public int CodecCaps { get; init; }
    public byte[]? AccountTicket { get; init; }
}
