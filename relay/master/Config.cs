using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Remoteflash.Master;

public sealed class ConfigException(string message) : Exception(message)
{
}

/// <summary>
/// Startup configuration of the enterprise master. The legacy mode (SQLite
/// state, open or access-key relay, self-service signup, enrollment codes and
/// device sharing) no longer exists: every deployment is an organization with
/// PostgreSQL, join links and session grants.
/// </summary>
public sealed class Config
{
    public const int DefaultPort = 47810;
    public const string DefaultAdminAddr = "127.0.0.1:8081";

    public int Port { get; set; } = DefaultPort;
    public string DeploymentId { get; private set; } = "";
    public string PublicAddr { get; private set; } = "";
    /// <summary>
    /// Reverse proxies whose X-Forwarded-For header may name the real client.
    /// Empty (the default) ignores the header, so a client cannot forge its
    /// own source address for throttling and for the loopback admin check.
    /// </summary>
    public IReadOnlyList<IPNetwork> TrustedProxies { get; private set; } = [];
    // What controllers and hosts are told to use: the HTTPS origin of the
    // customer API and the relay endpoint they register and look up against.
    // A reverse proxy and NAT mean the listen addresses are not reachable
    // names, so join links and /v1/meta hand out these instead.
    public string PublicOrigin { get; private set; } = "";
    public string PublicRelay { get; private set; } = "";
    public string Postgres { get; private set; } = "";
    public string Sqlite { get; private set; } = "";
    public string OidcIssuer { get; private set; } = "";
    public string OidcClient { get; private set; } = "";
    public string OidcRedirect { get; private set; } = "";
    public string OidcSecret { get; private set; } = "";
    public string OidcAdminOrigin { get; private set; } = "";
    public string ForwarderSecret { get; set; } = "";
    public string ForwarderSecretFile { get; private set; } = "";
    public RegionMap Regions { get; set; } = RegionMap.Empty;
    public string TokenSecret { get; set; } = "";
    public string TokenSecretFile { get; private set; } = "";
    /// <summary>
    /// Ed25519 public key of this deployment's account control plane. It is not
    /// a flag: the key lives in --account-dir and Program fills this in.
    /// </summary>
    public byte[] AccountPublicKey { get; set; } = [];
    public string AdminAddr { get; set; } = DefaultAdminAddr;
    public string AdminKey { get; set; } = "";
    public string AdminKeyFile { get; private set; } = "";
    /// <summary>Wait for the deployment lock and take over when the current master exits.</summary>
    public bool Standby { get; private set; }
    public string AccountDir { get; set; } = "";
    public string ForgetId { get; set; } = "";
    public string LogLevel { get; set; } = "info";
    public string LogFormat { get; set; } = "text";

    public static Config Parse(string[] args)
    {
        var config = new Config();
        var values = new Dictionary<string, string>(StringComparer.Ordinal);
        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (arg is "-h" or "--help" or "-help" or "/?")
            {
                throw new HelpRequested();
            }
            if (arg == "--standby")
            {
                config.Standby = true;
                continue;
            }
            if (!arg.StartsWith('-') || arg.Length < 2)
            {
                throw new ConfigException($"unexpected argument \"{arg}\"");
            }
            string name = arg.TrimStart('-');
            string? value = null;
            int equals = name.IndexOf('=');
            if (equals >= 0)
            {
                value = name[(equals + 1)..];
                name = name[..equals];
            }
            else if (i + 1 < args.Length)
            {
                value = args[++i];
            }
            if (name.Length == 0 || value is null)
            {
                throw new ConfigException($"flag --{name} needs a value");
            }
            values[name] = value;
        }

        // Compose leaves optional variables empty. Apply the same all-or-nothing
        // validation as command-line configuration, with explicit flags winning.
        foreach (var option in new[] { "issuer", "client", "redirect", "admin-origin" })
        {
            string variable = "REMOTEFLASH_OIDC_" + option.Replace('-', '_').ToUpperInvariant();
            if (Environment.GetEnvironmentVariable(variable) is { Length: > 0 } configured)
                values.TryAdd("oidc-" + option, configured);
        }

