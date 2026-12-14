using System.Globalization;
using System.Net;

namespace RemoteFlash.App.Services;

internal sealed record IncomingSession(ulong Id, long OpenedAt, uint Allow, string Peer)
{
    internal string DisplayPeer => Peer switch
    {
        "relay" => Strings.IncomingRelayClient,
        _ when Peer.StartsWith("account:", StringComparison.Ordinal) => Peer[8..],
        _ => Peer,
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
            if (fields.Length != 4 ||
                !ulong.TryParse(fields[0], NumberStyles.None, CultureInfo.InvariantCulture, out var id) ||
                id == 0 || !ids.Add(id) ||
                !long.TryParse(fields[1], NumberStyles.None, CultureInfo.InvariantCulture, out var opened) ||
                opened > DateTimeOffset.MaxValue.ToUnixTimeSeconds() ||
                !uint.TryParse(fields[2], NumberStyles.None, CultureInfo.InvariantCulture, out var allow) ||
                !ValidPeer(fields[3]))
                return false;
            parsed.Add(new IncomingSession(id, opened, allow, fields[3]));
        }
        sessions = parsed;
        return true;
    }

    private static bool ValidPeer(string peer) =>
        peer == "relay" ||
        (peer.StartsWith("account:", StringComparison.Ordinal) && Guid.TryParseExact(peer.AsSpan(8), "D", out _)) ||
        IPEndPoint.TryParse(peer, out _);
}
