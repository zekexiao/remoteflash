namespace RemoteFlash.App.Services;

public readonly record struct ClientDecodeSample(int DecodedFps, double DecodeMs);

public readonly record struct ClientOverloadUpdate(
    bool Changed,
    bool OverloadChanged,
    bool ConfigChanged,
    bool Overloaded,
    bool NoticeVisible,
    int? FpsCap,
    int? AppliedFpsCap,
    MediaQualityConfig Config);

// Watches sustained local decode cost and temporarily lowers the requested
// frame-rate ceiling. It only changes the wire request; the user's saved
// preset stays untouched, and host/plan limits are still applied through
// MediaLimits when the capped config is resolved.
public sealed class SessionOverloadControl
{
    // A sparse window (static screen, idle) is not sustained decoding: it
    // neither triggers a downgrade nor counts as recovery evidence. After a
    // run of sparse windows the visible notice goes stale and is hidden while
    // the active ceiling stays in place for the next burst of frames.
    public const int MinimumActiveDecodedFps = 5;
    public const int MinimumTemporaryFps = 5;
    // The host wire treats a client fps ceiling above 240 as "no cap" (0).
    public const int MaximumTemporaryFps = 240;
    public const int OverloadSamples = 3;
    public const int RecoverySamples = 4;
    public const int NoticeStaleSamples = 5;

    // Sustained overload needs both a decode cost near the frame budget and a
    // busy decode worker. The second check keeps a network-starved low frame
    // rate or a static screen from looking like local overload.
    public const double OverloadBudgetRatio = 0.90;
    public const double OverloadUtilization = 0.75;

    // DecodeMs is the real per-frame decode/convert cost, independent of the
    // requested FPS. The physical ceiling is 1000 / DecodeMs: downgrade picks
    // 85% of it, while recovery needs 85% headroom at the probed ceiling plus
    // enough visible frames to prove the stream is actually exercising it.
    public const double CapHeadroomRatio = 0.85;
    public const double RecoveryBudgetRatio = 0.85;
    public const double RecoveryActivityRatio = 0.60;
    public const double RecoveryStepRatio = 0.05;

    private int _overloadStreak;
    private int _recoveryStreak;
    private int _inactiveSamples;
    private int? _fpsCap;
    private bool _overloaded;
    private int _baselineFps;
    private int? _appliedFpsCap;
    private MediaQualityConfig _lastConfig;
    private bool _hasLastConfig;
    private bool _lastNoticeVisible;

    public bool Overloaded => _overloaded;
    public bool ShowNotice => _overloaded && _inactiveSamples < NoticeStaleSamples;
    public int? FpsCap => _fpsCap;
    public int? AppliedFpsCap => _appliedFpsCap;

    public void Reset()
    {
        _overloadStreak = 0;
        _recoveryStreak = 0;
        _inactiveSamples = 0;
        _fpsCap = null;
        _overloaded = false;
        _baselineFps = 0;
        _appliedFpsCap = null;
        _lastConfig = default;
        _hasLastConfig = false;
        _lastNoticeVisible = false;
    }

    public MediaQualityConfig ResolveConfig(MediaQualityConfig baseConfig, MediaLimits? limits)
    {
        if (_fpsCap is not { } cap || limits is not { } maxLimits)
            return baseConfig;
        var requested = baseConfig with
        {
            Fps = baseConfig.Fps > 0 ? Math.Min(baseConfig.Fps, cap) : cap,
        };
        return maxLimits.Apply(requested);
    }

    public ClientOverloadUpdate Observe(ClientDecodeSample sample, MediaQualityConfig baseConfig, MediaLimits limits)
    {
        var wasOverloaded = _overloaded;
        var wasNotice = _lastNoticeVisible;
        Advance(sample, baseConfig, limits);
        var config = ResolveConfig(baseConfig, limits);
        int? applied = _overloaded && _fpsCap is not null && config.Fps > 0 && config != baseConfig
            ? config.Fps
            : null;
        var overloadChanged = wasOverloaded != _overloaded;
        var configChanged = _hasLastConfig && config != _lastConfig;
        var appliedChanged = applied != _appliedFpsCap;
        var noticeVisible = ShowNotice;
        var noticeChanged = noticeVisible != wasNotice;
        _lastConfig = config;
        _hasLastConfig = true;
        _appliedFpsCap = applied;
        _lastNoticeVisible = noticeVisible;
        return new(
            overloadChanged || configChanged || appliedChanged || noticeChanged,
            overloadChanged,
            configChanged || appliedChanged,
            _overloaded,
            noticeVisible,
            _fpsCap,
            applied,
            config);
    }

