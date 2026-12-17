
namespace RemoteFlash.App.Services;

internal readonly record struct HttpProxyOptions(bool Enabled, string Address)
{
    internal static bool TryParseAddress(string address, out Uri? uri)
    {
        uri = null;
        if (string.IsNullOrWhiteSpace(address))
            return true;
        if (!Uri.TryCreate(address.Trim(), UriKind.Absolute, out var parsed) ||
            parsed.Scheme is not ("http" or "socks5") ||
            parsed.Host.Length == 0 || parsed.Port <= 0 || parsed.UserInfo.Length != 0 ||
            parsed.AbsolutePath != "/" || parsed.Query.Length != 0 || parsed.Fragment.Length != 0)
            return false;

        uri = parsed;
        return true;
    }

    internal SocketsHttpHandler CreateHandler()
    {
        if (!Enabled)
            return new SocketsHttpHandler { UseProxy = false };
        if (!TryParseAddress(Address, out var uri))
            throw new InvalidOperationException(Strings.InvalidProxyAddress);

        return new SocketsHttpHandler { UseProxy = true, Proxy = uri is null ? null : new WebProxy(uri) };
    }

    internal Uri? RelayProxy(Uri destination, IWebProxy? system = null)
    {
        if (!Enabled)
            return null;
        if (!TryParseAddress(Address, out var proxy))
            throw new InvalidOperationException(Strings.InvalidProxyAddress);
        if (proxy is not null)
            return proxy;

        system ??= HttpClient.DefaultProxy;
        if (system.IsBypassed(destination))
            return null;
        var route = system.GetProxy(destination);
        if (route is null || route == destination)
            return null;
        if (!TryParseAddress(route.AbsoluteUri, out proxy))
            throw new InvalidOperationException(Strings.RelayProxyUnsupported);
        return proxy;
    }
}
