using System.Globalization;
using System.Net;
using RemoteFlash.Native;

namespace RemoteFlash.App.Services;

// A deployment can hand out one pasteable string that carries the relay
// endpoint and its access key. Two forms are accepted:
//
//   relay.example.com:47811#access-key
//   remoteflash://forward?host=relay.example.com&port=47811&key=access-key
//
// The compact form is the canonical output because it is short enough for a
// chat message; the URI form mirrors remoteflash://connect links and keeps the
// key separate from the endpoint when it contains punctuation.
public sealed record RelayLink(string Address, string Key, ServerMode Mode = ServerMode.Forward);

public static class RelayLinkFormat
{
    public const string UriPrefix = "remoteflash://master?";
    public const string ForwardPrefix = "remoteflash://forward?";
    public const string EnterprisePrefix = "remoteflash://enterprise?";
    public const int DefaultPort = 47810;

    public static string Format(string address, string key)
    {
        key = (key ?? "").Trim();
        if (key.Any(char.IsWhiteSpace))
            return "";
        if (!TryParseAddress((address ?? "").Trim(), DefaultPort, out var host, out var port))
            return "";

        var endpoint = host.Contains(':') ? $"[{host}]:{port}" : $"{host}:{port}";
        return key.Length == 0 ? endpoint : $"{endpoint}#{key}";
    }

    public static string Format(ServerProfile profile)
    {
        if (!TryParseAddress(profile.Endpoint, DefaultPort, out var host, out var port))
            return "";
        return profile.Mode switch
        {
            ServerMode.Forward => $"{ForwardPrefix}host={Uri.EscapeDataString(host)}&port={port}",
            // An enterprise server is joined with a registration link, which
            // carries the whole configuration; there is no relay string to
            // copy, and a direct connection has no server to name.
            _ => "",
        };
    }

    internal static string NormalizeEndpoint(string address, ServerMode mode)
    {
        if (!TryParseAddress(address.Trim(), mode == ServerMode.Forward ? 47811 : DefaultPort, out var host, out var port) ||
            !ValidHost(host))
            return "";
        if (IPAddress.TryParse(host, out var ip))
            return ip.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork
                ? $"{ip}:{port}"
                : mode == ServerMode.Forward ? "" : $"[{ip}]:{port}";
        try
        {
            var canonical = new IdnMapping().GetAscii(host.TrimEnd('.')).ToLowerInvariant();
            return Uri.CheckHostName(canonical) == UriHostNameType.Dns ? $"{canonical}:{port}" : "";
        }
        catch (ArgumentException)
        {
            return "";
        }
    }

