#pragma once

#include <algorithm>
#include <cstdint>

#include "remoteflash/adaptive.h"

namespace remoteflash {

// Window counters for the host capture/convert/encode stages. These measure
// real per-stage work and capture-to-encoded latency, excluding the paced
// sender queue (capture->sent) so network backpressure is not mistaken for an
// overloaded host encoder.
struct HostEncodeLoadSample {
    uint64_t windowUs = 0;
    int targetFps = 0;            // effective encode target during the window
    uint32_t submittedFrames = 0; // frames handed to the encoder
    uint32_t encodedFrames = 0;   // packets returned by the encoder
    uint32_t poolMisses = 0;      // captured frames dropped holding every encoder texture
    uint64_t convertUs = 0;        // total converter time
    uint64_t submitUs = 0;         // total time spent in encoder submit calls
    uint64_t encodeLatencyUs = 0;  // sum of encoder output time - capture timestamp
    uint64_t senderBackpressureUs = 0; // capture gate waited on the sender queue/combined cap
    uint64_t encoderSaturationUs = 0;  // capture gate waited because encoder in-flight dominated/owned the cap
};

struct HostEncodeOverloadConfig {
    int minFps = 30;
    int maxFps = 144;
    int overloadWindows = 3;
    int recoveryWindows = 4;
    // An active stream is judged against the frame budget, with floors that
    // keep healthy low-latency pipelines from looking overloaded at high fps.
    uint64_t minEncodeLatencyBudgetUs = 33'000;
    uint64_t minWorkBudgetUs = 4'000;
    double poolMissRatio = 0.10;
    double recoveryHeadroom = 0.70;
    // Stall time is compared with the real sample window, never with a busy
    // loop pass count. A sustained sender-only stall suppresses overload and
    // recovery evidence; a small transient sender stall is tolerated.
    double senderBackpressureLimit = 0.25;
    double encoderSaturationLimit = 0.10;
};

enum class HostEncodeWindowVerdict : uint8_t {
    Idle,
    SenderBackpressure,
    EncoderSaturation,
    MixedBackpressure,
    Overload,
    RecoverySafe,
    Neutral
};

inline const char* hostEncodeWindowName(HostEncodeWindowVerdict verdict) {
    switch (verdict) {
    case HostEncodeWindowVerdict::Idle: return "idle";
    case HostEncodeWindowVerdict::SenderBackpressure: return "sender_backpressure";
    case HostEncodeWindowVerdict::EncoderSaturation: return "encoder_saturation";
    case HostEncodeWindowVerdict::MixedBackpressure: return "mixed_backpressure";
    case HostEncodeWindowVerdict::Overload: return "overload";
    case HostEncodeWindowVerdict::RecoverySafe: return "recovery_safe";
    case HostEncodeWindowVerdict::Neutral: return "neutral";
    }
    return "unknown";
}

struct HostEncodeOverloadUpdate {
    bool changed = false;
    bool overloadChanged = false;
    bool capChanged = false;
    bool overloaded = false;
    int fpsCap = 0;       // 0 means no temporary ceiling
    int effectiveFps = 0; // requested target after applying the cap
    HostEncodeWindowVerdict window = HostEncodeWindowVerdict::Idle;
};

// Host-side encoder overload guard. Sustained windows of real encode work
// (long capture-to-encoded latency, blocking submits, slow conversion, or
// encoder texture pool misses) lower a temporary frame-rate ceiling through
// the same discrete ladder the network controller uses. Recovery needs several
// consecutive healthy active windows. Static frames and windows with sender
// backpressure neither trigger nor count as recovery evidence. The cap is a
// runtime ceiling only: it never changes user presets, policy/permission
// limits, or the wire protocol, and reset() clears it at session/encoder
// lifecycle boundaries.
class HostEncodeOverloadController {
public:
    explicit HostEncodeOverloadController(const HostEncodeOverloadConfig& cfg = {}) : cfg_(cfg) {
        if (cfg_.maxFps < 1)
            cfg_.maxFps = 1;
        cfg_.minFps = std::clamp(cfg_.minFps, 1, cfg_.maxFps);
    }

