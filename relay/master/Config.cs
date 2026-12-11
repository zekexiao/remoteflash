using System.Net;
using System.Net.Sockets;
using System.Text;

namespace Remoteflash.Master;

public sealed class ConfigException(string message) : Exception(message)
{
}

public sealed class Config
{
    public const int DefaultPort = 47810;
    public const string DefaultStateFile = "remoteflash_master.state";
    public const string DefaultAdminAddr = "127.0.0.1:8081";
    public const int DefaultTicketTtl = 3600;

    public int Port { get; set; } = DefaultPort;
    public bool Enterprise { get; private set; }
    public string DeploymentId { get; private set; } = "";
    public string PublicAddr { get; private set; } = "";
    // What controllers and hosts are told to use: the HTTPS origin of the
    // customer API and the relay endpoint they register and look up against.
    // A reverse proxy and NAT mean the listen addresses are not reachable
    // names, so join links and /v1/meta hand out these instead.
    public string PublicOrigin { get; private set; } = "";
    public string PublicRelay { get; private set; } = "";
    public string Postgres { get; private set; } = "";
    public string ImportSqlite { get; private set; } = "";
    public string OidcIssuer { get; private set; } = "";
    public string OidcClient { get; private set; } = "";
    public string OidcRedirect { get; private set; } = "";
    public string OidcSecret { get; private set; } = "";
    public string OidcAdminOrigin { get; private set; } = "";
    public string ForwarderSecret { get; set; } = "";
    public RegionMap Regions { get; set; } = RegionMap.Empty;
    public string AccessKey { get; set; } = "";
    public string TokenSecret { get; set; } = "";
    public byte[] AccountPublicKey { get; set; } = [];
    public string StateFile { get; set; } = DefaultStateFile;
    public string DbPath { get; set; } = "";
    public string AdminAddr { get; set; } = DefaultAdminAddr;
    public string AdminKey { get; set; } = "";
    public string AccountDir { get; set; } = "";
    public int TicketTtl { get; set; } = DefaultTicketTtl;
    public string ForgetId { get; set; } = "";
    public string LogLevel { get; set; } = "info";
    public string LogFormat { get; set; } = "text";

    /// <summary>The SQLite path; --db overrides --state-file.</summary>
    public string DatabasePath => DbPath.Length > 0 ? DbPath : StateFile;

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

