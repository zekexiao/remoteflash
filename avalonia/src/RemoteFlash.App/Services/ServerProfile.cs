using RemoteFlash.Native;

namespace RemoteFlash.App.Services;

public static class ServerModes
{
    // The legacy deployment is gone. A mode that names it (or any other
    // unknown value) becomes a direct connection: the only mode that never
    // talks to a server and therefore always starts.
    public static ServerMode Normalize(this ServerMode mode) => mode switch
    {
        ServerMode.DirectIp or ServerMode.Forward or ServerMode.Enterprise => mode,
        _ => ServerMode.DirectIp,
    };
}

public sealed record ServerProfile(ServerMode Mode, string Address, string AccountOrigin = "")
{
    public string Endpoint => Mode == ServerMode.DirectIp ? "" : RelayLinkFormat.NormalizeEndpoint(Address, Mode);

    public string CredentialScope => Endpoint.Length == 0 ? "" : $"{Mode.ToString().ToLowerInvariant()}:{Endpoint}";

    internal string DeviceScope(string deploymentId) => Mode == ServerMode.Enterprise
        ? deploymentId.Length == 0 ? "" : $"enterprise:{deploymentId}"
        : CredentialScope;

    public string PasswordScope(string deviceId, string deploymentId) => Mode switch
    {
        ServerMode.Forward => $"forward:{Endpoint}#{deviceId}",
        ServerMode.Enterprise when deploymentId.Length > 0 => $"enterprise:{deploymentId}#{deviceId}",
        _ => "",
    };

    public string AccountServer
    {
        get
        {
            // Only an enterprise deployment has an account plane; the relay
            // service carries no accounts.
            if (Mode != ServerMode.Enterprise ||
                !Uri.TryCreate($"https://{Endpoint}", UriKind.Absolute, out var endpoint) || Endpoint.Length == 0)
                return "";
            if (string.IsNullOrWhiteSpace(AccountOrigin))
                return $"https://{endpoint.Host}";
            return NormalizeEnterpriseAccountOrigin(AccountOrigin);
        }
    }

    // The account origin comes from the server (registration link or /v1/meta).
    // Plain http is tolerated for loopback so a local test deployment works
    // without a proxy.
    internal static string NormalizeEnterpriseAccountOrigin(string value) =>
        Uri.TryCreate(value.Trim(), UriKind.Absolute, out var origin) &&
        (origin.Scheme == Uri.UriSchemeHttps || origin.Scheme == Uri.UriSchemeHttp && origin.IsLoopback) &&
        origin.Host.Length > 0 && origin.UserInfo.Length == 0 &&
        origin.AbsolutePath == "/" && origin.Query.Length == 0 && origin.Fragment.Length == 0
            ? origin.GetLeftPart(UriPartial.Authority)
            : "";
}
