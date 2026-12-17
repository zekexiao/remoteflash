using System.Reflection;
using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;
using Xunit;

namespace RemoteFlash.App.Tests;

[CollectionDefinition(nameof(SessionOverloadTests), DisableParallelization = true)]
[Collection(nameof(SessionOverloadTests))]
public sealed class SessionOverloadTests
{
    private static MediaLimits AllLimits(int maxFps = 60, byte policy = 7) =>
        new(3, 7, maxFps, 0, policy);

    private static ClientDecodeSample Overload60(int fps = 38, double ms = 25) => new(fps, ms);

    [Fact]
    public void SustainedDecodeContentionLowersFpsWithoutChangingUserPreference()
    {
        using var fixture = new SessionFixture();
        var session = fixture.CreateSession();
        var limits = AllLimits();
        session.HostLimits = limits;
        var target = ConnectionTarget.ForAddress("127.0.0.1", 47800);
        var userOptions = new SessionOptions(1, 12, 60, -1, -1, true, false, true, false);
        Assert.True(fixture.App.Settings.RememberSessionOptions(target, userOptions));
        SetField(session, "_everConnected", true);
        SetField(session, "_activeSessionTarget", target);
        PreparePresentedSession(session);

        var applied = new List<MediaQualityConfig>();
        session.MediaConfigApplyOverride = applied.Add;

        Assert.False(session.ObserveClientOverload(Overload60()).Changed);
        Assert.False(session.ObserveClientOverload(Overload60()).Changed);
        Assert.Empty(applied);
        Assert.Equal("", session.HudState.OverloadNotice);

        var update = session.ObserveClientOverload(Overload60());
        Assert.True(update.Changed);
        Assert.True(update.Overloaded);
        Assert.Equal(34, update.FpsCap); // 25 ms per frame -> 40 fps physical, 85% headroom -> 34
        Assert.Equal(34, update.AppliedFpsCap);
        Assert.Equal(new MediaQualityConfig(8, 34, -1, -1), update.Config);
        Assert.Equal(new MediaQualityConfig(8, 34, -1, -1), Assert.Single(applied));
        Assert.Equal(Strings.Format(Strings.ClientDecodeSlowLimited, 34), session.HudState.OverloadNotice);
        Assert.True(session.HudState.HasOverloadNotice);
        Assert.Equal(1, session.SelectedQuality);
        Assert.Equal(userOptions, fixture.App.Settings.GetSessionOptions(target));

        // While capped at 34 fps the same per-frame cost is neither over the
        // cap's budget nor safely below the next probe: keep the cap and do
        // not re-emit work or notifications every second.
        var repeat = session.ObserveClientOverload(new ClientDecodeSample(30, 25));
        Assert.False(repeat.Changed);
        Assert.True(repeat.Overloaded);
        Assert.Single(applied);
        Assert.Equal(Strings.Format(Strings.ClientDecodeSlowLimited, 34), session.HudState.OverloadNotice);

        // Sparse/static samples preserve the active cap and do not count as
        // recovery evidence. After sustained inactivity the stale notice is
        // hidden, but the temporary ceiling stays in place.
        for (var i = 0; i < 4; ++i)
            Assert.False(session.ObserveClientOverload(new ClientDecodeSample(2, 200)).Changed);
        Assert.Equal(Strings.Format(Strings.ClientDecodeSlowLimited, 34), session.HudState.OverloadNotice);
        var stale = session.ObserveClientOverload(new ClientDecodeSample(2, 200));
        Assert.True(stale.Changed);
        Assert.True(stale.Overloaded);
        Assert.False(stale.NoticeVisible);
        Assert.Equal(34, stale.FpsCap);
        Assert.Equal("", session.HudState.OverloadNotice);
        for (var i = 0; i < 3; ++i)
            Assert.False(session.ObserveClientOverload(new ClientDecodeSample(2, 200)).Changed);

        // The first active safe window makes the retained ceiling visible
        // again and starts recovery, without reapplying a stale config.
        var resumed = session.ObserveClientOverload(new ClientDecodeSample(34, 5));
        Assert.True(resumed.Changed);
        Assert.True(resumed.Overloaded);
        Assert.True(resumed.NoticeVisible);
        Assert.Equal(34, resumed.FpsCap);
        Assert.Equal(Strings.Format(Strings.ClientDecodeSlowLimited, 34), session.HudState.OverloadNotice);
        Assert.Single(applied);

        // Sustained active recovery needs four safe windows, then returns to
        // the user's Balanced preset without writing preferences.
        for (var i = 0; i < 2; ++i)
            Assert.False(session.ObserveClientOverload(new ClientDecodeSample(34, 5)).Changed);
        var recovered = session.ObserveClientOverload(new ClientDecodeSample(34, 5));
        Assert.True(recovered.Changed);
        Assert.True(recovered.OverloadChanged);
        Assert.False(recovered.Overloaded);
        Assert.Null(recovered.FpsCap);
        Assert.Equal(new MediaQualityConfig(8, 60, -1, -1), recovered.Config);
        Assert.Equal(new MediaQualityConfig(8, 60, -1, -1), applied[^1]);
        Assert.Equal("", session.HudState.OverloadNotice);
        Assert.Equal(1, session.SelectedQuality);
        Assert.Equal(userOptions, fixture.App.Settings.GetSessionOptions(target));
    }