        foreach (var (name, value) in values)
        {
            switch (name)
            {
                case "deployment-id":
                    config.DeploymentId = value;
                    break;
                case "public-addr":
                    config.PublicAddr = value;
                    break;
                case "public-origin":
                    config.PublicOrigin = value.Trim().TrimEnd('/');
                    break;
                case "public-relay":
                    config.PublicRelay = value.Trim();
                    break;
                case "oidc-issuer":
                    config.OidcIssuer = value;
                    break;
                case "oidc-client":
                    config.OidcClient = value;
                    break;
                case "oidc-redirect":
                    config.OidcRedirect = value;
                    break;
                case "oidc-admin-origin":
                    config.OidcAdminOrigin = value.TrimEnd('/');
                    break;
                case "port":
                    if (!int.TryParse(value, out int port) || port is <= 0 or > 65535)
                    {
                        throw new ConfigException($"invalid port {value}");
                    }
                    config.Port = port;
                    break;
                case "forwarder-secret":
                    config.ForwarderSecret = value;
                    break;
                case "forwarder-secret-file":
                    config.ForwarderSecretFile = value;
                    break;
                case "trusted-proxy":
                    config.TrustedProxies = ParseNetworks(value);
                    break;
                case "regions":
                    config.Regions = RegionMap.Parse(value);
                    break;
                case "token-secret":
                    config.TokenSecret = value;
                    break;
                case "token-secret-file":
                    config.TokenSecretFile = value;
                    break;
                case "admin-addr":
                    config.AdminAddr = value;
                    break;
                case "admin-key":
                    config.AdminKey = value;
                    break;
                case "admin-key-file":
                    config.AdminKeyFile = value;
                    break;
                case "account-dir":
                    config.AccountDir = value;
                    break;
                case "forget-id":
                    config.ForgetId = value;
                    break;
                case "log-level":
                    config.LogLevel = value;
                    break;
                case "log-format":
                    config.LogFormat = value;
                    break;
                default:
                    throw new ConfigException($"unknown flag --{name}");
            }
        }

        // Secrets may come from a file or the environment so they stay out of the
        // process command line, and out of `docker inspect` when compose passes
        // them as secrets. An explicit flag wins; combining a flag with its file
        // is an error instead of a silent precedence rule.
        config.ForwarderSecret = ResolveSecret(values, "forwarder-secret", config.ForwarderSecretFile,
            "REMOTEFLASH_FORWARDER_SECRET", config.ForwarderSecret);
        config.TokenSecret = ResolveSecret(values, "token-secret", config.TokenSecretFile,
            "REMOTEFLASH_TOKEN_SECRET", config.TokenSecret);
        config.AdminKey = ResolveSecret(values, "admin-key", config.AdminKeyFile,
            "REMOTEFLASH_ADMIN_KEY", config.AdminKey);

