namespace RemoteFlash.Native;

// Latest stats snapshot, refreshed by the UI once per second. Rate counters are
// per sampling window (the native side drains them), not lifetime totals.
public sealed class SessionStats
{
    public int DecodedFps { get; set; }
    public int RenderedFps { get; set; }
    public double MegabitsPerSecond { get; set; }
    public double RttMs { get; set; } = -1;
    public int VideoWidth { get; set; }
    public int VideoHeight { get; set; }
    public double DecodeMs { get; set; }
    public long DecodedLatencyUs { get; set; }
    public long DecodedFrames { get; set; }
    public long PacketsLost { get; set; }
    public long LossEvents { get; set; }
    public long BacklogDrops { get; set; }
    public long NacksSent { get; set; }
    public double CursorX { get; set; }
    public double CursorY { get; set; }
    public bool CursorVisible { get; set; }
    public int CursorShape { get; set; }
    public bool Connected { get; set; }
    public int FailReason { get; set; }
    public int PathKind { get; set; } = -1;
    public int QualityScore { get; set; }
    public int PathLossPermille { get; set; }
    public double JitterMs { get; set; }

    public void Reset()
    {
        DecodedFps = 0;
        RenderedFps = 0;
        MegabitsPerSecond = 0;
        RttMs = -1;
        VideoWidth = 0;
        VideoHeight = 0;
        DecodeMs = 0;
        DecodedLatencyUs = 0;
        DecodedFrames = 0;
        PacketsLost = 0;
        LossEvents = 0;
        BacklogDrops = 0;
        NacksSent = 0;
        CursorX = 0;
        CursorY = 0;
        CursorVisible = false;
        CursorShape = 0;
        Connected = false;
        FailReason = 0;
        PathKind = -1;
        QualityScore = 0;
        PathLossPermille = 0;
        JitterMs = 0;
    }

    public void Apply(long[] v)
    {
        DecodedFps = (int)v[0];
        RenderedFps = (int)v[1];
        MegabitsPerSecond = v[2] * 8 / 1e6;
        RttMs = v[3] < 0 ? -1 : v[3] / 1000.0;
        VideoWidth = (int)v[4];
        VideoHeight = (int)v[5];
        DecodedFrames = v[0];
        DecodeMs = v[0] > 0 ? v[6] / 1000.0 / v[0] : 0;
        DecodedLatencyUs = v[7];
        PacketsLost = v[8];
        LossEvents = v[9];
        BacklogDrops = v[10];
        NacksSent = v[11];
        CursorX = v[12] / 65535.0;
        CursorY = v[13] / 65535.0;
        CursorVisible = v[14] != 0;
        CursorShape = (int)v[15];
        Connected = v[16] != 0;
        FailReason = (int)v[17];
        PathKind = (int)v[18];
        QualityScore = (int)v[19];
        PathLossPermille = (int)v[20];
        JitterMs = v[21] / 1000.0;
    }
}
