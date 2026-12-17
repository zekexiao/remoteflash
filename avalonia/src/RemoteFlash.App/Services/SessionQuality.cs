namespace RemoteFlash.App.Services;

public readonly record struct MediaQualityConfig(int BitrateMbps, int Fps, int Codec, int Chroma);

public readonly record struct MediaLimits(int CodecCaps, int ChromaCaps, int Fps, uint MaxVideoKbps, byte PolicyOptions = 7)
{
    public bool Original => (PolicyOptions & 1) != 0;
    public bool Custom => (PolicyOptions & 2) != 0;
    public bool CustomFps => (PolicyOptions & 4) != 0;
    public string RateLabel => MaxVideoKbps switch
    {
        0 => Strings.Auto,
        < 1000 => $"{MaxVideoKbps} kbps",
        _ => $"{MaxVideoKbps / 1000m:0.###} Mbps",
    };
    public bool SupportsRate(int mbps) => MaxVideoKbps == 0 || mbps * 1000L <= MaxVideoKbps;
    public bool Allows(int index) => index switch
    {
        2 => Original,
        SessionQuality.CustomIndex => Custom || CustomFps,
        >= 0 and < SessionQuality.PresetCount => Apply(SessionQuality.Preset(index)) == SessionQuality.Preset(index),
        _ => false,
    };

    // SessionConfig requests whole Mbps. For a fractional ceiling let the
    // host enforce its exact kbps budget rather than rounding it up or down.
    // Codec values do not map linearly to capability bits: bits 0/1 are
    // H.264/HEVC, bit 2 is reserved, bit 3/4 are legacy 4:4:4 claims and
    // AV1/VP9 are bits 5/6.
    public static int CodecCapBit(int codec) => codec switch
    {
        0 => 1 << 0,
        1 => 1 << 1,
        2 => 1 << 5,
        3 => 1 << 6,
        _ => 0,
    };
    public bool SupportsCodec(int codec) => codec < 0 || (codec <= 3 && (CodecCaps & CodecCapBit(codec)) != 0);
    public bool SupportsChroma(int chroma) => chroma < 0 || (ChromaCaps & (1 << chroma)) != 0;
    public MediaQualityConfig Apply(MediaQualityConfig requested) => new(
        !Custom ? 0 : SupportsRate(requested.BitrateMbps) ? requested.BitrateMbps :
            MaxVideoKbps % 1000 == 0 ? (int)(MaxVideoKbps / 1000) : 0,
        !CustomFps ? 0 : Fps > 0 ? Math.Min(requested.Fps, Fps) : requested.Fps,
        Custom && SupportsCodec(requested.Codec) ? requested.Codec : -1,
        Custom && SupportsChroma(requested.Chroma) ? requested.Chroma : -1);

    public MediaQualityConfig Resolve(int index, MediaQualityConfig requested) =>
        Allows(index) ? Apply(requested) : SessionQuality.Auto;

    public bool TryChangeFps(MediaQualityConfig preference, int fps, out MediaQualityConfig updated)
    {
        updated = preference;
        if (!CustomFps || Array.IndexOf(SessionQuality.FpsValues, fps) < 0 || Fps > 0 && fps > Fps)
            return false;
        // Keep quality preferences intact. Apply/Resolve independently strip
        // forbidden bitrate, codec and chroma when producing a wire request.
        updated = preference with { Fps = fps };
        return true;
    }
}

// Client-side media quality presets plus a custom profile where bitrate,
// frame rate, codec and chroma are adjusted individually.
public static class SessionQuality
{
    public static readonly MediaQualityConfig Auto = new(0, 0, -1, -1);
    public const int PresetCount = 5;
    public const int CustomIndex = PresetCount;
    public const int MaxCustomBitrateMbps = 100;

    public static readonly int[] BitrateMenuValues = [0, 2, 4, 8, 12, 20, 35, 50, 80, 100];
    public static readonly int[] FpsValues = [0, 30, 60, 90, 120, 144, 240];
    public static readonly int[] ChromaValues = [-1, 0, 1, 2];
    public static readonly int[] CodecValues = [-1, 0, 1, 2, 3];

    // Human-readable host codec mask for diagnostics/HUD. Keeps the legacy
    // wording when only H.264/HEVC bits are present. Bit 2 is reserved.
    public static string DescribeCodecCaps(int codecCaps)
    {
        var names = new List<string>(4);
        if ((codecCaps & (1 << 0)) != 0) names.Add("H.264");
        if ((codecCaps & (1 << 1)) != 0) names.Add("HEVC");
        if ((codecCaps & (1 << 5)) != 0) names.Add("AV1");
        if ((codecCaps & (1 << 6)) != 0) names.Add("VP9");
        return names.Count == 0 ? "—" : string.Join(" / ", names);
    }

    // Bitrate, fps, codec and chroma are client requirements: 0 / -1 mean "no
    // requirement" and the host resolves them against its hardware. Fastest uses
    // gray chroma so the encoder spends almost nothing on color.
    private static readonly MediaQualityConfig[] Presets =
    [
        new(2, 30, -1, 0),    // DataSaver
        new(8, 60, -1, -1),   // Balanced
        new(0, 0, -1, -1),    // Original
        new(8, 60, -1, 1),    // HighQuality (4:4:4)
        new(8, 60, -1, 2),    // Fastest (Gray)
    ];

    public static MediaQualityConfig Preset(int index) =>
        Presets[Math.Clamp(index, 0, PresetCount - 1)];

    public static MediaQualityConfig Resolve(int qualityIndex, int customBitrateMbps, int customFps,
                                             int customCodec, int customChroma)
    {
        var clamped = Math.Clamp(qualityIndex, 0, CustomIndex);
        if (clamped < PresetCount)
            return Presets[clamped];
        return new MediaQualityConfig(
            ClampBitrate(customBitrateMbps),
            NormalizeFps(customFps),
            NormalizeCodec(customCodec),
            NormalizeChroma(customChroma));
    }

    public static int ClampBitrate(int mbps) => Math.Clamp(mbps, 0, MaxCustomBitrateMbps);

    public static int FpsIndexFor(int fps)
    {
        if (fps <= 0)
            return 0;
        var best = 1;
        var bestDiff = Math.Abs(FpsValues[1] - fps);
        for (var i = 2; i < FpsValues.Length; ++i)
        {
            var diff = Math.Abs(FpsValues[i] - fps);
            if (diff < bestDiff)
            {
                best = i;
                bestDiff = diff;
            }
        }
        return best;
    }

    public static int NormalizeFps(int fps) => FpsValues[FpsIndexFor(fps)];

    public static int ChromaIndexFor(int chroma)
    {
        var idx = Array.IndexOf(ChromaValues, chroma);
        return idx >= 0 ? idx : 0;
    }

    public static int NormalizeChroma(int chroma) => ChromaValues[ChromaIndexFor(chroma)];

    public static int CodecIndexFor(int codec)
    {
        var idx = Array.IndexOf(CodecValues, codec);
        return idx >= 0 ? idx : 0;
    }

    public static int NormalizeCodec(int codec) => CodecValues[CodecIndexFor(codec)];
}
