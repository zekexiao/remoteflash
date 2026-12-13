using System.Text.Json;
using RemoteFlash.App;
using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;
using RemoteFlash.Native;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class SessionQualityTests
{
    [Fact]
    public void HostSystemDetailsParseOptionalValuesAndClearMissingSamples()
    {
        var details = SessionRuntimeDetails.Parse("host_cpu_bp=2500\nhost_memory_used=1024\nhost_memory_total=2048\nhost_uptime_seconds=90061");
        Assert.Equal((ushort)2500, details.HostCpuBasisPoints);
        Assert.Equal((ulong)1024, details.HostMemoryUsedBytes);
        Assert.Equal((ulong)2048, details.HostMemoryTotalBytes);
        Assert.Equal((ulong)90061, details.HostUptimeSeconds);
        Assert.Contains("25", SessionHudState.FormatSystemSummary(details));
        Assert.Null(SessionRuntimeDetails.Parse("local_codec=HEVC").HostCpuBasisPoints);
        Assert.Null(SessionRuntimeDetails.Parse(null).HostMemoryUsedBytes);
        var expired = SessionRuntimeDetails.Parse("local_codec=HEVC");
        Assert.Null(expired.HostUptimeSeconds);
        Assert.Contains("—", SessionHudState.FormatSystemSummary(expired));
    }

    [Theory]
    [InlineData("host_cpu_bp=10001")]
    [InlineData("host_cpu_bp=-1")]
    [InlineData("host_cpu_bp=1,000")]
    [InlineData("host_cpu_bp=NaN")]
    public void HostCpuRejectsInvalidValues(string text) =>
        Assert.Null(SessionRuntimeDetails.Parse(text).HostCpuBasisPoints);

    [Theory]
    [InlineData("host_memory_used=3\nhost_memory_total=2")]
    [InlineData("host_memory_used=0\nhost_memory_total=0")]
    [InlineData("host_memory_used=3")]
    [InlineData("host_memory_used=18446744073709551616\nhost_memory_total=2")]
    public void HostMemoryRequiresValidPair(string text)
    {
        var details = SessionRuntimeDetails.Parse(text);
        Assert.Null(details.HostMemoryUsedBytes);
        Assert.Null(details.HostMemoryTotalBytes);
    }

    [Theory]
    [InlineData(0, 2, 30, -1, 0)]    // DataSaver
    [InlineData(1, 8, 60, -1, -1)]   // Balanced
    [InlineData(2, 0, 0, -1, -1)]    // Original
    [InlineData(3, 8, 60, -1, 1)]    // HighQuality (4:4:4)
    [InlineData(4, 8, 60, -1, 2)]    // Fastest (Gray)
    public void PresetsResolveToExpectedMediaConfig(int index, int bitrate, int fps, int codec, int chroma)
    {
        var resolved = SessionQuality.Resolve(index, customBitrateMbps: 42, customFps: 144, customCodec: 1, customChroma: 1);
        Assert.Equal(new MediaQualityConfig(bitrate, fps, codec, chroma), resolved);
    }

    [Fact]
    public void CustomProfileResolvesIndividualSettingsAndClampsOutOfRangeValues()
    {
        var custom = SessionQuality.Resolve(SessionQuality.CustomIndex, customBitrateMbps: 25, customFps: 120,
            customCodec: 1, customChroma: 1);
        Assert.Equal(new MediaQualityConfig(25, 120, 1, 1), custom);

        var clamped = SessionQuality.Resolve(99, customBitrateMbps: 999, customFps: 118, customCodec: 9, customChroma: 9);
        Assert.Equal(new MediaQualityConfig(SessionQuality.MaxCustomBitrateMbps, 120, -1, -1), clamped);

        var auto = SessionQuality.Resolve(SessionQuality.CustomIndex, customBitrateMbps: -5, customFps: 0,
            customCodec: -1, customChroma: -1);
        Assert.Equal(new MediaQualityConfig(0, 0, -1, -1), auto);
    }

    [Fact]
    public void CustomQualityAndHudSettingsDefaultAndRoundTrip()
    {
        var context = ControlSettingsJsonContext.Default.ControlSettings;
        var defaults = JsonSerializer.Deserialize("{}", context)!;
        Assert.Equal(1, defaults.DefaultQuality);
        Assert.Equal(12, defaults.CustomBitrateMbps);
        Assert.Equal(60, defaults.CustomFps);
        Assert.Equal(-1, defaults.CustomCodec);
        Assert.Equal(-1, defaults.CustomChroma);
        Assert.True(defaults.ShowSessionHud);

        var custom = new ControlSettings
        {
            DefaultQuality = SessionQuality.CustomIndex,
            CustomBitrateMbps = 35,
            CustomFps = 144,
            CustomCodec = 0,
            CustomChroma = 1,
            ShowSessionHud = false,
        };
        var json = JsonSerializer.Serialize(custom, context);
        var loaded = JsonSerializer.Deserialize(json, context)!;
        Assert.Equal(SessionQuality.CustomIndex, loaded.DefaultQuality);
        Assert.Equal(35, loaded.CustomBitrateMbps);
        Assert.Equal(144, loaded.CustomFps);
        Assert.Equal(0, loaded.CustomCodec);
        Assert.Equal(1, loaded.CustomChroma);
        Assert.False(loaded.ShowSessionHud);
    }

    [Fact]
    public void HudShowsActionFeedbackWhileConnectedButHidesDefaultConnectedText()
    {
        var connected = SessionHudState.Empty with
        {
            StatusText = Strings.Connected,
            Phase = ConnectionPhase.Connected,
            Connected = true,
        };
        Assert.False(connected.ShowStatusText);

        var feedback = connected with { StatusText = Strings.NoTextOnTheLocalClipboard };
        Assert.True(feedback.ShowStatusText);
    }

    [Fact]
    public void SessionRuntimeDetailsParsesKeyValuePayload()
    {
        var parsed = SessionRuntimeDetails.Parse(
            "local_ip=192.168.1.23\n" +
            "remote_ip=192.168.1.10\n" +
            "host_ip=192.168.1.10\n" +
            "host_version=0.3.0\n" +
            "host_capture=DXGI\n" +
            "host_encoder=hevc_nvenc\n" +
            "local_decoder=D3D11VA\n" +
            "local_codec=HEVC\n" +
            "malformed_line\n");

        Assert.Equal("192.168.1.23", parsed.LocalIp);
        Assert.Equal("192.168.1.10", parsed.RemoteIp);
        Assert.Equal("192.168.1.10", parsed.HostIp);
        Assert.Equal("0.3.0", parsed.HostVersion);
        Assert.Equal("DXGI", parsed.HostCapture);
        Assert.Equal("hevc_nvenc", parsed.HostEncoder);
        Assert.Equal("D3D11VA", parsed.LocalDecoder);
        Assert.Equal("HEVC", parsed.LocalCodec);
        Assert.Equal(SessionRuntimeDetails.Empty, SessionRuntimeDetails.Parse(""));
    }

    [Fact]
    public void HudFormatsLocalAndRemoteRuntimeSummariesForDirectAndRelay()
    {
        var direct = new SessionRuntimeDetails(
            LocalIp: "192.168.1.23",
            RemoteIp: "192.168.1.10",
            HostIp: "192.168.1.10",
            HostVersion: "0.3.0",
            HostCapture: "DXGI",
            HostEncoder: "hevc_nvenc",
            LocalDecoder: "D3D11VA",
            LocalCodec: "HEVC");
        Assert.Equal("v0.3.0 · 192.168.1.23 · D3D11VA (HEVC)",
            SessionHudState.FormatLocalSummary("0.3.0", direct, "SW"));
        Assert.Equal("v0.3.0 · 192.168.1.10 · DXGI · NVENC (HEVC)",
            SessionHudState.FormatRemoteSummary(direct, pathKind: 1));

        var relayed = new SessionRuntimeDetails(
            LocalIp: "10.0.0.5",
            RemoteIp: "203.0.113.9",
            HostIp: "192.168.1.10",
            HostVersion: "0.3.0",
            HostCapture: "X11 XShm",
            HostEncoder: "libx264",
            LocalDecoder: "Software",
            LocalCodec: "H.264");
        Assert.Equal("v0.3.0 · 10.0.0.5 · 软解 (H.264)",
            SessionHudState.FormatLocalSummary("0.3.0", relayed, "软解"));
        Assert.Equal("v0.3.0 · 192.168.1.10 (203.0.113.9) · X11 XShm · x264 (SW)",
            SessionHudState.FormatRemoteSummary(relayed, pathKind: 0));
    }
}
