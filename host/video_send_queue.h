#pragma once

#include <algorithm>
#include <cstdint>
#include <deque>
#include <optional>
#include <utility>
#include <vector>

#include "remoteflash/protocol.h"

namespace remoteflash::host {

// A frame may wait in the send queue at most this long before its delta
// chain is treated as stale. 150 ms stays below the adaptive controller's
// 160 ms severe-queueing threshold (leaving room for network and decode), is
// a time budget rather than a small frame count so high-refresh streams
// (about 21 frames at 144 Hz) are not spuriously expired, and still leaves
// room for an isolated large frame to serialize. Key frames are exempt and
// rebase the chain behind them so recovery cannot cascade into key-frame
// churn.
inline constexpr uint64_t kVideoQueueDelayBudgetUs = 150'000;

inline constexpr size_t kMaxPendingVideoFrames = 64;

inline bool videoFrameExpired(uint64_t enqueuedUs, uint64_t nowUs, uint64_t budgetUs = kVideoQueueDelayBudgetUs) {
    return nowUs > enqueuedUs && nowUs - enqueuedUs > budgetUs;
}

inline constexpr uint64_t kKeyFrameCooldownUs = 400'000;

// Coalesces key-frame requests and enforces the production cooldown without
// losing a pending request. A request arriving during the cooldown stays
// pending (also for a static screen, whose capture timeout keeps retrying);
// an outstanding queued/in-flight key also defers production instead of
// replacing it with a second large frame.
class KeyFrameRequest {
public:
    bool pending() const { return pending_; }
    bool forced() const { return forced_; }

    void request(bool force = false) {
        pending_ = true;
        forced_ |= force;
    }

    // A naturally produced key (for example the first frame of a reopened
    // encoder, or a slow encode finishing later) satisfies any pending request
    // and moves the cooldown origin to its actual enqueue time.
    void produced(uint64_t nowUs) {
        pending_ = false;
        forced_ = false;
        lastProducedUs_ = nowUs;
    }

    bool ready(uint64_t nowUs, uint64_t lastReinitUs, bool outstandingKey, bool bypassCooldown) const {
        if (!pending_ || outstandingKey)
            return false;
        if (bypassCooldown)
            return true;
        const uint64_t ref = std::max(lastProducedUs_, lastReinitUs);
        return ref == 0 || (nowUs >= ref && nowUs - ref >= kKeyFrameCooldownUs);
    }

    bool consume(uint64_t nowUs, uint64_t lastReinitUs, bool outstandingKey, bool bypassCooldown) {
        if (!ready(nowUs, lastReinitUs, outstandingKey, bypassCooldown))
            return false;
        pending_ = false;
        forced_ = false;
        lastProducedUs_ = nowUs;
        return true;
    }

    uint64_t lastProducedUs() const { return lastProducedUs_; }

private:
    bool pending_ = false;
    bool forced_ = false;
    uint64_t lastProducedUs_ = 0;
};

// Metadata policy for the paced video send queue. The caller owns the lock
// and the transport payload; Frame only needs:
//   FrameInfo info;   // frameId and type
//   uint64_t enqueuedUs;
//
// A fresh key frame may follow still-sendable deltas from the previous chain;
// no second key is queued while one is already waiting or in flight. A stale
// delta at the front drops the chain before any queued key (or the whole
// waiting chain when no key follows) and blocks new deltas until a key frame
// is enqueued again.
template <class Frame>
class VideoSendQueue {
public:
    struct PushResult {
        bool queued = false;
        bool requestKey = false;
        std::vector<uint32_t> droppedIds;
    };

    struct PopResult {
        std::optional<Frame> frame;
        bool requestKey = false;
        std::vector<uint32_t> droppedIds;
    };

    bool empty() const { return frames_.empty(); }
    size_t size() const { return frames_.size(); }
    bool chainBroken() const { return dropUntilKey_; }
    bool keyInFlight() const { return keyInFlight_; }
    bool outstandingKey() const {
        if (keyInFlight_)
            return true;
        return std::any_of(frames_.begin(), frames_.end(), [](const Frame& f) { return isKey(f); });
    }

    void markChainBroken() { dropUntilKey_ = true; }

    void clear() { frames_.clear(); }

    // Admits a delta before its payload is copied into the retransmit store.
    // Returns queued=true when the caller may build and pushAdmittedDelta it.
    PushResult admitDelta(uint64_t nowUs, uint64_t budgetUs = kVideoQueueDelayBudgetUs) {
        PushResult result;
        if (dropUntilKey_)
            return result;
        const PruneResult pruned = pruneStale(nowUs, budgetUs);
        result.droppedIds = pruned.droppedIds;
        result.requestKey = pruned.requestKey;
        if (pruned.chainBroken)
            return result;
        if (frames_.size() >= kMaxPendingVideoFrames) {
            dropUntilKey_ = true;
            result.requestKey = true;
            return result;
        }
        result.queued = true;
        return result;
    }