        config.Postgres = Environment.GetEnvironmentVariable("REMOTEFLASH_POSTGRES") ?? "";
        config.Sqlite = Environment.GetEnvironmentVariable("REMOTEFLASH_SQLITE") ?? "";
        config.OidcSecret = Environment.GetEnvironmentVariable("REMOTEFLASH_OIDC_SECRET") ?? "";
        if (values.Keys.Any(k => k.StartsWith("oidc-", StringComparison.Ordinal)) &&
            (string.IsNullOrWhiteSpace(config.OidcClient) || !OidcLogin.SafeUri(config.OidcIssuer) ||
             !OidcLogin.SafeUri(config.OidcRedirect) ||
             new Uri(config.OidcRedirect).AbsolutePath != "/v1/oidc/callback" ||
             !OidcLogin.SafeUri(config.OidcAdminOrigin) || new Uri(config.OidcAdminOrigin).AbsolutePath != "/"))
            throw new ConfigException("OIDC requires --oidc-issuer, --oidc-client, --oidc-redirect and --oidc-admin-origin");
        // Exactly one database: a deployment is either PostgreSQL or a SQLite
        // file, never both, so a stray variable cannot silently move the state
        // of a running deployment to another backend.
        if (config.Postgres.Length > 0 && config.Sqlite.Length > 0)
        {
            throw new ConfigException("REMOTEFLASH_POSTGRES and REMOTEFLASH_SQLITE cannot be combined");
        }
        if (string.IsNullOrWhiteSpace(config.AccountDir) ||
            (string.IsNullOrWhiteSpace(config.Postgres) && string.IsNullOrWhiteSpace(config.Sqlite)) ||
            string.IsNullOrWhiteSpace(config.ForwarderSecret) || string.IsNullOrWhiteSpace(config.AdminKey))
        {
            throw new ConfigException("the master requires --account-dir, REMOTEFLASH_POSTGRES or REMOTEFLASH_SQLITE, " +
                                      "--forwarder-secret and --admin-key");
        }
        if (config.DeploymentId.Length is < 1 or > 128 ||
            !config.DeploymentId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))
        {
            throw new ConfigException("the master requires a stable --deployment-id");
        }
        if (config.AdminAddr.Length == 0)
        {
            throw new ConfigException("the master requires --admin-addr for the private console");
        }
        try
        {
            (_, int publicPort) = SplitHostPort(config.PublicAddr);
            (_, int adminPort) = SplitHostPort(config.AdminAddr);
            if (publicPort == 0 || adminPort == 0 || publicPort == adminPort)
            {
                throw new FormatException();
            }
        }
        catch (FormatException)
        {
            throw new ConfigException(
                "--public-addr and --admin-addr must both be host:port and use different ports");
        }
        // Join links and /v1/meta advertise these two, so they are optional
        // at startup: an upgraded deployment keeps running and only fails
        // when an administrator asks for a join link.
        string originHost = "";
        if (config.PublicOrigin.Length > 0)
        {
            if (!TryParsePublicOrigin(config.PublicOrigin, out originHost))
            {
                throw new ConfigException(
                    "--public-origin must be an https URL without a path (http is allowed for loopback only)");
            }
        }
        if (config.PublicRelay.Length > 0)
        {
            try
            {
                (string host, int port) = SplitHostPort(config.PublicRelay);
                if (host.Length == 0 || port == 0 || host.Contains('/'))
                {
                    throw new FormatException();
                }
                config.PublicRelay = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
            }
            catch (FormatException)
            {
                throw new ConfigException("--public-relay must be a host:port endpoint");
            }
        }
        else if (originHost.Length > 0)
        {
            config.PublicRelay = originHost.Contains(':')
                ? $"[{originHost}]:{config.Port}"
                : $"{originHost}:{config.Port}";
        }
        if (config.TokenSecret.Length == 0)
        {
            config.TokenSecret = config.ForwarderSecret;
        }
        if (config.AdminKey.Length == 0 && !IsLoopbackAdminAddress(config.AdminAddr))
        {
            throw new ConfigException("--admin-key is required when --admin-addr is not loopback");
        }
        return config;
    }

    /// <summary>
    /// Resolves one secret: an explicit flag wins, then its file flag, then the
    /// environment variable. Passing both a flag and its file is rejected.
    /// </summary>
    private static string ResolveSecret(Dictionary<string, string> values, string flag, string file,
        string environment, string current)
    {
        bool explicitFlag = values.ContainsKey(flag);
        if (file.Length > 0)
        {
            if (explicitFlag)
            {
                throw new ConfigException($"--{flag} and --{flag}-file cannot be combined");
            }
            string text;
            try
            {
                text = File.ReadAllText(file, Encoding.UTF8).Trim();
            }
            catch (Exception error)
            {
                throw new ConfigException($"cannot read --{flag}-file: {error.Message}");
            }
            if (text.Length == 0)
            {
                throw new ConfigException($"--{flag}-file is empty");
            }
            return text;
        }
        if (explicitFlag)
        {
            return current;
        }
        string? fromEnvironment = Environment.GetEnvironmentVariable(environment);
        return string.IsNullOrEmpty(fromEnvironment) ? current : fromEnvironment;
    }

    private static IReadOnlyList<IPNetwork> ParseNetworks(string value)
    {
        var networks = new List<IPNetwork>();
        foreach (string part in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (!IPNetwork.TryParse(part, out IPNetwork network))
            {
                throw new ConfigException($"invalid --trusted-proxy network \"{part}\"");
            }
            networks.Add(network);
        }
        // An empty value keeps the header untrusted, so a compose file can pass
        // the flag through unconditionally.
        return networks;
    }

    public static bool IsLoopbackAdminAddress(string address)
    {
        string host;
        try
        {
            (host, _) = SplitHostPort(address);
        }
        catch (FormatException)
        {
            return false;
        }
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return IPAddress.TryParse(host, out IPAddress? ip) && IPAddress.IsLoopback(ip);
    }

    /// <summary>
    /// Accepts "https://host[:port]" as the origin controllers should call.
    /// Plain http is tolerated for loopback so a local test deployment can hand
    /// out working join links without a proxy.
    /// </summary>
    private static bool TryParsePublicOrigin(string value, out string host)
    {
        host = "";
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? origin) || origin.Host.Length == 0 ||
            origin.UserInfo.Length > 0 || origin.Query.Length > 0 || origin.Fragment.Length > 0 ||
            (origin.AbsolutePath.Length > 1))
        {
            return false;
        }
        if (origin.Scheme != Uri.UriSchemeHttps &&
            !(origin.Scheme == Uri.UriSchemeHttp && IPAddress.TryParse(origin.Host, out IPAddress? ip) &&
              IPAddress.IsLoopback(ip)))
        {
            return false;
        }
        host = origin.DnsSafeHost;
        return true;
    }

    /// <summary>Splits "host:port" and "[v6]:port". An empty host means wildcard.</summary>
    public static (string Host, int Port) SplitHostPort(string address)
    {
        string host;
        string portText;
        if (address.StartsWith('['))
        {
            int close = address.IndexOf(']');
            if (close < 0 || close + 1 >= address.Length || address[close + 1] != ':')
            {
                throw new FormatException("bad address");
            }
            host = address[1..close];
            portText = address[(close + 2)..];
        }
        else
        {
            int colon = address.LastIndexOf(':');
            if (colon < 0)
            {
                throw new FormatException("bad address");
            }
            host = address[..colon];
            portText = address[(colon + 1)..];
        }
        if (!int.TryParse(portText, out int port) || port is < 0 or > 65535)
        {
            throw new FormatException("bad port");
        }
        return (host, port);
    }

    /// <summary>Resolves the admin listen endpoint the same way Kestrel should bind it.</summary>
    public static IPEndPoint ResolveAdminEndpoint(string address)
    {
        (string host, int port) = SplitHostPort(address);
        if (host.Length == 0 || host == "*")
        {
            return new IPEndPoint(IPAddress.Any, port);
        }
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            return new IPEndPoint(IPAddress.Loopback, port);
        }
        if (host.Equals("0.0.0.0", StringComparison.Ordinal))
        {
            return new IPEndPoint(IPAddress.Any, port);
        }
        if (IPAddress.TryParse(host, out IPAddress? ip))
        {
            return new IPEndPoint(ip, port);
        }
        IPAddress[] addresses = Dns.GetHostAddresses(host);
        IPAddress? chosen = addresses.FirstOrDefault(a => a.AddressFamily == AddressFamily.InterNetwork)
            ?? addresses.FirstOrDefault();
        return new IPEndPoint(chosen ?? IPAddress.Loopback, port);
    }
}

