
namespace RemoteFlash.App.Services;

[Flags]
internal enum IncomingPermission
{
    None = 0,
    Control = 1 << 0,
    Clipboard = 1 << 1,
    Upload = 1 << 2,
    Browse = 1 << 3,
    Modify = 1 << 4,
    Display = 1 << 5,
    All = Control | Clipboard | Upload | Browse | Modify | Display,
}

internal sealed record IncomingSession(ulong Id, long OpenedAt, uint Allow, string Peer,
    IncomingPermission Local = IncomingPermission.All, ulong LocalRevision = 0,
    bool SupportsLocalSwitches = false)
{
    internal string DisplayPeer => Peer switch
    {
        "relay" => Strings.IncomingRelayClient,
        _ when Peer.StartsWith("account:", StringComparison.Ordinal) => Peer[8..],
        _ => Peer,
    };

    internal bool IsEnabled(IncomingPermission permission) => (Local & permission) == permission;

    internal static string? GroupName(IncomingPermission permission) => permission switch
    {
        IncomingPermission.Control => "control",
        IncomingPermission.Clipboard => "clipboard",
        IncomingPermission.Upload => "upload",
        IncomingPermission.Browse => "browse",
        IncomingPermission.Modify => "modify",
        IncomingPermission.Display => "display",
        _ => null,
    };

    internal string Permissions
    {
        get
        {
            var labels = new List<string> { Strings.IncomingViewPermission };
            if ((Allow & 0x007) != 0)
                labels.Add(Strings.IncomingControlPermission);
            if ((Allow & 0x018) != 0)
                labels.Add(Strings.IncomingClipboardPermission);
            if ((Allow & 0x040) != 0)
                labels.Add(Strings.IncomingUploadPermission);
            if ((Allow & 0x100) != 0)
                labels.Add(Strings.IncomingBrowsePermission);
            if ((Allow & 0x200) != 0)
                labels.Add(Strings.IncomingModifyPermission);
            if ((Allow & 0x400) != 0)
                labels.Add(Strings.IncomingDisplayPermission);
            return string.Join(" · ", labels);
        }
    }

    internal string Duration(long now) =>
        TimeSpan.FromSeconds(Math.Max(0, now - OpenedAt)).ToString("c", CultureInfo.InvariantCulture);

    internal static bool TryParseSnapshot(string value, out IReadOnlyList<IncomingSession> sessions)
    {
        sessions = [];
        if (value.Length == 0)
            return true;
        var rows = value.Split(' ');
        if (rows.Length > 8)
            return false;
        var parsed = new List<IncomingSession>(rows.Length);
        var ids = new HashSet<ulong>();
        foreach (var row in rows)
        {
            var fields = row.Split(',');
            if (fields.Length is not (4 or 5) ||
                !ulong.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                id == 0 || !ids.Add(id) ||
                !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var opened) ||
                opened > DateTimeOffset.MaxValue.ToUnixTimeSeconds() ||
                !uint.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var allow) ||
                !ValidPeer(fields[3]))
                return false;
            var local = IncomingPermission.All;
            var localRevision = 0UL;
            var supportsLocalSwitches = false;
            if (fields.Length == 5)
            {
                var localFields = fields[4].Split(':');
                if (localFields.Length is not (1 or 2) ||
                    !uint.TryParse(localFields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var localMask) ||
                    (localMask & ~(uint)IncomingPermission.All) != 0)
                    return false;
                if (localFields.Length == 2 &&
                    !ulong.TryParse(localFields[1], NumberStyles.None, CultureInfo.InvariantCulture, out localRevision))
                    return false;
                local = (IncomingPermission)localMask;
                supportsLocalSwitches = true;
            }
            parsed.Add(new IncomingSession(id, opened, allow, fields[3], local, localRevision, supportsLocalSwitches));
        }
        sessions = parsed;
        return true;
    }

    private static bool ValidPeer(string peer) =>
        peer == "relay" ||
        (peer.StartsWith("account:", StringComparison.Ordinal) && Guid.TryParseExact(peer.AsSpan(8), "D", out _)) ||
        IPEndPoint.TryParse(peer, out _);
}
