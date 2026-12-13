using System.Globalization;

namespace RemoteFlash.Native;

public sealed record SessionRuntimeDetails(
    string LocalIp,
    string RemoteIp,
    string HostIp,
    string HostVersion,
    string HostCapture,
    string HostEncoder,
    string LocalDecoder,
    string LocalCodec,
    ushort? HostCpuBasisPoints = null,
    ulong? HostMemoryUsedBytes = null,
    ulong? HostMemoryTotalBytes = null,
    ulong? HostUptimeSeconds = null)
{
    public static SessionRuntimeDetails Empty { get; } = new("", "", "", "", "", "", "", "");

    public static SessionRuntimeDetails Parse(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return Empty;

        string localIp = "";
        string remoteIp = "";
        string hostIp = "";
        string hostVersion = "";
        string hostCapture = "";
        string hostEncoder = "";
        string localDecoder = "";
        string localCodec = "";
        ulong? cpu = null, used = null, total = null, uptime = null;

        foreach (var rawLine in text.Split('\n'))
        {
            var line = rawLine.Trim();
            var eq = line.IndexOf('=');
            if (eq <= 0)
                continue;
            var key = line[..eq];
            var value = line[(eq + 1)..];
            switch (key)
            {
                case "local_ip": localIp = value; break;
                case "remote_ip": remoteIp = value; break;
                case "host_ip": hostIp = value; break;
                case "host_version": hostVersion = value; break;
                case "host_capture": hostCapture = value; break;
                case "host_encoder": hostEncoder = value; break;
                case "local_decoder": localDecoder = value; break;
                case "local_codec": localCodec = value; break;
                case "host_cpu_bp": cpu = ParseNumber(value); break;
                case "host_memory_used": used = ParseNumber(value); break;
                case "host_memory_total": total = ParseNumber(value); break;
                case "host_uptime_seconds": uptime = ParseNumber(value); break;
            }
        }

        return new SessionRuntimeDetails(
            localIp, remoteIp, hostIp, hostVersion, hostCapture, hostEncoder, localDecoder, localCodec,
            cpu is <= 10000 ? (ushort)cpu.Value : null,
            used.HasValue && total is > 0 && used <= total ? used : null,
            used.HasValue && total is > 0 && used <= total ? total : null, uptime);
    }

    private static ulong? ParseNumber(string value) =>
        ulong.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var number) ? number : null;
}
