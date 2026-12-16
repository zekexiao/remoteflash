namespace RemoteFlash.App.Services;

public enum IncomingLinkKind
{
    None,
    EnterpriseJoin,
    Share,
    ForwardRelay,
}

/// <summary>
/// Classifies text delivered by the OS URI protocol, a QR code, or the
/// clipboard. Enterprise registration links and ordinary share links have
/// different destinations and are never confused; the caller only pre-fills
/// the matching control and the user confirms the action.
/// </summary>
public static class IncomingLink
{
    public static IncomingLinkKind Classify(string? text)
    {
        string value = (text ?? "").Trim();
        if (value.Length == 0)
            return IncomingLinkKind.None;
        if (JoinLinkFormat.TryParse(value, out _, out _))
            return IncomingLinkKind.EnterpriseJoin;
        if (value.StartsWith("remoteflash://connect?", StringComparison.OrdinalIgnoreCase))
            return IncomingLinkKind.Share;
        if (value.StartsWith(RelayLinkFormat.ForwardPrefix, StringComparison.OrdinalIgnoreCase))
            return IncomingLinkKind.ForwardRelay;
        return IncomingLinkKind.None;
    }

    public static bool LooksLikeLink(string? argument)
    {
        string value = (argument ?? "").Trim();
        if (value.StartsWith("remoteflash://", StringComparison.OrdinalIgnoreCase))
            return true;
        return JoinLinkFormat.TryParse(value, out _, out _);
    }
}