        foreach (var (name, value) in values)
        {
            switch (name)
            {
                case "mode":
                    config.Enterprise = value switch
                    {
                        "legacy" => false,
                        "enterprise" => true,
                        _ => throw new ConfigException("--mode must be legacy or enterprise"),
                    };
                    break;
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
                case "import-sqlite":
                    config.ImportSqlite = value;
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
                case "regions":
                    config.Regions = RegionMap.Parse(value);
                    break;
                case "access-key":
                    config.AccessKey = value;
                    break;
                case "token-secret":
                    config.TokenSecret = value;
                    break;
                case "account-pubkey":
                    config.AccountPublicKey = DecodePublicKey(value);
                    break;
                case "account-pubkey-file":
                {
                    string text;
                    try
                    {
                        text = File.ReadAllText(value, Encoding.UTF8).Trim();
                    }
                    catch (Exception error)
                    {
                        throw new ConfigException($"cannot read account public key: {error.Message}");
                    }
                    config.AccountPublicKey = DecodePublicKey(text);
                    break;
                }
                case "state-file":
                    config.StateFile = value;
                    break;
                case "db":
                    config.DbPath = value;
                    break;
                case "admin-addr":
                    config.AdminAddr = value;
                    break;
                case "admin-key":
                    config.AdminKey = value;
                    break;
                case "account-dir":
                    config.AccountDir = value;
                    break;
                case "ticket-ttl":
                    if (!int.TryParse(value, out int ttl) || ttl <= 0)
                    {
                        throw new ConfigException("--ticket-ttl must be positive");
                    }
                    config.TicketTtl = ttl;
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

        if (config.Enterprise)
        {
            if (values.ContainsKey("import-sqlite") &&
                (string.IsNullOrWhiteSpace(config.ImportSqlite) || config.ForgetId.Length != 0))
            {
                throw new ConfigException("--import-sqlite requires a source path and cannot be combined with --forget-id");
            }
            config.Postgres = Environment.GetEnvironmentVariable("REMOTEFLASH_POSTGRES") ?? "";
            config.OidcSecret = Environment.GetEnvironmentVariable("REMOTEFLASH_OIDC_SECRET") ?? "";
            if (values.Keys.Any(k => k.StartsWith("oidc-", StringComparison.Ordinal)) &&
                (string.IsNullOrWhiteSpace(config.OidcClient) || !OidcLogin.SafeUri(config.OidcIssuer) ||
                 !OidcLogin.SafeUri(config.OidcRedirect) ||
                 new Uri(config.OidcRedirect).AbsolutePath != "/v1/oidc/callback" ||
                 !OidcLogin.SafeUri(config.OidcAdminOrigin) || new Uri(config.OidcAdminOrigin).AbsolutePath != "/"))
                throw new ConfigException("OIDC requires --oidc-issuer, --oidc-client, --oidc-redirect and --oidc-admin-origin");
            if (string.IsNullOrWhiteSpace(config.AccountDir) || string.IsNullOrWhiteSpace(config.Postgres) ||
                string.IsNullOrWhiteSpace(config.ForwarderSecret) || string.IsNullOrWhiteSpace(config.AdminKey))
            {
                throw new ConfigException("enterprise mode requires --account-dir, REMOTEFLASH_POSTGRES, " +
                                          "--forwarder-secret and --admin-key");
            }
            if (config.AccessKey.Length != 0 || config.AccountPublicKey.Length != 0 ||
                values.ContainsKey("db") || values.ContainsKey("state-file"))
            {
                throw new ConfigException("enterprise mode does not accept access keys, external account keys or SQLite");
            }
            if (config.DeploymentId.Length is < 1 or > 128 ||
                !config.DeploymentId.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '.'))
            {
                throw new ConfigException("enterprise mode requires a stable --deployment-id");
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
                throw new ConfigException("enterprise mode requires separate --public-addr and --admin-addr ports");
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
        }
        else if (config.PublicAddr.Length != 0 || config.DeploymentId.Length != 0 || config.PublicOrigin.Length != 0 ||
                 config.PublicRelay.Length != 0 ||
                 values.ContainsKey("import-sqlite") || values.Keys.Any(k => k.StartsWith("oidc-", StringComparison.Ordinal)))
        {
            throw new ConfigException(
                "--public-addr, --public-origin, --public-relay, --deployment-id and --import-sqlite require enterprise mode");
        }
        if (config.TokenSecret.Length == 0)
        {
            config.TokenSecret = config.ForwarderSecret;
        }
        if (config.AdminAddr.Length > 0 && config.AdminKey.Length == 0 &&
            !IsLoopbackAdminAddress(config.AdminAddr))
        {
            throw new ConfigException("--admin-key is required when --admin-addr is not loopback");
        }
        if (config.AccountDir.Length > 0)
        {
            if (config.AdminAddr.Length == 0)
            {
                throw new ConfigException("--account-dir requires --admin-addr for the account HTTP endpoints");
            }
            if (config.DatabasePath.Length == 0)
            {
                throw new ConfigException("--account-dir requires a database path (--db or --state-file)");
            }
        }
        return config;
    }

    private static byte[] DecodePublicKey(string value)
    {
        try
        {
            byte[] raw = Convert.FromBase64String(value.Trim());
            if (raw.Length != Wire.IdentityKeySize)
            {
                throw new FormatException("wrong length");
            }
            return raw;
        }
        catch (FormatException)
        {
            throw new ConfigException("--account-pubkey must be a base64 ed25519 public key");
        }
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

          --mode <legacy|enterprise> select deployment mode (default legacy)
          --deployment-id <id>       stable enterprise deployment identity
          --public-addr <host:port> enterprise customer API listener, behind HTTPS
          --public-origin <uri>     https origin controllers call (join links and /v1/meta)
          --public-relay <host:port> relay endpoint hosts and controllers use
                                    (defaults to the --public-origin host and --port)
          --import-sqlite <path>    migrate an offline legacy snapshot to an empty enterprise database and exit
          --oidc-issuer <uri>       trusted OpenID Connect issuer
          --oidc-client <id>        OpenID Connect client ID
          --oidc-redirect <uri>     registered public /v1/oidc/callback URI
          --oidc-admin-origin <uri> HTTPS origin serving the private browser console
                                    enterprise DB connection: REMOTEFLASH_POSTGRES
          --port <n>                  UDP and TCP listen port (default 47810)
          --forwarder-secret <s>      shared secret for forwarder Hello authentication
          --regions <name=cidr,...>   map host/client addresses to regions so lookups
                                      prefer forwarders started with a matching --region
          --access-key <s>            deployment access key for Register/LookupId
          --token-secret <s>          HMAC secret for relay pairing tokens
                                      (defaults to --forwarder-secret)
          --account-pubkey <b64>      ed25519 public key of the account control plane
          --account-pubkey-file <f>   file containing the base64 account public key
          --state-file <path>         SQLite database path (empty disables persistence)
          --db <path>                 SQLite database path (overrides --state-file)
          --admin-addr <host:port>    admin console and account API listen address
                                      (default 127.0.0.1:8081; empty disables)
          --admin-key <s>             admin bearer key (required for non-loopback)
          --account-dir <dir>         enable the built-in account control plane
          --ticket-ttl <seconds>      session ticket lifetime (default 3600)
          --forget-id <id>            remove a device id binding and exit
          --log-level <level>         debug, info, warn or error (default info)
          --log-format <format>       text or json (default text)
          -h, --help                  show this help
        """;
}
