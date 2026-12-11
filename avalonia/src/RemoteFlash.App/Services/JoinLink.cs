namespace RemoteFlash.App.Services;

/// <summary>
/// A registration link an enterprise administrator hands to a computer:
///
///   https://relay.example.com/join#&lt;token&gt;
///
/// The token stays in the fragment, so it never reaches a proxy log or the
/// server's access log. Everything else (relay endpoint, account origin,
/// deployment identity, control policy) is read from the server, so the person
/// installing never types a relay address.
/// </summary>
public sealed record JoinLink(string Origin, string Token);

public static class JoinLinkFormat
{
    public const string Path = "/join";
    private const int TokenLength = 43;

    public static bool TryParse(string text, out JoinLink link, out string error)
    {
        link = new JoinLink("", "");
        error = "";

        var value = (text ?? "").Trim();
        if (value.Length == 0)
        {
            error = Strings.TheRegistrationLinkIsEmpty;
            return false;
        }
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Host.Length == 0 ||
            uri.UserInfo.Length > 0 || uri.Query.Length > 0 || uri.Scheme is not ("https" or "http"))
        {
            error = Strings.InvalidRegistrationLink;
            return false;
        }
        if (uri.Scheme == Uri.UriSchemeHttp && !uri.IsLoopback &&
            !uri.Host.Equals("localhost", StringComparison.OrdinalIgnoreCase))
        {
            error = Strings.TheAccountServerMustUseHTTPS;
            return false;
        }
        if (uri.AbsolutePath.TrimEnd('/') != Path)
        {
            error = Strings.InvalidRegistrationLink;
            return false;
        }

        var token = uri.Fragment.Length > 1 ? uri.Fragment[1..] : "";
        if (token.Length != TokenLength || !token.All(c => char.IsAsciiLetterOrDigit(c) || c is '-' or '_'))
        {
            error = Strings.InvalidRegistrationLink;
            return false;
        }

        link = new JoinLink(uri.GetLeftPart(UriPartial.Authority), token);
        return true;
    }
}