    [Fact]
    public void PerFrameCostBoundsRecoveryAndAllowsIntermediateFps()
    {
        var limits = AllLimits();
        var balanced = limits.Apply(SessionQuality.Preset(1));
        var control = new SessionOverloadControl();

        // 25 ms/frame can sustain at most 40 fps: cap at 34 and never force 60.
        for (var i = 0; i < 3; ++i)
            control.Observe(new ClientDecodeSample(38, 25), balanced, limits);
        Assert.Equal(34, control.FpsCap);
        for (var i = 0; i < 10; ++i)
        {
            var stay = control.Observe(new ClientDecodeSample(30, 25), balanced, limits);
            Assert.False(stay.Changed);
            Assert.Equal(34, stay.FpsCap);
            Assert.True(stay.Overloaded);
        }

        // Medium recovery: 14 ms/frame supports 60 fps (14*60=840 ms/s) even
        // though the old 70% threshold (11.7 ms) would have blocked it.
        control.Reset();
        for (var i = 0; i < 3; ++i)
            control.Observe(new ClientDecodeSample(38, 25), balanced, limits);
        Assert.Equal(34, control.FpsCap);
        ClientOverloadUpdate update = default;
        for (var i = 0; i < 4; ++i)
            update = control.Observe(new ClientDecodeSample(34, 14), balanced, limits);
        Assert.False(update.Overloaded);
        Assert.Null(update.FpsCap);
        Assert.Equal(balanced, update.Config);

        // Long-term stable 20 ms/frame can hold an intermediate exact FPS
        // (42) instead of being stuck at 30 or forced up to 60.
        control.Reset();
        for (var i = 0; i < 3; ++i)
            control.Observe(new ClientDecodeSample(50, 20), balanced, limits);
        Assert.Equal(42, control.FpsCap);
        for (var i = 0; i < 10; ++i)
        {
            var stay = control.Observe(new ClientDecodeSample(42, 20), balanced, limits);
            Assert.False(stay.Changed);
            Assert.Equal(42, stay.FpsCap);
            Assert.True(stay.Overloaded);
        }
    }

    [Fact]
    public void LowActivityAndSparseWindowsDoNotGiveFalseRecoveryEvidence()
    {
        var limits = AllLimits();
        var balanced = limits.Apply(SessionQuality.Preset(1));
        var control = new SessionOverloadControl();
        for (var i = 0; i < 3; ++i)
            control.Observe(new ClientDecodeSample(38, 25), balanced, limits);
        Assert.Equal(34, control.FpsCap);

        // A few frames per second is not enough visible activity to prove a
        // higher ceiling is safe, however cheap each frame is.
        for (var i = 0; i < 12; ++i)
        {
            var stay = control.Observe(new ClientDecodeSample(8, 2), balanced, limits);
            Assert.False(stay.Changed);
            Assert.Equal(34, stay.FpsCap);
            Assert.True(stay.Overloaded);
            Assert.True(stay.NoticeVisible);
        }

        // Sustained inactivity hides the stale notice after five windows but
        // keeps the cap for the next burst.
        ClientOverloadUpdate stale = default;
        for (var i = 0; i < 5; ++i)
            stale = control.Observe(new ClientDecodeSample(2, 200), balanced, limits);
        Assert.True(stale.Changed);
        Assert.True(stale.Overloaded);
        Assert.False(stale.NoticeVisible);
        Assert.Equal(34, stale.FpsCap);

        // Activity returning shows the retained notice again; it still takes
        // four full-activity safe windows to recover.
        var resumed = control.Observe(new ClientDecodeSample(34, 5), balanced, limits);
        Assert.True(resumed.Changed);
        Assert.True(resumed.NoticeVisible);
        Assert.Equal(34, resumed.FpsCap);
        for (var i = 0; i < 3; ++i)
            Assert.True(control.Observe(new ClientDecodeSample(8, 2), balanced, limits).Overloaded);
        Assert.Equal(34, control.FpsCap);
        for (var i = 0; i < 3; ++i)
            Assert.True(control.Observe(new ClientDecodeSample(34, 5), balanced, limits).Overloaded);
        var recovered = control.Observe(new ClientDecodeSample(34, 5), balanced, limits);
        Assert.False(recovered.Overloaded);
        Assert.Null(recovered.FpsCap);
    }

