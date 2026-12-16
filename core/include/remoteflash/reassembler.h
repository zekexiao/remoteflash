#pragma once

#include <cstdint>
#include <map>
#include <optional>
#include <span>
#include <vector>

#include "remoteflash/protocol.h"

namespace remoteflash {

struct CompleteFrame {
    uint32_t frameId = 0;
    FrameType type = FrameType::Delta;
    Codec codec = Codec::Hevc;
    uint64_t captureTsUs = 0;
    std::vector<uint8_t> data;
};

// One bit per fragment of an incomplete frame; set means "missing, please resend".
struct NackRequest {
    uint32_t frameId = 0;
    uint16_t fragCount = 0;
    std::vector<uint8_t> bitmap;
};

// Rebuilds frames from fragments and only releases frames whose reference
// chain is intact: a key frame, or the direct successor of the last delivered
// frame.
//
// An incomplete frame is not given up on immediately when a later frame
// completes: fragments may still be retransmitted. It is declared lost only
// once it is older than the timeout passed to expire(). Until then the stream
// stalls at the last complete frame, which on a LAN is a few milliseconds.
// Timestamps are passed in so tests control the clock.
// Not thread-safe. Frame ids are assumed not to wrap within a session.
class Reassembler {
public:
    // Completed, decodable frames are appended to `out` in decode order.
    void push(const VideoHeader& h, std::span<const uint8_t> payload, uint64_t nowUs, std::vector<CompleteFrame>& out);

    // Gives up on incomplete frames that have been waiting longer than
    // frameTimeoutUs; afterwards only a key frame restarts the stream.
    void expire(uint64_t nowUs, uint64_t frameTimeoutUs);

    // Retransmission requests for the frames the stream is currently waiting
    // on. Repeated calls are rate limited per frame; pass the measured RTT
    // (0 before the first measurement).
    void collectNacks(uint64_t nowUs, uint64_t rttUs, std::vector<NackRequest>& out);

    // Drops all state; nothing is delivered until the next key frame.
    void reset();

    bool needKeyFrame() const { return needKey_; }
    std::optional<uint32_t> lastDelivered() const { return lastDelivered_; }
    uint64_t lossEvents() const { return lossEvents_; }

private:
    struct Slot {
        VideoHeader meta;
        std::vector<uint8_t> data;
        std::vector<uint8_t> missing;  // NACK wire bitmap, including the unseen tail
        uint16_t groupSize = 0;
        // Only groups still missing at least two fragments need storage.
        std::map<uint16_t, std::vector<uint8_t>> parity;
        uint16_t received = 0;
        uint64_t lastFragmentUs = 0;
        uint64_t arrivalEmaUs = 0;
        uint16_t highestSeen = 0;
        uint64_t lastNackUs = 0;
        uint64_t repairUntilUs = 0;
        bool complete() const { return received == meta.fragCount; }
        bool absent(size_t i) const { return (missing[i / 8] & (1u << (i % 8))) != 0; }
        void markReceived(uint16_t i) {
            missing[i / 8] &= static_cast<uint8_t>(~(1u << (i % 8)));
            highestSeen = std::max(highestSeen, i);
            ++received;
        }
    };

    // False when this group needs more data before it can be repaired.
    static bool tryRecover(Slot& s, uint16_t group, std::span<const uint8_t> parity);
    void deliver(std::map<uint32_t, Slot>::iterator it, std::vector<CompleteFrame>& out);
    void drain(std::vector<CompleteFrame>& out);
    void declareLoss();

    // Keep enough frames for the bounded retry window (up to 166 ms) at
    // 120 fps, with slack for frame pacing and network jitter.
    static constexpr size_t kMaxSlots = 24;

    std::map<uint32_t, Slot> slots_;
    std::optional<uint32_t> lastDelivered_;
    // Frames at or below this id belonged to a chain already declared lost.
    // Late retransmits of an old key frame must not resurrect a partial slot
    // and expire in a loop; only a newer key frame restarts the stream.
    std::optional<uint32_t> ignoreThrough_;
    std::optional<uint32_t> lastSeenFrameId_;
    bool needKey_ = true;
    uint64_t lossEvents_ = 0;
    uint64_t headSinceUs_ = 0;
    uint32_t headId_ = 0;
    uint64_t gapSinceUs_ = 0;
};

}  // namespace remoteflash
