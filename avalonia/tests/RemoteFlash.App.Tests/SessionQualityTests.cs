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
    public void MediaLimitsApplyToRequestedQualityAndPreserveAuto()
    {
        var requested = new MediaQualityConfig(50, 144, 1, 1);
        var limits = new MediaLimits(1, 1, 45, 7000);
        Assert.Equal(new MediaQualityConfig(7, 45, -1, -1), limits.Apply(requested));
        var auto = new MediaQualityConfig(0, 0, -1, -1);
        Assert.Equal(auto, limits.Apply(auto));
        Assert.Equal(requested, new MediaLimits(3, 7, 0, 0).Apply(requested));
    }

    [Fact]
    public void ExactCeilingsDoNotRoundToWholeMegabits()
    {
        var limits = new MediaLimits(3, 7, 60, 35500);
        Assert.Equal($"{35.5m:0.###} Mbps", limits.RateLabel);
        Assert.True(limits.SupportsRate(35));
        Assert.False(limits.SupportsRate(36));
        var low = limits with { MaxVideoKbps = 500 };
        Assert.Equal("500 kbps", low.RateLabel);
        Assert.False(low.SupportsRate(1));
        Assert.False(low.Allows(0));
        Assert.Equal(0, low.Apply(SessionQuality.Preset(0)).BitrateMbps);
    }

    [Fact]
    public void PolicyWithdrawalDoesNotReplaceThePreferredProfile()
    {
        var preferred = new MediaQualityConfig(20, 60, 1, 1);
        var restricted = new MediaLimits(3, 7, 60, 35500, 0);
        Assert.False(restricted.Allows(2));
        Assert.False(restricted.Allows(SessionQuality.CustomIndex));
        Assert.Equal(SessionQuality.Auto, restricted.Resolve(SessionQuality.CustomIndex, preferred));
        var fixedFps = restricted with { PolicyOptions = 2 };
        Assert.Equal(preferred with { Fps = 0 }, fixedFps.Resolve(SessionQuality.CustomIndex, preferred));
        var restored = restricted with { PolicyOptions = 7 };
        Assert.True(restored.Allows(2));
        Assert.Equal(preferred, restored.Resolve(SessionQuality.CustomIndex, preferred));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(2)]
    [InlineData(3)]
    [InlineData(4)]
    [InlineData(5)]
    [InlineData(6)]
    [InlineData(7)]
    public void EachPolicyOptionOperatesIndependently(int flags)
    {
        var limits = new MediaLimits(3, 7, 120, 35500, (byte)flags);
        var preference = new MediaQualityConfig(20, 60, 1, 1);
        Assert.Equal((flags & 1) != 0, limits.Allows(2));
        Assert.Equal((flags & 6) != 0, limits.Allows(SessionQuality.CustomIndex));
        var applied = limits.Resolve(SessionQuality.CustomIndex, preference);
        Assert.Equal(new MediaQualityConfig((flags & 2) != 0 ? 20 : 0,
            (flags & 4) != 0 ? 60 : 0, (flags & 2) != 0 ? 1 : -1,
            (flags & 2) != 0 ? 1 : -1), applied);
        Assert.Equal((flags & 4) != 0, limits.TryChangeFps(preference, 90, out var changed));
        Assert.Equal(preference with { Fps = (flags & 4) != 0 ? 90 : 60 }, changed);
    }

    [Fact]
    public void FpsOnlyEditPreservesQualityPreferenceWithoutSendingForbiddenFields()
    {
        var preference = new MediaQualityConfig(20, 60, 1, 1);
        var fpsOnly = new MediaLimits(3, 7, 120, 35500, 4);
        Assert.False(fpsOnly.Allows(2));
        Assert.True(fpsOnly.TryChangeFps(preference, 90, out var changed));
        Assert.Equal(new MediaQualityConfig(0, 90, -1, -1), fpsOnly.Resolve(SessionQuality.CustomIndex, changed));
        Assert.False(fpsOnly.TryChangeFps(changed, 144, out var rejected));
        Assert.Equal(changed, rejected);
        var withdrawn = fpsOnly with { PolicyOptions = 0 };
        Assert.False(withdrawn.TryChangeFps(changed, 30, out var preserved));
        Assert.Equal(changed, preserved);
        Assert.Equal(SessionQuality.Auto, withdrawn.Resolve(SessionQuality.CustomIndex, preserved));
        Assert.Equal(changed, (fpsOnly with { PolicyOptions = 7 }).Resolve(SessionQuality.CustomIndex, preserved));
    }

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
    public void NewCodecsUseExplicitCapabilityBitsAndStayVisibleInStatus()
    {
        // Host codec bitmask: H.264(0), HEVC(1), AV1(5), VP9(6); bit 2 is reserved.
        var all = new MediaLimits((1 << 0) | (1 << 1) | (1 << 5) | (1 << 6), 7, 120, 0);
        Assert.True(all.SupportsCodec(0));
        Assert.True(all.SupportsCodec(1));
        Assert.True(all.SupportsCodec(2));
        Assert.True(all.SupportsCodec(3));
        Assert.True(all.SupportsCodec(-1));
        Assert.False(all.SupportsCodec(4));
        var legacy = new MediaLimits(0x1B, 7, 120, 0);
        Assert.False(legacy.SupportsCodec(2));
        Assert.False(legacy.SupportsCodec(3));
        var reservedOnly = new MediaLimits(1 << 2, 7, 120, 0);
        Assert.False(reservedOnly.SupportsCodec(2));
        Assert.Equal(new MediaQualityConfig(10, 60, 2, 0),
            all.Apply(new MediaQualityConfig(10, 60, 2, 0)));
        Assert.Equal(new MediaQualityConfig(10, 60, -1, 0),
            legacy.Apply(new MediaQualityConfig(10, 60, 2, 0)));
        Assert.Equal(new MediaQualityConfig(10, 60, 2, 0),
            SessionQuality.Resolve(SessionQuality.CustomIndex, 10, 60, 2, 0));
        Assert.Equal(new MediaQualityConfig(10, 60, 3, 0),
            SessionQuality.Resolve(SessionQuality.CustomIndex, 10, 60, 3, 0));
        Assert.Equal("H.264 / HEVC / AV1 / VP9",
            SessionQuality.DescribeCodecCaps((1 << 0) | (1 << 1) | (1 << 5) | (1 << 6)));
        Assert.Equal("H.264 / HEVC", SessionQuality.DescribeCodecCaps(3));
        Assert.Equal("—", SessionQuality.DescribeCodecCaps(1 << 2));
        Assert.Equal("libaom (AV1, SW)", SessionHudState.FormatEncoderName("libaom-av1"));
        Assert.Equal("libvpx (VP9, SW)", SessionHudState.FormatEncoderName("libvpx-vp9"));
        Assert.Equal("NVENC (AV1)", SessionHudState.FormatEncoderName("av1_nvenc"));
        Assert.Equal(new[] { -1, 0, 1, 2, 3 }, SessionQuality.CodecValues);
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