    public static bool TryParse(string text, out RelayLink link, out string error)
    {
        link = new RelayLink("", "");
        error = "";

        var value = (text ?? "").Trim();
        if (value.Length == 0)
        {
            error = Strings.TheRelayConnectionStringIsEmpty;
            return false;
        }

        string? host = null;
        string? key = null;
        int? port = null;
        if (value.StartsWith(EnterprisePrefix, StringComparison.OrdinalIgnoreCase))
        {
            // Enterprise servers are joined with a registration link that the
            // server hands out; typing a relay address is no longer a way in.
            error = Strings.EnterpriseRequiresRegistrationLink;
            return false;
        }
        if (value.StartsWith(UriPrefix, StringComparison.OrdinalIgnoreCase))
        {
            // The master no longer serves an open or access-key relay, so its
            // old connection string is no longer a way in either.
            error = Strings.EnterpriseRequiresRegistrationLink;
            return false;
        }
        // The relay service is the only surviving relay: an untyped host or a
        // forward URI both describe it.
        var mode = ServerMode.Forward;
        var prefix = ForwardPrefix;
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            foreach (var part in value[prefix.Length..].Split('&', StringSplitOptions.RemoveEmptyEntries))
            {
                var pair = part.Split('=', 2);
                if (pair.Length != 2)
                {
                    error = Strings.MissingRelayParameterValue;
                    return false;
                }

                var name = pair[0].Trim();
                var parameter = Unescape(pair[1]);
                if (name.Equals("host", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("address", StringComparison.OrdinalIgnoreCase) ||
                    name.Equals("relay", StringComparison.OrdinalIgnoreCase))
                {
                    host = parameter;
                }
                else if (name.Equals("port", StringComparison.OrdinalIgnoreCase))
                {
                    if (!TryPort(parameter.Trim(), out var parsed))
                    {
                        error = Strings.InvalidRelayConnectionPort;
                        return false;
                    }
                    port = parsed;
                }
                else if (name.Equals("key", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("hash", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("access_key", StringComparison.OrdinalIgnoreCase) ||
                         name.Equals("relay_key", StringComparison.OrdinalIgnoreCase))
                {
                    key = parameter;
                }
                else
                {
                    error = Strings.Format(Strings.UnknownRelayParameter, name);
                    return false;
                }
            }
        }
        else
        {
            var hash = value.IndexOf('#');
            if (hash >= 0)
            {
                key = Unescape(value[(hash + 1)..].Trim());
                value = value[..hash].Trim();
            }
            host = value;
        }

        if (string.IsNullOrWhiteSpace(host))
        {
            error = Strings.MissingRelayServer;
            return false;
        }

        string parsedHost;
        int parsedPort;
        if (port is { } explicitPort)
        {
            parsedHost = host.Trim();
            parsedPort = explicitPort;
            if (parsedHost.StartsWith('[') && parsedHost.EndsWith(']') && parsedHost.Length > 2)
                parsedHost = parsedHost[1..^1];
        }
        else if (!TryParseAddress(host, mode == ServerMode.Forward ? 47811 : DefaultPort, out parsedHost, out parsedPort))
        {
            error = Strings.InvalidRelayConnectionServer;
            return false;
        }

        if (!ValidHost(parsedHost))
        {
            error = Strings.InvalidRelayConnectionServer;
            return false;
        }

        key ??= "";
        if (key.Any(char.IsWhiteSpace))
        {
            error = Strings.InvalidRelayConnectionAccessKey;
            return false;
        }

        var address = parsedHost.Contains(':')
            ? $"[{parsedHost}]:{parsedPort}"
            : $"{parsedHost}:{parsedPort}";
        if (NormalizeEndpoint(address, mode).Length == 0)
        {
            error = Strings.InvalidRelayConnectionServer;
            return false;
        }
        link = new RelayLink(address, key, mode);
        return true;
    }

    // Accepts "host", "host:port", "[v6]", "[v6]:port" and http(s) URLs. The
    // caller chooses the port that an explicit scheme or missing port implies.
    private static bool TryParseAddress(string text, int defaultPort, out string host, out int port)
    {
        host = "";
        port = defaultPort;
        if (text.Length == 0)
            return false;

        if (Uri.TryCreate(text, UriKind.Absolute, out var uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps) &&
            uri.Host.Length > 0 &&
            string.IsNullOrEmpty(uri.UserInfo) &&
            string.IsNullOrEmpty(uri.Query) &&
            string.IsNullOrEmpty(uri.Fragment))
        {
            host = uri.DnsSafeHost;
            port = uri.IsDefaultPort ? defaultPort : uri.Port;
            return true;
        }

        if (text.StartsWith('['))
        {
            var end = text.IndexOf(']');
            if (end <= 1)
                return false;
            host = text[1..end];
            var rest = text[(end + 1)..];
            if (rest.Length == 0)
                return true;
            if (rest[0] != ':')
                return false;
            return TryPort(rest[1..], out port);
        }

        var colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon)
        {
            host = text[..colon];
            return TryPort(text[(colon + 1)..], out port);
        }

        host = text;
        return true;
    }

    private static bool TryPort(string text, out int port) =>
        int.TryParse(text, NumberStyles.None, CultureInfo.InvariantCulture, out port) &&
        port is > 0 and <= 65535;

    private static bool ValidHost(string host)
    {
        if (host.Length == 0 ||
            host.Any(char.IsWhiteSpace) ||
            host.IndexOfAny(['/', '#', '?']) >= 0)
            return false;
        // Unbracketed IPv6 literals also contain ':', so only accept one when
        // it parses as an address. This rejects accidental "ip:port:key" input
        // instead of turning it into a bogus bracketed host.
        return !host.Contains(':') || IPAddress.TryParse(host, out _);
    }

    private static string Unescape(string value)
    {
        try
        {
            return Uri.UnescapeDataString(value);
        }
        catch (UriFormatException)
        {
            return value;
        }
    }
}