    bool pushAdmittedDelta(Frame&& frame) {
        if (dropUntilKey_ || frames_.size() >= kMaxPendingVideoFrames)
            return false;
        frames_.push_back(std::move(frame));
        return true;
    }

    PushResult pushDelta(Frame&& frame, uint64_t nowUs, uint64_t budgetUs = kVideoQueueDelayBudgetUs) {
        PushResult result = admitDelta(nowUs, budgetUs);
        if (result.queued && !pushAdmittedDelta(std::move(frame)))
            result.queued = false;
        return result;
    }

    // A new key restarts the encoder chain. Keep the still-fresh delta prefix
    // ahead of it so a long previous key or a capacity gap does not throw away
    // frames that are still decodable and in budget; stale prefixes are
    // dropped. Any older queued key and the delta chain depending on it are
    // superseded by the new root.
    PushResult pushKey(Frame&& frame, uint64_t nowUs, uint64_t budgetUs = kVideoQueueDelayBudgetUs) {
        PushResult result;
        auto existingKey = std::find_if(frames_.begin(), frames_.end(), [](const Frame& f) { return isKey(f); });
        if (existingKey != frames_.end()) {
            for (auto it = existingKey; it != frames_.end(); ++it)
                result.droppedIds.push_back(it->info.frameId);
            frames_.erase(existingKey, frames_.end());
        }
        if (!frames_.empty() && videoFrameExpired(frames_.front().enqueuedUs, nowUs, budgetUs)) {
            for (const auto& queued : frames_)
                result.droppedIds.push_back(queued.info.frameId);
            frames_.clear();
        }
        // The queue keeps its hard bound. Dropping the last old delta leaves
        // a gap immediately before the independent new key while the earlier
        // prefix stays decodable.
        while (frames_.size() >= kMaxPendingVideoFrames) {
            result.droppedIds.push_back(frames_.back().info.frameId);
            frames_.pop_back();
        }
        dropUntilKey_ = false;
        frames_.push_back(std::move(frame));
        result.queued = true;
        return result;
    }

    // Abandons every waiting frame after a frame failed to packetize and
    // breaks the chain until a new key frame restarts it.
    std::vector<uint32_t> abandonChain() {
        std::vector<uint32_t> ids;
        for (const auto& queued : frames_)
            ids.push_back(queued.info.frameId);
        frames_.clear();
        dropUntilKey_ = true;
        return ids;
    }

    PopResult pop(uint64_t nowUs, uint64_t budgetUs = kVideoQueueDelayBudgetUs) {
        PopResult result;
        if (frames_.empty())
            return result;
        PruneResult pruned = pruneStale(nowUs, budgetUs);
        result.requestKey = pruned.requestKey;
        result.droppedIds = std::move(pruned.droppedIds);
        if (frames_.empty())
            return result;
        result.frame.emplace(std::move(frames_.front()));
        frames_.pop_front();
        if (isKey(*result.frame))
            keyInFlight_ = true;
        return result;
    }

    // Called by the sender after a popped frame either finished or was
    // aborted by a generation change. A completed key frame restarts the
    // freshness budget for the delta chain queued behind it: those frames
    // waited for the key's own pacing, which is unavoidable and must not
    // immediately expire them into another key request.
    void finishFrame(bool key, bool completed, uint64_t nowUs) {
        if (!key)
            return;
        keyInFlight_ = false;
        if (!completed || frames_.empty() || isKey(frames_.front()))
            return;
        for (auto& frame : frames_)
            frame.enqueuedUs = nowUs;
    }

private:
    struct PruneResult {
        bool chainBroken = false;
        bool requestKey = false;
        std::vector<uint32_t> droppedIds;
    };

    template <class F>
    static bool isKey(const F& frame) {
        return frame.info.type == FrameType::Key;
    }

    PruneResult pruneStale(uint64_t nowUs, uint64_t budgetUs) {
        PruneResult result;
        if (keyInFlight_ || frames_.empty() || isKey(frames_.front()))
            return result;
        if (!videoFrameExpired(frames_.front().enqueuedUs, nowUs, budgetUs))
            return result;

        // A key queued behind an old chain is a new root; discard only the
        // stale prefix before it, which needs no new key request.
        auto key = std::find_if(frames_.begin(), frames_.end(), [](const Frame& f) { return isKey(f); });
        if (key != frames_.end()) {
            for (auto it = frames_.begin(); it != key; ++it)
                result.droppedIds.push_back(it->info.frameId);
            frames_.erase(frames_.begin(), key);
            return result;
        }

        for (const auto& frame : frames_)
            result.droppedIds.push_back(frame.info.frameId);
        frames_.clear();
        dropUntilKey_ = true;
        result.chainBroken = true;
        result.requestKey = true;
        return result;
    }

    std::deque<Frame> frames_;
    bool dropUntilKey_ = false;
    bool keyInFlight_ = false;
};

}  // namespace remoteflash::host
