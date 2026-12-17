
namespace RemoteFlash.App.ViewModels;

public enum MetricLevel { Good, Warn, Bad }

public sealed record SessionHudState(
    string Target,
    string StatusText,
    ConnectionPhase Phase,
    bool Connected,
    string PathLabel,
    string QualityLabel,
    string ResolutionText,
    string FpsText,
    string BitrateText,
    string RttText,
    string DecodeText,
    string LossText,
    MetricLevel RttLevel,
    MetricLevel LossLevel,
    string HostSummary,
    string LocalSummary = "",
    string RemoteSummary = "",
    string SystemSummary = "",
    string OverloadNotice = "")
{
    public bool IsPending => Phase == ConnectionPhase.Pending;
    public bool IsConnected => Phase == ConnectionPhase.Connected;
    public bool IsError => Phase == ConnectionPhase.Error;
    public bool HasPath => PathLabel.Length > 0;
    public bool HasResolution => ResolutionText.Length > 0;
    public bool HasLocalSummary => LocalSummary.Length > 0;
    public bool HasRemoteSummary => RemoteSummary.Length > 0;
    public bool HasOverloadNotice => OverloadNotice.Length > 0;
    public bool IsRttWarn => RttLevel == MetricLevel.Warn;
    public bool IsRttBad => RttLevel == MetricLevel.Bad;
    public bool IsLossWarn => LossLevel == MetricLevel.Warn;
    public bool IsLossBad => LossLevel == MetricLevel.Bad;
    public bool ShowStatusText =>
        !string.IsNullOrEmpty(StatusText) &&
        (!Connected || IsError || !string.Equals(StatusText, Strings.Connected, StringComparison.Ordinal));

    public static SessionHudState Empty { get; } = new(
        "", "", ConnectionPhase.Idle, false, "", "", "", "0", "0.0M", "-", "0.0ms", "0.0%",
        MetricLevel.Good, MetricLevel.Good, "", "", "");

    public static string FormatEncoderName(string raw) => raw switch
    {
        "hevc_nvenc" => "NVENC (HEVC)",
        "h264_nvenc" => "NVENC (H.264)",
        "av1_nvenc" => "NVENC (AV1)",
        "hevc_amf" => "AMF (HEVC)",
        "h264_amf" => "AMF (H.264)",
        "av1_amf" => "AMF (AV1)",
        "hevc_qsv" => "QSV (HEVC)",
        "h264_qsv" => "QSV (H.264)",
        "av1_qsv" => "QSV (AV1)",
        "hevc_vaapi" => "VAAPI (HEVC)",
        "h264_vaapi" => "VAAPI (H.264)",
        "av1_vaapi" => "VAAPI (AV1)",
        "vp9_vaapi" => "VAAPI (VP9)",
        "libx265" => "x265 (SW)",
        "libx264" => "x264 (SW)",
        "libaom-av1" => "libaom (AV1, SW)",
        "libvpx-vp9" => "libvpx (VP9, SW)",
        _ => raw,
    };

    public static string FormatDecoderName(string decoder, string codec, string softwareLabel)
    {
        if (string.IsNullOrWhiteSpace(decoder))
            return codec;
        var backend = string.Equals(decoder, "Software", StringComparison.OrdinalIgnoreCase)
            ? softwareLabel
            : decoder;
        return string.IsNullOrWhiteSpace(codec) ? backend : $"{backend} ({codec})";
    }

    public static string FormatLocalSummary(string appVersion, SessionRuntimeDetails details, string softwareLabel)
    {
        var parts = new List<string>(3);
        if (!string.IsNullOrWhiteSpace(appVersion))
            parts.Add($"v{appVersion}");
        if (!string.IsNullOrWhiteSpace(details.LocalIp))
            parts.Add(details.LocalIp);
        var dec = FormatDecoderName(details.LocalDecoder, details.LocalCodec, softwareLabel);
        if (!string.IsNullOrWhiteSpace(dec))
            parts.Add(dec);
        return string.Join(" · ", parts);
    }

    public static string FormatRemoteSummary(SessionRuntimeDetails details, int pathKind)
    {
        var parts = new List<string>(4);
        if (!string.IsNullOrWhiteSpace(details.HostVersion))
            parts.Add($"v{details.HostVersion}");

        var isRelay = pathKind is 0 or 2;
        if (isRelay)
        {
            if (!string.IsNullOrWhiteSpace(details.HostIp) && !string.IsNullOrWhiteSpace(details.RemoteIp) &&
                !string.Equals(details.HostIp, details.RemoteIp, StringComparison.Ordinal))
            {
                parts.Add($"{details.HostIp} ({details.RemoteIp})");
            }
            else if (!string.IsNullOrWhiteSpace(details.HostIp))
            {
                parts.Add(details.HostIp);
            }
            else if (!string.IsNullOrWhiteSpace(details.RemoteIp))
            {
                parts.Add(details.RemoteIp);
            }
        }
        else
        {
            var ip = !string.IsNullOrWhiteSpace(details.RemoteIp) ? details.RemoteIp : details.HostIp;
            if (!string.IsNullOrWhiteSpace(ip))
                parts.Add(ip);
        }

        if (!string.IsNullOrWhiteSpace(details.HostCapture))
            parts.Add(details.HostCapture);
        if (!string.IsNullOrWhiteSpace(details.HostEncoder))
            parts.Add(FormatEncoderName(details.HostEncoder));
        return string.Join(" · ", parts);
    }

    public static string FormatSystemSummary(SessionRuntimeDetails details)
    {
        return Strings.Format(Strings.HudHostSystem, FormatSystemCpu(details), FormatSystemMemory(details), FormatSystemUptime(details));
    }

    public static string FormatSystemCpu(SessionRuntimeDetails details) =>
        details.HostCpuBasisPoints is { } bp ? $"{bp / 100.0:F1}%" : "—";

    public static string FormatSystemMemory(SessionRuntimeDetails details) =>
        details.HostMemoryUsedBytes is { } used && details.HostMemoryTotalBytes is > 0
            ? $"{used / 1073741824.0:F1}/{details.HostMemoryTotalBytes.Value / 1073741824.0:F1} GiB ({100.0 * used / details.HostMemoryTotalBytes.Value:F1}%)"
            : "—";

    public static string FormatSystemUptime(SessionRuntimeDetails details) =>
        details.HostUptimeSeconds is { } seconds
            ? $"{seconds / 86400}d {seconds / 3600 % 24:00}:{seconds / 60 % 60:00}:{seconds % 60:00}" : "—";
}