    [Fact]
    public void MultiStepRecoveryWalksSupportedFpsCeilingsBackToPreset()
    {
        var limits = AllLimits(144);
        var custom = new MediaQualityConfig(20, 144, 1, 1);
        var baseConfig = limits.Apply(custom);
        Assert.Equal(custom, baseConfig);
        var control = new SessionOverloadControl();

        for (var i = 0; i < 2; ++i)
            control.Observe(new ClientDecodeSample(120, 10), baseConfig, limits);
        var trigger = control.Observe(new ClientDecodeSample(120, 10), baseConfig, limits);
        Assert.True(trigger.Changed);
        Assert.True(trigger.Overloaded);
        Assert.Equal(85, trigger.FpsCap); // 1000/10 * 0.85
        Assert.Equal(85, trigger.AppliedFpsCap);
        Assert.Equal(custom with { Fps = 85 }, trigger.Config);

        // The first three safe windows keep 85 fps; the fourth steps up one
        // supported FPS ceiling at a time, using realistic full-cap activity.
        for (var i = 0; i < 3; ++i)
        {
            var stay = control.Observe(new ClientDecodeSample(85, 4), baseConfig, limits);
            Assert.False(stay.Changed);
            Assert.Equal(85, stay.FpsCap);
        }

        foreach (var (currentCap, expectedCap) in new (int, int?)[] { (85, 90), (90, 120), (120, null) })
        {
            var advance = control.Observe(new ClientDecodeSample(currentCap, 4), baseConfig, limits);
            Assert.True(advance.Changed);
            Assert.Equal(expectedCap, advance.FpsCap);
            if (expectedCap is null)
            {
                Assert.False(advance.Overloaded);
                Assert.Equal(baseConfig, advance.Config);
                continue;
            }
            Assert.Equal(custom with { Fps = expectedCap.Value }, advance.Config);
            for (var i = 0; i < 3; ++i)
            {
                var stay = control.Observe(new ClientDecodeSample(expectedCap.Value, 4), baseConfig, limits);
                Assert.False(stay.Changed);
                Assert.Equal(expectedCap, stay.FpsCap);
            }
        }
    }

    [Fact]
    public void SecondDowngradeAfterRecoveryStepAndSevereBelowThirtyFps()
    {
        var limits = AllLimits();
        var balanced = limits.Apply(SessionQuality.Preset(1));
        var control = new SessionOverloadControl();

        for (var i = 0; i < 3; ++i)
            control.Observe(new ClientDecodeSample(38, 25), balanced, limits);
        Assert.Equal(34, control.FpsCap);

        // 20 ms/frame supports an intermediate 42 fps ceiling.
        ClientOverloadUpdate update = default;
        for (var i = 0; i < 4; ++i)
            update = control.Observe(new ClientDecodeSample(34, 20), balanced, limits);
        Assert.Equal(42, update.FpsCap);
        Assert.Equal(balanced with { Fps = 42 }, update.Config);

        // Contention worsens again: sustained overload at 42 drops the cap
        // a second time to the new sustainable ceiling (32).
        for (var i = 0; i < 2; ++i)
            Assert.Equal(42, control.Observe(new ClientDecodeSample(30, 26), balanced, limits).FpsCap);
        var second = control.Observe(new ClientDecodeSample(30, 26), balanced, limits);
        Assert.True(second.Changed);
        Assert.Equal(32, second.FpsCap);
        Assert.Equal(balanced with { Fps = 32 }, second.Config);

        // Severe contention below 30 fps lowers below the menu's 30 fps
        // floor using an exact FPS ceiling (100 ms -> 10 fps -> cap 8).
        control.Reset();
        var dataSaver = limits.Apply(SessionQuality.Preset(0));
        for (var i = 0; i < 3; ++i)
            update = control.Observe(new ClientDecodeSample(10, 100), dataSaver, limits);
        Assert.True(update.Overloaded);
        Assert.Equal(8, update.FpsCap);
        Assert.Equal(dataSaver with { Fps = 8 }, update.Config);

        // The hard floor of 5 fps is respected instead of inventing 0/negative.
        control.Reset();
        for (var i = 0; i < 3; ++i)
            update = control.Observe(new ClientDecodeSample(5, 500), dataSaver, limits);
        Assert.Equal(5, update.FpsCap);
        Assert.Equal(dataSaver with { Fps = 5 }, update.Config);
        for (var i = 0; i < 3; ++i)
            update = control.Observe(new ClientDecodeSample(5, 500), dataSaver, limits);
        Assert.Equal(5, update.FpsCap);
        Assert.True(update.Overloaded);
    }