    private void Advance(ClientDecodeSample sample, MediaQualityConfig baseConfig, MediaLimits limits)
    {
        if (sample.DecodedFps < MinimumActiveDecodedFps || sample.DecodeMs <= 0 ||
            !double.IsFinite(sample.DecodeMs))
        {
            _overloadStreak = 0;
            _recoveryStreak = 0;
            if (_overloaded)
                _inactiveSamples++;
            return;
        }
        _inactiveSamples = 0;

        var baseFps = baseConfig.Fps;
        var hostMax = limits.Fps;
        if (!_overloaded)
        {
            var target = baseFps > 0 ? baseFps : sample.DecodedFps;
            if (IsOverloadSample(sample, target))
            {
                _recoveryStreak = 0;
                if (++_overloadStreak < OverloadSamples)
                    return;
                _overloadStreak = 0;
                _overloaded = true;
                var upper = baseFps > 0 ? baseFps : Math.Max(_baselineFps, sample.DecodedFps);
                if (baseFps == 0)
                    _baselineFps = upper;
                _fpsCap = ComputeLowerCap(sample, hostMax, upper);
                return;
            }
            _overloadStreak = 0;
            if (baseFps == 0)
                _baselineFps = hostMax > 0 ? Math.Min(sample.DecodedFps, hostMax) : sample.DecodedFps;
            return;
        }

        if (_fpsCap is { } cap)
        {
            if (IsOverloadSample(sample, cap))
            {
                _recoveryStreak = 0;
                if (++_overloadStreak < OverloadSamples)
                    return;
                _overloadStreak = 0;
                var lower = ComputeLowerCap(sample, hostMax, cap);
                if (lower is int next && next < cap)
                    _fpsCap = next;
                return;
            }
            _overloadStreak = 0;
            if (!HasRecoveryActivity(sample, cap))
            {
                _recoveryStreak = 0;
                return;
            }
            var ceiling = BaseCeilingFps(baseFps, hostMax, cap);
            var safeMax = SafeCeilingFps(sample);
            var upper = Math.Min(ceiling, safeMax);
            var minIncrement = Math.Max(1, (int)Math.Ceiling(cap * RecoveryStepRatio));
            if (upper < cap + minIncrement)
            {
                _recoveryStreak = 0;
                return;
            }
            if (++_recoveryStreak < RecoverySamples)
                return;
            _recoveryStreak = 0;
            var nextTarget = NextRecoveryStep(cap, upper);
            if (nextTarget >= ceiling)
            {
                _fpsCap = null;
                _overloaded = false;
            }
            else
            {
                _fpsCap = nextTarget;
            }
            return;
        }

        // Already at the lowest supported ceiling (or no ceiling is allowed).
        // Keep the slowdown indication until sustained active safe samples arrive.
        var baseTarget = baseFps > 0 ? baseFps : Math.Max(_baselineFps, sample.DecodedFps);
        if (IsOverloadSample(sample, baseTarget))
        {
            _recoveryStreak = 0;
            return;
        }
        if (!HasRecoveryActivity(sample, baseTarget) || !IsRecoverySafe(sample, baseTarget))
        {
            _recoveryStreak = 0;
            return;
        }
        if (++_recoveryStreak < RecoverySamples)
            return;
        _recoveryStreak = 0;
        _overloaded = false;
    }

    private static bool IsOverloadSample(ClientDecodeSample sample, int targetFps)
    {
        if (targetFps <= 0)
            return false;
        var budgetMs = 1000.0 / targetFps;
        if (sample.DecodeMs < budgetMs * OverloadBudgetRatio)
            return false;
        var utilization = sample.DecodeMs * sample.DecodedFps / 1000.0;
        return utilization >= OverloadUtilization;
    }

    private static bool IsRecoverySafe(ClientDecodeSample sample, int targetFps)
    {
        if (targetFps <= 0)
            return false;
        return sample.DecodeMs <= 1000.0 / targetFps * RecoveryBudgetRatio;
    }

    private static bool HasRecoveryActivity(ClientDecodeSample sample, int activeTargetFps)
    {
        var required = Math.Max(MinimumActiveDecodedFps,
            (int)Math.Ceiling(Math.Max(1, activeTargetFps) * RecoveryActivityRatio));
        return sample.DecodedFps >= required;
    }

    private static int SafeCeilingFps(ClientDecodeSample sample) =>
        Math.Max(MinimumTemporaryFps,
            (int)Math.Floor(1000.0 / sample.DecodeMs * RecoveryBudgetRatio));

    private static int? ComputeLowerCap(ClientDecodeSample sample, int hostMaxFps, int upperFps)
    {
        var desired = (int)Math.Floor(1000.0 / sample.DecodeMs * CapHeadroomRatio);
        var ceiling = upperFps;
        if (hostMaxFps > 0)
            ceiling = Math.Min(ceiling, hostMaxFps);
        var maxAllowed = Math.Min(ceiling - 1, MaximumTemporaryFps);
        if (maxAllowed < MinimumTemporaryFps)
            return null;
        return Math.Clamp(desired, MinimumTemporaryFps, maxAllowed);
    }

    private int BaseCeilingFps(int baseFps, int hostMaxFps, int capFps)
    {
        var ceiling = baseFps > 0 ? baseFps : _baselineFps > 0 ? _baselineFps : capFps;
        if (hostMaxFps > 0)
            ceiling = Math.Min(ceiling, hostMaxFps);
        return Math.Min(Math.Max(ceiling, capFps), MaximumTemporaryFps);
    }

    private static int NextRecoveryStep(int capFps, int upperFps)
    {
        foreach (var value in SessionQuality.FpsValues)
        {
            if (value > capFps && value <= upperFps)
                return value;
        }
        return upperFps;
    }
}
