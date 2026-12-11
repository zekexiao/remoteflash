using System.Globalization;
using RemoteFlash.Native;

namespace RemoteFlash.App.Services;

internal sealed record ShareLink(ServerMode Mode, string Host, int Port, string DeviceId, string Relay,
    string AccountOrigin = "")
{
    private const string Prefix = "remoteflash://connect?";

    internal string Format()
    {
        var mode = Mode switch
        {
            ServerMode.DirectIp => "direct-ip",
            ServerMode.Forward => "forward",
            ServerMode.Enterprise => "enterprise",
            _ => "legacy",
        };
        var query = new List<string> { "mode=" + mode, "port=" + Port.ToString(CultureInfo.InvariantCulture) };
        if (Host.Length > 0)
            query.Add("host=" + Uri.EscapeDataString(Host));
        if (DeviceId.Length > 0)
            query.Add("device_id=" + Uri.EscapeDataString(DeviceId));
        if (Relay.Length > 0)
            query.Add("relay=" + Uri.EscapeDataString(Relay));
        if (Mode == ServerMode.Enterprise &&
            ServerProfile.NormalizeEnterpriseAccountOrigin(AccountOrigin) is { Length: > 0 } origin)
            query.Add("account_origin=" + Uri.EscapeDataString(origin));
        return Prefix + string.Join("&", query);
    }

    internal static ShareLink? Parse(string text, ServerProfile current, Func<string, bool> knownForward)
    {
        text = text.Trim();
        if (!text.StartsWith(Prefix, StringComparison.OrdinalIgnoreCase))
            return null;
        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var part in text[Prefix.Length..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            var pair = part.Split('=', 2);
            if (pair.Length != 2 || !query.TryAdd(pair[0], Uri.UnescapeDataString(pair[1]).Trim()))
                return null;
        }
        var host = query.GetValueOrDefault("host", "");
        var device = query.GetValueOrDefault("device_id", "");
        var relay = ControlSettings.NormalizeRelayAddress(query.GetValueOrDefault("relay", ""));
        if (!int.TryParse(query.GetValueOrDefault("port", "47800"), out var port) || port is < 1 or > 65535 ||
            device.Length > 0 && !ConnectionTarget.ValidDeviceId(device))
            return null;

        var modeText = query.GetValueOrDefault("mode");
        ServerMode? mode = modeText?.ToLowerInvariant() switch
        {
            "direct-ip" => ServerMode.DirectIp,
            "forward" => ServerMode.Forward,
            "enterprise" => ServerMode.Enterprise,
            "legacy" => ServerMode.Legacy,
            null when relay.Length == 0 => ServerMode.DirectIp,
            null when current.Mode != ServerMode.DirectIp => current.Mode,
            null => InferRelayMode(relay, knownForward),
            _ => null,
        };
        if (mode is null)
            return null;
        var accountOrigin = "";
        if (query.TryGetValue("account_origin", out var value))
        {
            accountOrigin = ServerProfile.NormalizeEnterpriseAccountOrigin(value);
            if (mode != ServerMode.Enterprise || accountOrigin.Length == 0 ||
                current.Mode == ServerMode.Enterprise && accountOrigin != current.AccountServer)
                return null;
        }
        // An enterprise server is joined with a registration link, never with a
        // connection link: that keeps every server address server-issued and
        // keeps a link from another person from moving this computer onto a
        // different deployment.
        if (mode == ServerMode.Enterprise && current.Mode != ServerMode.Enterprise)
            return null;
        if (mode == ServerMode.DirectIp)
            return host.Length == 0 || relay.Length > 0 || device.Length > 0
                ? null : new ShareLink(mode.Value, host, port, "", "");

        if (current.Mode == ServerMode.Enterprise && mode != ServerMode.Enterprise)
            return null;

        // Old relay links always emitted a canonical endpoint. Do not use an
        // untyped link to move an Enterprise profile to a different server.
        var endpoint = new ServerProfile(mode.Value, relay).Endpoint;
        if (endpoint.Length == 0 || (current.Mode == ServerMode.Enterprise && endpoint != current.Endpoint))
            return null;
        return new ShareLink(mode.Value, "", port, device, endpoint, accountOrigin);
    }

    private static ServerMode InferRelayMode(string relay, Func<string, bool> knownForward)
    {
        var legacy = new ServerProfile(ServerMode.Legacy, relay).Endpoint;
        var forward = new ServerProfile(ServerMode.Forward, relay);
        return forward.Endpoint.Length > 0 &&
               (legacy.EndsWith(":47811", StringComparison.Ordinal) || knownForward(forward.CredentialScope))
            ? ServerMode.Forward : ServerMode.Legacy;
    }
}