    [Fact]
    public void HostCeilingAndPolicyLimitsStillWin()
    {
        // Host caps the requested 144 fps at 45; overload drops to 34 without
        // exceeding any existing limit.
        var hostLimited = AllLimits(45);
        var requested = hostLimited.Apply(new MediaQualityConfig(20, 144, 1, 1));
        Assert.Equal(new MediaQualityConfig(20, 45, 1, 1), requested);
        var control = new SessionOverloadControl();
        ClientOverloadUpdate update = default;
        for (var i = 0; i < 3; ++i)
            update = control.Observe(new ClientDecodeSample(38, 25), requested, hostLimited);
        Assert.True(update.Overloaded);
        Assert.Equal(34, update.AppliedFpsCap);
        Assert.Equal(new MediaQualityConfig(20, 34, 1, 1), update.Config);
        Assert.Equal(requested with { Fps = 34 }, control.ResolveConfig(requested, hostLimited));

        // Temporary ceilings stay within the host wire's 240 fps limit so a
        // high-refresh Auto stream cannot turn the cap into "no cap" (0).
        var highRefresh = AllLimits(360);
        var autoHigh = new MediaQualityConfig(0, 0, -1, -1);
        control.Reset();
        for (var i = 0; i < 3; ++i)
            update = control.Observe(new ClientDecodeSample(300, 3.5), autoHigh, highRefresh);
        Assert.Equal(240, update.FpsCap);
        Assert.Equal(new MediaQualityConfig(0, 240, -1, -1), update.Config);

        // Policy without custom frame-rate permission (Original only) strips
        // the temporary fps request instead of bypassing the plan.
        var originalOnly = AllLimits(60, 1);
        var auto = new MediaQualityConfig(0, 0, -1, -1);
        control.Reset();
        control.Observe(new ClientDecodeSample(60, 4), auto, originalOnly);
        for (var i = 0; i < 3; ++i)
            update = control.Observe(new ClientDecodeSample(45, 25), auto, originalOnly);
        Assert.True(update.Overloaded);
        Assert.Equal(34, update.FpsCap);
        Assert.Null(update.AppliedFpsCap);
        Assert.Equal(auto, update.Config);
        Assert.Equal(auto, control.ResolveConfig(auto, originalOnly));

        // Data-saver (30 fps) with severe per-frame cost drops below 30 fps
        // safely, then walks back to the user's 30 fps ceiling on recovery.
        control.Reset();
        var dataSaver = hostLimited.Apply(SessionQuality.Preset(0));
        for (var i = 0; i < 3; ++i)
            update = control.Observe(new ClientDecodeSample(25, 40), dataSaver, hostLimited);
        Assert.True(update.Overloaded);
        Assert.Equal(21, update.FpsCap);
        Assert.Equal(dataSaver with { Fps = 21 }, update.Config);
        for (var i = 0; i < 3; ++i)
            Assert.True(control.Observe(new ClientDecodeSample(21, 15), dataSaver, hostLimited).Overloaded);
        var recovered = control.Observe(new ClientDecodeSample(21, 15), dataSaver, hostLimited);
        Assert.False(recovered.Overloaded);
        Assert.Null(recovered.FpsCap);
        Assert.Equal(dataSaver, recovered.Config);
    }