    void reset() {
        overloaded_ = false;
        fpsCap_ = 0;
        overloadStreak_ = 0;
        recoveryStreak_ = 0;
    }

    bool overloaded() const { return overloaded_; }
    int fpsCap() const { return fpsCap_; }

    // Applies the temporary ceiling as a runtime constraint without raising a
    // lower client/plan choice or inventing a value for an auto request.
    int applyFps(int wantedFps) const {
        if (wantedFps <= 0 || fpsCap_ == 0)
            return wantedFps;
        return std::max(1, std::min(wantedFps, fpsCap_));
    }

    HostEncodeOverloadUpdate observe(const HostEncodeLoadSample& sample, int baseWantedFps) {
        const bool wasOverloaded = overloaded_;
        const int oldCap = fpsCap_;
        HostEncodeOverloadUpdate out;

        const int base = baseWantedFps > 0 ? baseWantedFps : sample.targetFps;
        // A cap at or above the active request no longer constrains anything.
        if (fpsCap_ != 0 && base > 0 && fpsCap_ >= base)
            fpsCap_ = 0;
        const int effective = applyFps(base > 0 ? base : sample.targetFps);

        double senderRatio = 0.0;
        double encoderRatio = 0.0;
        if (sample.windowUs != 0) {
            senderRatio = static_cast<double>(sample.senderBackpressureUs) / static_cast<double>(sample.windowUs);
            encoderRatio = static_cast<double>(sample.encoderSaturationUs) / static_cast<double>(sample.windowUs);
        }
        const bool senderCongested = senderRatio >= cfg_.senderBackpressureLimit;
        const bool encoderCongested = encoderRatio >= cfg_.encoderSaturationLimit;
        const bool active = sample.windowUs != 0 && sample.targetFps > 0 && isSustainedActive(sample);
        HostEncodeWindowVerdict verdict = HostEncodeWindowVerdict::Idle;
        bool overload = false;
        bool recoverySafe = false;
        if (sample.windowUs != 0 && senderCongested && encoderCongested) {
            // Both sides are blocked: neither blame the network nor claim a
            // healthy encoder window. Hold the current runtime state.
            verdict = HostEncodeWindowVerdict::MixedBackpressure;
        } else if (sample.windowUs != 0 && senderCongested) {
            verdict = HostEncodeWindowVerdict::SenderBackpressure;
        } else if (!active) {
            verdict = HostEncodeWindowVerdict::Idle;
        } else {
            const auto metrics = classify(sample);
            overload = metrics.overloaded || encoderCongested;
            recoverySafe = metrics.recoverySafe && !encoderCongested;
            if (encoderCongested && overload)
                verdict = HostEncodeWindowVerdict::EncoderSaturation;
            else if (overload)
                verdict = HostEncodeWindowVerdict::Overload;
            else if (recoverySafe)
                verdict = HostEncodeWindowVerdict::RecoverySafe;
            else
                verdict = HostEncodeWindowVerdict::Neutral;
        }

        if (verdict == HostEncodeWindowVerdict::MixedBackpressure ||
            verdict == HostEncodeWindowVerdict::SenderBackpressure || verdict == HostEncodeWindowVerdict::Idle) {
            // Static screen, starved capture or sender backpressure: hold the
            // runtime state but do not let this window advance either streak.
            overloadStreak_ = 0;
            recoveryStreak_ = 0;
        } else if (overload) {
            recoveryStreak_ = 0;
            if (++overloadStreak_ >= static_cast<unsigned>(std::max(1, cfg_.overloadWindows))) {
                overloadStreak_ = 0;
                overloaded_ = true;
                const int current = std::max(1, sample.targetFps > 0 ? sample.targetFps : effective);
                const int lowerBound = std::min(cfg_.minFps, std::max(1, current));
                const int next = lowerAdaptiveFps(current, lowerBound);
                if (next < current)
                    fpsCap_ = next;
            }
        } else if (recoverySafe) {
            overloadStreak_ = 0;
            if (++recoveryStreak_ >= static_cast<unsigned>(std::max(1, cfg_.recoveryWindows))) {
                recoveryStreak_ = 0;
                if (fpsCap_ != 0) {
                    const int upper = std::max(1, base);
                    const int next = raiseAdaptiveFps(fpsCap_, upper);
                    if (next >= upper || next <= fpsCap_)
                        fpsCap_ = 0;
                    else
                        fpsCap_ = next;
                }
                if (fpsCap_ == 0)
                    overloaded_ = false;
            }
        } else {
            // Neutral band between overload and safe recovery.
            overloadStreak_ = 0;
            recoveryStreak_ = 0;
        }

        out.overloaded = overloaded_;
        out.fpsCap = fpsCap_;
        out.effectiveFps = applyFps(base > 0 ? base : sample.targetFps);
        out.overloadChanged = overloaded_ != wasOverloaded;
        out.capChanged = fpsCap_ != oldCap;
        out.changed = out.overloadChanged || out.capChanged;
        out.window = verdict;
        return out;
    }

private:
    struct Metrics {
        bool overloaded = false;
        bool recoverySafe = false;
    };