public sealed class HelpRequested : Exception
{
}

public static class Usage
{
    public const string Text = """
        remoteflash_master (.NET)

        Usage: remoteflash_master [flags]

          --deployment-id <id>       stable deployment identity
          --public-addr <host:port>  customer API listener, behind HTTPS
          --public-origin <uri>      https origin controllers call (join links and /v1/meta)
          --public-relay <host:port> relay endpoint hosts and controllers use
                                     (defaults to the --public-origin host and --port)
          --account-dir <dir>        account control plane signing key directory
          --oidc-issuer <uri>        trusted OpenID Connect issuer
          --oidc-client <id>         OpenID Connect client ID
          --oidc-redirect <uri>      registered public /v1/oidc/callback URI
          --oidc-admin-origin <uri>  HTTPS origin serving the private browser console
                                     OIDC flags override REMOTEFLASH_OIDC_ISSUER,
                                     REMOTEFLASH_OIDC_CLIENT, REMOTEFLASH_OIDC_REDIRECT
                                     and REMOTEFLASH_OIDC_ADMIN_ORIGIN respectively
                                     optional client secret in REMOTEFLASH_OIDC_SECRET
                                     database: REMOTEFLASH_POSTGRES (Npgsql connection string)
                                     or REMOTEFLASH_SQLITE (database file); exactly one
          --port <n>                 UDP and TCP listen port (default 47810)
          --forwarder-secret <s>     shared secret for forwarder Hello authentication
          --forwarder-secret-file <f> read the shared secret from a file
          --regions <name=cidr,...>  map host/client addresses to regions so lookups
                                     prefer forwarders started with a matching --region
          --trusted-proxy <cidr,...> reverse proxies whose X-Forwarded-For header names
                                     the real client for throttling and audit
                                     (default: ignore the header)
          --token-secret <s>         HMAC secret for relay pairing tokens
                                     (defaults to --forwarder-secret)
          --token-secret-file <f>    read the relay token secret from a file
          --admin-addr <host:port>   admin console and account API listen address
                                     (default 127.0.0.1:8081)
          --admin-key <s>            admin bearer key (required for non-loopback)
          --admin-key-file <f>       read the admin bearer key from a file
          --standby                  wait for the deployment lock and take over
                                     when the active master exits (PostgreSQL or SQLite)
          --forget-id <id>           remove a device id binding and exit
          --log-level <level>        debug, info, warn or error (default info)
          --log-format <format>      text or json (default text)
          -h, --help                 show this help

        Secrets keep out of the process command line: use the --*-file flags (or the
        REMOTEFLASH_FORWARDER_SECRET, REMOTEFLASH_TOKEN_SECRET and REMOTEFLASH_ADMIN_KEY
        environment variables) instead of the value flags. A value flag that is present
        always wins, even when it is empty.
        """;
}