    [Fact]
    public void AutoPresetTemporaryCeilingIsRemovedAfterSustainedRecovery()
    {
        var limits = AllLimits(144);
        var auto = new MediaQualityConfig(0, 0, -1, -1);
        var control = new SessionOverloadControl();
        for (var i = 0; i < 3; ++i)
            control.Observe(new ClientDecodeSample(60, 4), auto, limits);
        ClientOverloadUpdate update = default;
        for (var i = 0; i < 3; ++i)
            update = control.Observe(new ClientDecodeSample(45, 25), auto, limits);
        Assert.True(update.Overloaded);
        Assert.Equal(34, update.FpsCap);
        Assert.Equal(34, update.AppliedFpsCap);
        Assert.Equal(new MediaQualityConfig(0, 34, -1, -1), update.Config);
        for (var i = 0; i < 3; ++i)
            Assert.True(control.Observe(new ClientDecodeSample(34, 5), auto, limits).Overloaded);
        update = control.Observe(new ClientDecodeSample(34, 5), auto, limits);
        Assert.False(update.Overloaded);
        Assert.Null(update.FpsCap);
        Assert.Equal(auto, update.Config);

        // Even without a healthy pre-overload sample, Auto still recovers
        // from the temporary ceiling back to no client cap.
        control.Reset();
        for (var i = 0; i < 3; ++i)
            update = control.Observe(new ClientDecodeSample(45, 25), auto, limits);
        Assert.Equal(34, update.FpsCap);
        for (var i = 0; i < 4; ++i)
            update = control.Observe(new ClientDecodeSample(34, 5), auto, limits);
        Assert.False(update.Overloaded);
        Assert.Null(update.FpsCap);
        Assert.Equal(auto, update.Config);
    }

    [Fact]
    public void HiddenHudStillShowsNoticeInSessionBarAndStaleHidesIt()
    {
        using var fixture = new SessionFixture();
        var limits = AllLimits();
        var session = fixture.CreateSession();
        session.HostLimits = limits;
        var applied = new List<MediaQualityConfig>();
        session.MediaConfigApplyOverride = applied.Add;
        PreparePresentedSession(session);
        SelectBalanced(session, limits);

        TriggerOverload(session);
        var notice = Strings.Format(Strings.ClientDecodeSlowLimited, 34);
        Assert.Equal(notice, session.HudState.OverloadNotice);
        Assert.False(session.ShowOverloadNoticeInBar); // HUD is shown by default

        var propertyChanges = new List<string>();
        session.PropertyChanged += (_, change) => propertyChanges.Add(change.PropertyName ?? "");
        session.ShowHud = false;
        Assert.Contains(nameof(SessionViewModel.ShowOverloadNoticeInBar), propertyChanges);
        Assert.True(session.ShowOverloadNoticeInBar);
        Assert.Equal(notice, session.HudState.OverloadNotice);
        Assert.Equal(new MediaQualityConfig(8, 34, -1, -1), applied[^1]);

        // Stale inactivity hides the notice from both surfaces while the cap
        // remains active; activity returns it without reapplying the config.
        for (var i = 0; i < 4; ++i)
            session.ObserveClientOverload(new ClientDecodeSample(2, 200));
        Assert.Equal(notice, session.HudState.OverloadNotice);
        session.ObserveClientOverload(new ClientDecodeSample(2, 200));
        Assert.Equal("", session.HudState.OverloadNotice);
        Assert.False(session.ShowOverloadNoticeInBar);
        Assert.Equal(new MediaQualityConfig(8, 34, -1, -1), applied[^1]);
        var appliedCount = applied.Count;

        session.ObserveClientOverload(new ClientDecodeSample(34, 5));
        Assert.Equal(notice, session.HudState.OverloadNotice);
        Assert.True(session.ShowOverloadNoticeInBar);
        Assert.Equal(appliedCount, applied.Count);

        for (var i = 0; i < 3; ++i)
            session.ObserveClientOverload(new ClientDecodeSample(34, 5));
        Assert.Equal("", session.HudState.OverloadNotice);
        Assert.False(session.ShowOverloadNoticeInBar);
        Assert.Equal(new MediaQualityConfig(8, 60, -1, -1), applied[^1]);
    }