    bool isSustainedActive(const HostEncodeLoadSample& sample) const {
        const uint64_t activeFrames = static_cast<uint64_t>(sample.submittedFrames) + sample.poolMisses;
        const uint64_t fps = static_cast<uint64_t>(std::max(0, sample.targetFps));
        // Avoid overflowing fps * windowUs for unusually large synthetic windows.
        const uint64_t expected = fps * (sample.windowUs / 1'000'000) + fps * (sample.windowUs % 1'000'000) / 1'000'000;
        const uint64_t minActive = std::max<uint64_t>(2, (expected + 3) / 4);
        return activeFrames >= minActive;
    }

    Metrics classify(const HostEncodeLoadSample& sample) const {
        Metrics result;
        const uint64_t activeFrames = static_cast<uint64_t>(sample.submittedFrames) + sample.poolMisses;
        const uint64_t frameIntervalUs = 1'000'000 / static_cast<uint64_t>(std::max(1, sample.targetFps));
        const uint64_t latencyBudget = std::max(cfg_.minEncodeLatencyBudgetUs, frameIntervalUs * 2);
        const uint64_t workBudget = std::max(cfg_.minWorkBudgetUs, frameIntervalUs / 2);

        const double encodeLatencyUs =
            sample.encodedFrames ? static_cast<double>(sample.encodeLatencyUs) / sample.encodedFrames : 0.0;
        const double convertUs =
            sample.submittedFrames ? static_cast<double>(sample.convertUs) / sample.submittedFrames : 0.0;
        const double submitUs =
            sample.submittedFrames ? static_cast<double>(sample.submitUs) / sample.submittedFrames : 0.0;
        const double workUs = convertUs + submitUs;
        const double poolMissRatio =
            activeFrames ? static_cast<double>(sample.poolMisses) / static_cast<double>(activeFrames) : 0.0;

        result.overloaded = poolMissRatio >= cfg_.poolMissRatio ||
                            static_cast<double>(latencyBudget) < encodeLatencyUs ||
                            static_cast<double>(workBudget) < workUs;
        result.recoverySafe = sample.poolMisses == 0 && sample.encodedFrames > 0 &&
                              encodeLatencyUs <= static_cast<double>(latencyBudget) * cfg_.recoveryHeadroom &&
                              workUs <= static_cast<double>(workBudget) * cfg_.recoveryHeadroom;
        return result;
    }

    HostEncodeOverloadConfig cfg_;
    bool overloaded_ = false;
    int fpsCap_ = 0;
    unsigned overloadStreak_ = 0;
    unsigned recoveryStreak_ = 0;
};

}  // namespace remoteflash
