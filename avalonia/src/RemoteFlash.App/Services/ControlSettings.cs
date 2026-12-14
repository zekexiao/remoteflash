using System.Text.Json;
using System.Text.Json.Serialization;
using RemoteFlash.Native;

namespace RemoteFlash.App.Services;

public sealed class ManagedDevice
{
    // A saved device is either reached by 9-digit device ID (cross-network, via
    // the relay) or by a LAN address (Host+Port, no master involved). Exactly
    // one of the two shapes is filled in.
    public string Id { get; set; } = "";
    public string DeploymentScope { get; set; } = "";
    public string Name { get; set; } = "";
    public string Group { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 47800;

    // Matches the password-cache key and RecentConnection.Target: the device ID,
    // or "host:port" for a direct connection.
    [JsonIgnore]
    public string Key => Id.Length > 0 ? Id : $"{Host}:{Port}";
}

public sealed class RecentConnection
{
    public string Target { get; set; } = "";
    public string DeploymentScope { get; set; } = "";
    public string Host { get; set; } = "";
    public int Port { get; set; } = 47800;
    public string DeviceId { get; set; } = "";
    public DateTime LastSeen { get; set; } = DateTime.Now;
}

[method: JsonConstructor]
public readonly record struct SessionOptions(
    int Quality, int CustomBitrateMbps, int CustomFps, int CustomCodec, int CustomChroma, bool ShowHud, bool ShowRemoteCursor,
    bool SyncClipboard = true, bool ActualSize = false);

// Control-center state persisted next to known_hosts. Passwords are never
// written here: the access password is entered per connection, and the
// permanent host password belongs to the host/service credential store.
public sealed class ControlSettings : IJsonOnDeserialized
{
    public int HostPort { get; set; } = 47800;
    public int Fps { get; set; } = 144;
    public int BitrateMbps { get; set; } = 30;
    public string Codec { get; set; } = "hevc";
    public string Chroma { get; set; } = "420";
    public int Monitor { get; set; }
    public bool Adaptive { get; set; } = true;
    // Discovery/relay address of the master ("host[:port]", relay port defaults
    // to 47810). Device-ID connections and the account control plane both live
    // on that host, so the control center stores this one address and derives
    // the account URL from it (AccountServer in MainViewModel).
    public string RelayAddress { get; set; } = "";
    public ServerProfile? ServerProfile { get; set; }
    public ServerMode LastServerMode { get; set; } = ServerMode.Forward;
    public Dictionary<string, string> ServerKeyBlobs { get; set; } = [];
    public string AccountDeploymentId { get; set; } = "";
    public string HostEnrollmentDeploymentId { get; set; } = "";
    // Registration link state. The server decides whether this computer may
    // control others; the value is refreshed with the device's own credentials,
    // so it stays authoritative while nobody is signed in. Devices enrolled
    // before join links existed default to allowed.
    public bool ServerAllowControl { get; set; } = true;
    public string JoinOrganization { get; set; } = "";
    public bool ForceRelay { get; set; }
    public int TempPasswordMode { get; set; }

    public string ConnectHost { get; set; } = "127.0.0.1";
    public string ConnectPort { get; set; } = "47800";
    public string ConnectDeviceId { get; set; } = "";
    public bool ConnectByDeviceId { get; set; }
    public bool ConnectForceRelay { get; set; }
    public bool PreventSleep { get; set; }
    public bool DefaultWatch { get; set; }
    public int DefaultQuality { get; set; } = 1;
    public int CustomBitrateMbps { get; set; } = 12;
    public int CustomFps { get; set; } = 60;
    public int CustomCodec { get; set; } = -1;
    public int CustomChroma { get; set; } = -1;
    public bool ShowSessionHud { get; set; } = true;
    public bool ShowRemoteCursor { get; set; }
    public bool SyncClipboard { get; set; } = true;
    public Dictionary<string, SessionOptions> HostSessionOptions { get; set; } = [];
    public bool RememberPasswords { get; set; } = true;
    public bool AutomaticUpdateChecks { get; set; } = true;
    public string ProxyAddress { get; set; } = "";
    public bool UseAppProxy { get; set; }
    public bool UseUpdateProxy { get; set; } = true;

    internal string? DraftProxyAddress { get; set; }
    internal HttpProxyOptions AppProxy => ProxyOptions(UseAppProxy);
    internal HttpProxyOptions UpdateProxy => ProxyOptions(UseUpdateProxy);

    private HttpProxyOptions ProxyOptions(bool useProxy) =>
        useProxy ? new(true, DraftProxyAddress ?? ProxyAddress ?? "") : new(false, "");

    // 0 follows the system appearance, 1 pins light, 2 pins dark.
    public int Appearance { get; set; }
    public AppLanguage Language { get; set; }