    [Fact]
    public void ManualQualitySwitchBackgroundAndDisconnectResetAutoOverload()
    {
        using var fixture = new SessionFixture();
        var limits = AllLimits();
        var session = fixture.CreateSession();
        session.HostLimits = limits;
        var applied = new List<MediaQualityConfig>();
        session.MediaConfigApplyOverride = applied.Add;
        PreparePresentedSession(session);
        SelectBalanced(session, limits);

        TriggerOverload(session);
        Assert.NotEqual("", session.HudState.OverloadNotice);

        // Manual preset switch clears the temporary cap and applies the new
        // user choice directly.
        session.ChooseQuality(2); // Original
        Assert.Equal(2, session.SelectedQuality);
        Assert.Equal("", session.HudState.OverloadNotice);
        Assert.Equal(new MediaQualityConfig(0, 0, -1, -1), applied[^1]);

        SelectBalanced(session, limits);
        TriggerOverload(session);
        Assert.NotEqual("", session.HudState.OverloadNotice);

        // Switching away (background tab) uses the existing 1 Mbps/5 fps
        // throttle and drops the overload state; coming back applies the user
        // preset again rather than a stale automatic cap.
        session.IsActiveTab = false;
        Assert.Equal("", session.HudState.OverloadNotice);
        Assert.Equal(new MediaQualityConfig(1, 5, -1, -1), applied[^1]);
        session.InSession = false;
        SetField(session, "_isActiveTab", true);
        session.InSession = true;
        InvokePrivate(session, "ApplyQuality");
        Assert.Equal(new MediaQualityConfig(8, 60, -1, -1), applied[^1]);
        Assert.Equal("", session.HudState.OverloadNotice);

        TriggerOverload(session);
        Assert.NotEqual("", session.HudState.OverloadNotice);
        session.SessionConnected = false; // fires the disconnect reset without a native session
        Assert.Equal("", session.HudState.OverloadNotice);
        Assert.Null(session.HostLimits);

        // Reconnect starts fresh: two overloaded windows are jitter, the third
        // starts the new sustained detection.
        session.HostLimits = limits;
        SetField(session, "_sessionConnected", true);
        Assert.False(session.ObserveClientOverload(Overload60()).Changed);
        Assert.False(session.ObserveClientOverload(Overload60()).Changed);
        Assert.Equal("", session.HudState.OverloadNotice);
        Assert.True(session.ObserveClientOverload(Overload60()).Overloaded);
        Assert.NotEqual("", session.HudState.OverloadNotice);
    }

    [Fact]
    public void PolicyBlockedFpsShowsGeneralDecodeSlowdownWithoutClaimingReduction()
    {
        using var fixture = new SessionFixture();
        var originalOnly = AllLimits(60, 1);
        var session = fixture.CreateSession();
        session.HostLimits = originalOnly;
        var applied = new List<MediaQualityConfig>();
        session.MediaConfigApplyOverride = applied.Add;
        PreparePresentedSession(session);
        session.ObserveClientOverload(new ClientDecodeSample(60, 4));
        for (var i = 0; i < 2; ++i)
            session.ObserveClientOverload(new ClientDecodeSample(45, 25));
        Assert.Equal("", session.HudState.OverloadNotice);
        var update = session.ObserveClientOverload(new ClientDecodeSample(45, 25));
        Assert.True(update.Overloaded);
        Assert.Null(update.AppliedFpsCap);
        Assert.Equal(new MediaQualityConfig(0, 0, -1, -1), applied[^1]);
        Assert.Equal(Strings.ClientDecodeSlow, session.HudState.OverloadNotice);
        Assert.DoesNotContain("{0}", session.HudState.OverloadNotice);
    }

    private static void PreparePresentedSession(SessionViewModel session)
    {
        session.IsActiveTab = true;
        session.InSession = true;
        SetField(session, "_sessionConnected", true);
    }

    private static void SelectBalanced(SessionViewModel session, MediaLimits limits)
    {
        session.HostLimits = limits;
        session.ChooseQuality(1);
        session.HostLimits = limits;
    }

    private static void TriggerOverload(SessionViewModel session)
    {
        for (var i = 0; i < 3; ++i)
            session.ObserveClientOverload(Overload60());
    }

    private static void SetField(object target, string name, object? value) =>
        target.GetType().GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!.SetValue(target, value);

    private static void InvokePrivate(object target, string method) =>
        target.GetType().GetMethod(method, BindingFlags.Instance | BindingFlags.NonPublic)!.Invoke(target, null);

    private sealed class SessionFixture : IDisposable
    {
        private readonly string _directory;
        private readonly string? _previousState;
        private readonly string? _previousHost;

        public MainViewModel App { get; }

        public SessionFixture()
        {
            _previousState = Environment.GetEnvironmentVariable("REMOTEFLASH_STATE_DIR");
            _previousHost = Environment.GetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA");
            _directory = Directory.CreateTempSubdirectory().FullName;
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", _directory);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", _directory);
            App = new MainViewModel(new ControlSettings { AutomaticUpdateChecks = false });
        }

        public SessionViewModel CreateSession() => new(App);

        public void Dispose()
        {
            App.Dispose();
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", _previousState);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", _previousHost);
            Directory.Delete(_directory, recursive: true);
        }
    }
}
