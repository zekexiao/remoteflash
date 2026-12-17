#pragma once

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>

// Per-path network quality, shared by the client (which decides) and the host
// (which only reports counters). The estimator is deliberately small and
// deterministic: Ping/Pong samples give RTT, jitter and heartbeat loss; the
// active path additionally feeds media loss from the video sequence gaps.
//
// The score is 0..1000 (higher is better) and is meant to be compared between
// live paths of one session. Choosing a path needs hysteresis on top of it -
// see PathChoice below - so a noisy sample never causes a switch.
namespace remoteflash {

// One path's smoothed state. Single-threaded; lives with the candidate path.
class PathQuality {
public:
    // A Ping whose Pong never arrives is only declared lost after this long;
    // on a slow satellite link a 2 s round trip is still a valid answer.
    inline static constexpr uint64_t kPingTimeoutUs = 2'000'000;
    inline static constexpr size_t kMaxOutstanding = 8;

    // `nowUs` must be monotonic (the session clock).
    void notePingSent(uint32_t seq, uint64_t nowUs) {
        // Drop the oldest outstanding mark: it is already past the timeout and
        // tick() would count it on its next pass. Losing the mark here keeps
        // the ring bounded without inventing a second loss sample.
        if (outCount_ == kMaxOutstanding) {
            for (size_t i = 0; i + 1 < outCount_; ++i)
                out_[i] = out_[i + 1];
            --outCount_;
        }
        out_[outCount_++] = {seq, nowUs};
        ++sent_;
    }

    // Matches a Pong by the seq our Ping carried. Returns false for an unknown
    // or already-expired seq (a late duplicate must not move the estimate).
    bool notePong(uint32_t seq, uint64_t rttUs, uint64_t nowUs) {
        for (size_t i = 0; i < outCount_; ++i) {
            if (out_[i].seq != seq)
                continue;
            out_[i] = out_[outCount_ - 1];
            --outCount_;
            return applyPong(rttUs, nowUs);
        }
        return false;
    }

    // Heartbeat outcomes: every completed exchange is 0, every expiry is 1000.
    void tick(uint64_t nowUs) {
        now_ = nowUs;
        bool expiredAny = false;
        for (size_t i = 0; i < outCount_;) {
            if (nowUs - out_[i].sentUs < kPingTimeoutUs) {
                ++i;
                continue;
            }
            for (size_t j = i; j + 1 < outCount_; ++j)
                out_[j] = out_[j + 1];
            --outCount_;
            ++expired_;
            expiredAny = true;
        }
        if (expiredAny)
            loss_ = (loss_ * 7 + 1000) / 8;  // EWMA over roughly eight samples
        if (lastPongUs_ != 0 && nowUs - lastPongUs_ > kNoPongUs && !noPong_)
            noPong_ = true;  // the path stopped answering entirely
        updateScore();
    }

    // Active-path media loss from the video sequence gaps (packets) or
    // reassembler loss events (frames). Ignored on standby paths.
    void noteMediaLoss(uint32_t lost, uint32_t received) {
        const uint32_t total = lost + received;
        if (total < 10)
            return;
        const uint32_t sample =
            static_cast<uint32_t>(std::min<uint64_t>(1000, static_cast<uint64_t>(lost) * 1000 / total));
        mediaLoss_ = mediaValid_ ? (mediaLoss_ * 3 + sample) / 4 : sample;
        mediaValid_ = true;
        updateScore();
    }

    // Control-record counters from one Ping/Pong exchange: the client's sent
    // total versus the host's received total (client->host) and the host's
    // sent total versus the client's received total (host->client). A few
    // records are always in flight, so only the excess over that allowance is
    // treated as loss. This catches one-direction loss the heartbeat misses.
    void noteCounters(uint32_t clientTx, uint32_t hostRx, uint32_t hostTx, uint32_t clientRx) {
        const auto directional = [](uint32_t sent, uint32_t received) -> uint32_t {
            if (sent < 20 || received > sent)
                return 0;
            const uint32_t missing = std::max<uint32_t>(sent - received, 2) - 2;
            return static_cast<uint32_t>(std::min<uint64_t>(1000, static_cast<uint64_t>(missing) * 1000 / sent));
        };
        const uint32_t sample = std::max(directional(clientTx, hostRx), directional(hostTx, clientRx));
        counterLoss_ = countersValid_ ? (counterLoss_ * 3 + sample) / 4 : sample;
        countersValid_ = true;
        updateScore();
    }

