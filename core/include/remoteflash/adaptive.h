#pragma once

#include <algorithm>
#include <cstdint>

#include "remoteflash/protocol.h"

namespace remoteflash {

struct AdaptiveConfig {
    uint64_t minBitrate = 1'000'000;
    uint64_t maxBitrate = 30'000'000;
    uint64_t initialBitrate = 8'000'000;
    int minFps = 30;
    int maxFps = 144;
};

// Discrete frame-rate ladder shared by the network congestion controller and
// the host encoder overload guard.
inline int lowerAdaptiveFps(int current, int minFps) {
    if (current <= minFps)
        return current;
    int next = current;
    if (current > 120)
        next = 120;
    else if (current > 90)
        next = 90;
    else if (current > 60)
        next = 60;
    else if (current > 30)
        next = 30;
    if (next >= current && current > minFps)
        next = std::max(minFps, current * 3 / 4);
    return std::clamp(next, std::min(minFps, current), current);
}

inline int raiseAdaptiveFps(int current, int maxFps) {
    if (current >= maxFps)
        return current;
    int next = maxFps;
    if (current < 60)
        next = 60;
    else if (current < 90)
        next = 90;
    else if (current < 120)
        next = 120;
    next = std::min(next, maxFps);
    if (next <= current && current < maxFps)
        next = std::min(maxFps, std::max(current + 1, current * 4 / 3));
    return std::clamp(next, current, std::max(current, maxFps));
}

// Classification and action produced by one adaptive update. Host/main logs
// this result directly instead of duplicating the controller's thresholds.
struct AdaptiveUpdate {
    bool sampled = false;  // windowMs and packet count were usable
    bool latencyValid = false;
    bool queueing = false;
    bool severeQueueing = false;
    bool repeatedFrameLoss = false;
    bool congested = false;
    bool severe = false;
    bool bitrateChanged = false;
    bool fpsChanged = false;
    bool bitrateIncreased = false;
    bool fpsIncreased = false;
    uint64_t oldBitrate = 0;
    uint64_t bitrate = 0;
    int oldFps = 0;
    int fps = 0;
    uint32_t packetsReceived = 0;
    uint32_t packetsLost = 0;
    uint32_t framesLost = 0;
    uint64_t rttUs = 0;
    uint64_t oneWayUs = 0;
    uint64_t latencyUs = 0;
    double lossRatio = 0.0;
};

// Sender-side AIMD controller. Capture-to-decode latency is the primary
// congestion signal; very high loss and repeated unrecoverable frames are
// backstops. Isolated repaired loss is tolerated instead of needlessly
// sacrificing quality on lossy but uncongested links.
class AdaptiveController {
public:
    explicit AdaptiveController(const AdaptiveConfig& cfg) {
        minBitrate_ = std::max<uint64_t>(250'000, cfg.minBitrate);
        maxBitrate_ = std::max(minBitrate_, cfg.maxBitrate);
        bitrate_ = std::clamp(cfg.initialBitrate, minBitrate_, maxBitrate_);
        maxFps_ = std::max(1, cfg.maxFps);
        minFps_ = std::clamp(cfg.minFps, 1, maxFps_);
        fps_ = maxFps_;
    }

    uint64_t bitrate() const { return bitrate_; }
    int fps() const { return fps_; }

    AdaptiveUpdate update(const Feedback& f, uint64_t nowUs) {
        AdaptiveUpdate result;
        result.oldBitrate = bitrate_;
        result.oldFps = fps_;
        result.bitrate = bitrate_;
        result.fps = fps_;
        if (f.windowMs == 0)
            return result;
        const uint64_t total = static_cast<uint64_t>(f.packetsReceived) + f.packetsLost;
        if (total < 10)
            return result;  // static screen: no useful bandwidth sample

        result.sampled = true;
        result.packetsReceived = f.packetsReceived;
        result.packetsLost = f.packetsLost;
        result.framesLost = f.framesLost;
        const double lossRatio = static_cast<double>(f.packetsLost) / static_cast<double>(total);
        const uint64_t rtt = f.rttUs ? f.rttUs : 20'000;
        const uint64_t oneWayUs = rtt / 2;
        const bool latencyValid = f.latencyUs != 0;
        result.lossRatio = lossRatio;
        result.rttUs = f.rttUs;
        result.oneWayUs = oneWayUs;
        result.latencyUs = f.latencyUs;
        result.latencyValid = latencyValid;
        // Initial keyframe repair is not a bandwidth sample: clock sync and
        // latency are not trustworthy yet. High packet loss still reacts below,
        // but frame-loss driven control waits for valid end-to-end latency.
        frameLossWindows_ = latencyValid && f.framesLost ? frameLossWindows_ + 1 : 0;
        const bool queueing = latencyValid && f.latencyUs > oneWayUs + 80'000;
        const bool severeQueueing = latencyValid && f.latencyUs > oneWayUs + 160'000;
        // Retransmission already absorbs isolated packet loss at a low latency
        // cost, especially on LAN/Wi-Fi. Treat loss as a strong bandwidth
        // signal only when it is extreme; otherwise trust queueing delay and
        // repeated unrecoverable frames, which are what the user can see.
        const bool repeatedFrameLoss = frameLossWindows_ >= 2;
        const bool congested = lossRatio > 0.08 || repeatedFrameLoss || queueing;
        const bool severe = lossRatio > 0.20 || severeQueueing || repeatedFrameLoss;
        result.queueing = queueing;
        result.severeQueueing = severeQueueing;
        result.repeatedFrameLoss = repeatedFrameLoss;
        result.congested = congested;
        result.severe = severe;

        if (congested) {
            stableWindows_ = 0;
            increaseWindows_ = 0;
            ++congestionWindows_;
            lastDecreaseUs_ = nowUs;
            bitrate_ = std::max(minBitrate_, bitrate_ * (severe ? 65 : 85) / 100);
            if ((severe || congestionWindows_ >= 3) && nowUs - lastFpsDownUs_ > 4'000'000) {
                fps_ = lowerFps(fps_);
                lastFpsDownUs_ = nowUs;
            }
        } else {
            congestionWindows_ = 0;
            ++stableWindows_;
            ++increaseWindows_;
            if (increaseWindows_ >= 4 && nowUs - lastDecreaseUs_ > 3'000'000) {
                bitrate_ = std::min(maxBitrate_, bitrate_ + std::max<uint64_t>(250'000, bitrate_ / 5));
                increaseWindows_ = 0;
            }
            if (stableWindows_ >= 10 && fps_ < maxFps_ && bitrate_ * 2 >= maxBitrate_) {
                fps_ = raiseFps(fps_);
                stableWindows_ = 0;
            }
        }
        result.bitrate = bitrate_;
        result.fps = fps_;
        result.bitrateChanged = bitrate_ != result.oldBitrate;
        result.fpsChanged = fps_ != result.oldFps;
        result.bitrateIncreased = bitrate_ > result.oldBitrate;
        result.fpsIncreased = fps_ > result.oldFps;
        return result;
    }

private:
    int lowerFps(int current) const { return lowerAdaptiveFps(current, minFps_); }
    int raiseFps(int current) const { return raiseAdaptiveFps(current, maxFps_); }

    uint64_t minBitrate_ = 1'000'000;
    uint64_t maxBitrate_ = 30'000'000;
    uint64_t bitrate_ = 8'000'000;
    int minFps_ = 30;
    int maxFps_ = 144;
    int fps_ = 144;
    unsigned stableWindows_ = 0;
    unsigned increaseWindows_ = 0;
    unsigned congestionWindows_ = 0;
    unsigned frameLossWindows_ = 0;
    uint64_t lastDecreaseUs_ = 0;
    uint64_t lastFpsDownUs_ = 0;
};

}  // namespace remoteflash