    // Optional account control plane. The token is stored as a keystore blob,
    // never as plaintext.
    public string AccountEmail { get; set; } = "";
    public string AccountPlan { get; set; } = "";
    public string AccountTokenBlob { get; set; } = "";
    // Which master issued AccountTokenBlob. A token is server-scoped, so a
    // different relay address must start with a fresh login.
    public string AccountServerAddress { get; set; } = "";

    // Label used when enrolling this computer. The enrollment itself
    // (account.cert/account.id/account.refresh) belongs to the host state
    // directory, not to control.json.
    public string AccountHostName { get; set; } = "";

    // Encrypted access passwords keyed by connection target ("123456789" for
    // a device ID, "host:port" for an address). Empty entries are removed.
    public Dictionary<string, string> PasswordBlobs { get; set; } = [];

    // The relay access key is a deployment secret; keep it encrypted too.
    // It is stored per server scope in ServerKeyBlobs.
    public List<ManagedDevice> Devices { get; set; } = [];
    public List<string> DeviceGroups { get; set; } = [];
    public List<string> CollapsedDeviceGroups { get; set; } = [];
    public bool DeviceCards { get; set; } = true;
    public List<RecentConnection> Recents { get; set; } = [];

    [JsonIgnore]
    public static string FilePath => Path.Combine(SessionController.StateDirectory, "control.json");

    public static ControlSettings Load() => Load(null);

    internal static ControlSettings Load(string? path)
    {
        try
        {
            path ??= FilePath;
            if (File.Exists(path))
                return JsonSerializer.Deserialize(File.ReadAllText(path), ControlSettingsJsonContext.Default.ControlSettings)
                    ?? new ControlSettings();
        }
        catch (IOException)
        {
        }
        catch (JsonException)
        {
        }
        return new ControlSettings();
    }

    void IJsonOnDeserialized.OnDeserialized()
    {
        ServerKeyBlobs ??= [];
        PasswordBlobs ??= [];
        HostSessionOptions ??= [];
        Devices ??= [];
        DeviceGroups ??= [];
        CollapsedDeviceGroups ??= [];
        Recents ??= [];
        // A profile saved before the legacy deployment was removed still names
        // a mode that does not exist any more. It becomes a direct connection
        // instead of being handed to the native layer, which rejects it.
        if (ServerProfile is { } profile)
            ServerProfile = profile with { Mode = profile.Mode.Normalize() };
    }

    internal ServerProfile EffectiveServer => ServerProfile ??
        new(RelayAddress.Length == 0 ? ServerMode.DirectIp : ServerMode.Forward, RelayAddress);

    internal SessionOptions GetSessionOptions(ConnectionTarget target) =>
        HostSessionOptions.TryGetValue(target.Key.ToLowerInvariant(), out var options) ? options
            : new(DefaultQuality, CustomBitrateMbps, CustomFps, CustomCodec, CustomChroma, ShowSessionHud, ShowRemoteCursor,
                SyncClipboard);

    internal bool RememberSessionOptions(ConnectionTarget target, SessionOptions options)
    {
        var key = target.Key.ToLowerInvariant();
        if (HostSessionOptions.TryGetValue(key, out var existing) && existing == options)
            return false;
        HostSessionOptions[key] = options;
        return true;
    }

    // "https://relay.example.com" and "relay.example.com:47810" both mean the
    // master at relay.example.com; the port is the relay port (47810 by
    // default). The account URL is derived from the host, not stored.
    public static string NormalizeRelayAddress(string value)
    {
        var text = value.Trim();
        if (text.Length == 0)
            return "";
        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            uri.Host.Length > 0)
        {
            var host = uri.Host.Contains(':') ? $"[{uri.Host}]" : uri.Host;
            return uri.IsDefaultPort ? host : $"{host}:{uri.Port}";
        }
        return text;
    }

    public void Save() => Save(null);

    internal void Save(string? path) => TrySave(path);

    internal bool TrySave(string? path = null)
    {
        try
        {
            path ??= FilePath;
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(this, ControlSettingsJsonContext.Default.ControlSettings));
            File.Move(temp, path, overwrite: true);
            return true;
        }
        catch (IOException)
        {
            return false;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }

    public void AddRecent(RecentConnection recent)
    {
        var existing = Recents.FirstOrDefault(r => string.Equals(r.Target, recent.Target, StringComparison.Ordinal));
        if (existing is not null)
            Recents.Remove(existing);
        Recents.Insert(0, recent);
        while (Recents.Count > 20)
            Recents.RemoveAt(Recents.Count - 1);
        Save();
    }
}

[JsonSourceGenerationOptions(
    WriteIndented = true,
    PropertyNameCaseInsensitive = true,
    DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull)]
[JsonSerializable(typeof(ControlSettings))]
internal sealed partial class ControlSettingsJsonContext : JsonSerializerContext;