    uint64_t srttUs() const { return srttUs_; }
    uint64_t jitterUs() const { return rttVarUs_; }
    uint32_t pingLossPermille() const { return static_cast<uint32_t>(loss_); }
    uint32_t lossPermille() const {
        uint32_t effective = static_cast<uint32_t>(std::min<double>(loss_, 1000.0));
        if (mediaValid_)
            effective = std::max(effective, mediaLoss_);
        if (countersValid_)
            effective = std::max(effective, counterLoss_);
        return effective;
    }
    int score() const { return score_; }
    uint64_t lastPongUs() const { return lastPongUs_; }
    uint32_t pongCount() const { return pongs_; }

    // Usable means "has recent, non-catastrophic evidence". A path that has
    // not answered recently cannot be trusted even if its last score was good.
    bool usable(uint64_t nowUs) const {
        if (pongs_ < 2)
            return false;
        if (lastPongUs_ == 0 || nowUs - lastPongUs_ > kNoPongUs)
            return false;
        return loss_ < 600;  // more than 60% heartbeat loss is not a path
    }

private:
    struct Mark {
        uint32_t seq = 0;
        uint64_t sentUs = 0;
    };

    bool applyPong(uint64_t rttUs, uint64_t nowUs) {
        ++pongs_;
        lastPongUs_ = nowUs;
        noPong_ = false;
        if (srttUs_ == 0) {
            srttUs_ = rttUs;
            rttVarUs_ = 0;
        } else {
            const uint64_t delta = rttUs > srttUs_ ? rttUs - srttUs_ : srttUs_ - rttUs;
            rttVarUs_ = (rttVarUs_ * 3 + delta) / 4;
            srttUs_ = (srttUs_ * 7 + rttUs) / 8;
        }
        loss_ = (loss_ * 7) / 8;
        updateScore();
        return true;
    }

    void updateScore() const {
        if (pongs_ == 0) {
            score_ = 0;
            return;
        }
        // Latency: free up to 20 ms, then linear to 300 points at 620 ms.
        const uint64_t overMs = srttUs_ > 20'000 ? (srttUs_ - 20'000) / 1000 : 0;
        const int rttPenalty = static_cast<int>(std::min<uint64_t>(300, overMs / 2));
        // Jitter: 0 at 3 ms, saturating at 150 points.
        const uint64_t jitterMs = rttVarUs_ / 1000;
        const int jitterPenalty = static_cast<int>(std::min<uint64_t>(150, jitterMs > 3 ? jitterMs - 3 : 0));
        // Loss: 2 points per permille (0.1%), capped at 600. The heartbeat
        // term dominates on a standby path; media loss on the live one.
        const uint32_t effective = lossPermille();
        const int lossPenalty = static_cast<int>(std::min<uint64_t>(600, static_cast<uint64_t>(effective) * 2 / 1));
        int s = 1000 - rttPenalty - jitterPenalty - lossPenalty;
        if (noPong_)
            s = 0;
        score_ = std::clamp(s, 0, 1000);
    }

    static constexpr uint64_t kNoPongUs = 3'000'000;

    std::array<Mark, kMaxOutstanding> out_{};
    size_t outCount_ = 0;
    uint32_t sent_ = 0;
    uint32_t pongs_ = 0;
    uint32_t expired_ = 0;
    uint64_t srttUs_ = 0;
    uint64_t rttVarUs_ = 0;
    uint64_t lastPongUs_ = 0;
    uint64_t now_ = 0;
    uint32_t mediaLoss_ = 0;
    uint32_t counterLoss_ = 0;
    double loss_ = 0;
    bool mediaValid_ = false;
    bool countersValid_ = false;
    bool noPong_ = false;
    mutable int score_ = 0;
};

// Static preference for otherwise equal measurements: a punched direct path
// skips the forwarder, a TCP path hides loss but pays head-of-line blocking.
inline int rankedPathScore(int quality, bool directUdp, bool tcp) {
    return quality + (directUdp ? 10 : 0) - (tcp ? 25 : 0);
}

// Hysteresis for switching between live paths. A challenger must beat the
// current path by a margin and hold that lead for a while; a path that stopped
// being usable is replaced immediately.
struct PathChoice {
    inline static constexpr int kSwitchMargin = 60;
    inline static constexpr uint64_t kStableUs = 2'000'000;
    inline static constexpr uint64_t kCooldownUs = 8'000'000;

    static bool challengerWins(int challenger, int current, bool currentUsable) {
        return !currentUsable || challenger >= current + kSwitchMargin;
    }
};

}  // namespace remoteflash
