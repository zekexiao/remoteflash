#include "remoteflash/reassembler.h"

#include <algorithm>
#include <cstring>

#include "video_fec.h"

namespace remoteflash {

namespace {

// Upper bound for one repair window. A round trip at high but usable RTT gets
// room to return; beyond this the request cannot complete in time and is not
// worth sending.
constexpr uint64_t kMaxRepairWindowUs = 500'000;
constexpr uint64_t kMinNackIntervalUs = 5'000;
// The pacer-aware stall allowance before expire() may discard a frame whose
// fragments are still arriving. The cap keeps a real loss bounded while
// covering observed slow-frame pacing and scheduling jitter.
constexpr uint64_t kMaxStallBudgetUs = 250'000;

uint64_t serializationGraceUs(uint64_t arrivalEmaUs) {
    return std::clamp<uint64_t>(arrivalEmaUs * 3 + 2'000, 15'000, 50'000);
}

uint64_t stallBudgetUs(uint64_t arrivalEmaUs, uint64_t frameTimeoutUs) {
    const uint64_t pacerBound = std::clamp<uint64_t>(arrivalEmaUs * 3 + 5'000, 15'000, kMaxStallBudgetUs);
    return std::max(frameTimeoutUs, pacerBound);
}

uint64_t nackIntervalUs(uint64_t rttUs) {
    // One request/response round trip plus a small scheduling margin.
    return std::max<uint64_t>(rttUs + std::max<uint64_t>(rttUs / 10, 2'000), kMinNackIntervalUs);
}

uint64_t repairWindowUs(uint64_t intervalUs) {
    return std::min<uint64_t>(kMaxRepairWindowUs, 4 * intervalUs + 2'000);
}

}  // namespace

void Reassembler::reset() {
    slots_.clear();
    needKey_ = true;
    headSinceUs_ = 0;
    gapSinceUs_ = 0;
}

void Reassembler::declareLoss() {
    slots_.clear();
    needKey_ = true;
    if (lastSeenFrameId_)
        ignoreThrough_ = std::max(ignoreThrough_.value_or(0), *lastSeenFrameId_);
    ++lossEvents_;
    headSinceUs_ = 0;
    gapSinceUs_ = 0;
}

void Reassembler::push(const VideoHeader& h, std::span<const uint8_t> payload, uint64_t nowUs,
                       std::vector<CompleteFrame>& out) {
    if (h.frameSize == 0 || h.frameSize > kMaxFrameSize)
        return;
    const size_t dataFrags = (static_cast<size_t>(h.frameSize) + kMaxVideoPayload - 1) / kMaxVideoPayload;

    const bool parity = isFecParity(h);
    const uint16_t groupSize = fecGroupSize(h);
    if (h.fragIndex >= h.fragCount)
        return;
    if (parity) {
        if (groupSize < kFecGroupMin || groupSize > kFecGroupMax || h.fragCount != fecParityCount(dataFrags, groupSize))
            return;
        const size_t start = static_cast<size_t>(h.fragIndex) * groupSize;
        if (start >= dataFrags)
            return;
        const size_t pxLen = std::min<size_t>(kMaxVideoPayload, h.frameSize - start * kMaxVideoPayload);
        if (payload.size() != pxLen)
            return;
    } else {
        const size_t off = static_cast<size_t>(h.fragIndex) * kMaxVideoPayload;
        if (h.fragCount != dataFrags || payload.size() != std::min(kMaxVideoPayload, h.frameSize - off))
            return;
    }

    if (lastDelivered_ && h.frameId <= *lastDelivered_)
        return;
    if (ignoreThrough_ && h.frameId <= *ignoreThrough_)
        return;
    if (needKey_ && h.type != FrameType::Key)
        return;
    if (!lastSeenFrameId_ || h.frameId > *lastSeenFrameId_)
        lastSeenFrameId_ = h.frameId;

    // Track a fully lost frame: frames beyond the next expected one arrive,
    // but the expected one itself never shows a single fragment.
    if (!needKey_ && lastDelivered_) {
        const uint32_t needed = *lastDelivered_ + 1;
        if (h.frameId == needed || slots_.count(needed))
            gapSinceUs_ = 0;
        else if (h.frameId > needed && gapSinceUs_ == 0)
            gapSinceUs_ = nowUs;
    }

    auto [it, inserted] = slots_.try_emplace(h.frameId);
    Slot& s = it->second;
    if (inserted) {
        s.meta = h;
        s.meta.fragCount = static_cast<uint16_t>(dataFrags);
        s.meta.reserved = 0;
        s.data.resize(h.frameSize);
        s.missing.assign((dataFrags + 7) / 8, 0xff);
        if (dataFrags % 8)
            s.missing.back() = static_cast<uint8_t>((1u << (dataFrags % 8)) - 1);
        s.lastFragmentUs = nowUs;
    } else if (s.meta.frameSize != h.frameSize || s.meta.type != h.type || s.meta.codec != h.codec) {
        return;
    }

    if (parity) {
        if (s.groupSize && s.groupSize != groupSize)
            return;
        s.groupSize = groupSize;
        const uint16_t receivedBefore = s.received;
        if (!tryRecover(s, h.fragIndex, payload))
            s.parity.try_emplace(h.fragIndex, payload.begin(), payload.end());
        // Only a parity fragment that actually recovered data is progress.
        // Stored or redundant parity (including a copy of a consumed parity
        // group) must not refresh the stall clock.
        if (s.received != receivedBefore)
            s.lastFragmentUs = nowUs;
    } else {
        if (!s.absent(h.fragIndex))
            return;
        // Only forward progress estimates serialization speed. Late
        // retransmits must not look like multi-millisecond fragment spacing.
        if (h.fragIndex > s.highestSeen && s.received && s.lastFragmentUs) {
            const uint64_t delta = nowUs - s.lastFragmentUs;
            if (delta < 100'000)
                s.arrivalEmaUs = s.arrivalEmaUs == 0 ? delta : (s.arrivalEmaUs * 7 + delta) / 8;
        }
        s.lastFragmentUs = nowUs;
        s.markReceived(h.fragIndex);
        std::memcpy(s.data.data() + static_cast<size_t>(h.fragIndex) * kMaxVideoPayload, payload.data(),
                    payload.size());

        // A reordered packet or retransmission can make earlier parity usable.
        if (!s.parity.empty()) {
            const auto group = static_cast<uint16_t>(h.fragIndex / s.groupSize);
            auto px = s.parity.find(group);
            if (px != s.parity.end() && tryRecover(s, group, px->second))
                s.parity.erase(px);
        }
    }

    if (s.complete())
        drain(out);
    else if (slots_.size() > kMaxSlots)
        declareLoss();
}

bool Reassembler::tryRecover(Slot& s, uint16_t group, std::span<const uint8_t> parity) {
    const size_t start = static_cast<size_t>(group) * s.groupSize;
    const size_t end = std::min<size_t>(start + s.groupSize, s.meta.fragCount);
    size_t hole = end;
    for (size_t i = start; i < end; ++i) {
        if (!s.absent(i))
            continue;
        if (hole != end)
            return false;
        hole = i;
    }
    if (hole == end)
        return true;

    const size_t off = hole * kMaxVideoPayload;
    auto dst = std::span(s.data).subspan(off, std::min(kMaxVideoPayload, s.data.size() - off));
    std::memcpy(dst.data(), parity.data(), dst.size());
    for (size_t i = start; i < end; ++i) {
        if (i != hole)
            xorVideoBytes(dst, std::span(s.data).subspan(i * kMaxVideoPayload));
    }
    s.markReceived(static_cast<uint16_t>(hole));
    return true;
}

void Reassembler::expire(uint64_t nowUs, uint64_t frameTimeoutUs) {
    // Only the frame that blocks the chain can expire: the ones behind it are
    // being repaired in parallel and their turn has not even come. The timeout
    // starts when a frame becomes the blocker. A large paced frame (especially
    // a key frame at a low bitrate) legitimately takes many milliseconds per
    // fragment to serialize, so the wait budget grows with the remaining
    // fragments instead of declaring loss mid-frame.
    auto head = slots_.end();
    if (needKey_) {
        head = std::find_if(slots_.begin(), slots_.end(), [](const auto& entry) {
            return !entry.second.complete() && entry.second.meta.type == FrameType::Key;
        });
    } else if (lastDelivered_) {
        const auto next = slots_.find(*lastDelivered_ + 1);
        if (next != slots_.end() && !next->second.complete())
            head = next;
    }

    if (head == slots_.end()) {
        headSinceUs_ = 0;
    } else {
        if (!headSinceUs_ || headId_ != head->first) {
            headId_ = head->first;
            headSinceUs_ = nowUs;
        }
        const auto& s = head->second;
        const bool newerFrameStarted = std::next(head) != slots_.end();
        // No data fragment yet (for example only FEC parity arrived) means
        // there is no valid hole bitmap and no confirmed middle loss.
        const bool confirmedMissing = newerFrameStarted || (s.received != 0 && s.received != s.highestSeen + 1);
        // A pacer's observed inter-fragment spacing may legitimately exceed
        // frameTimeoutUs; allow the same bounded serialization grace used by
        // NACK selection before calling the frame stalled.
        const uint64_t stallBudget = stallBudgetUs(s.arrivalEmaUs, frameTimeoutUs);
        const uint64_t waitBudgetUs = frameTimeoutUs + std::min<uint64_t>(s.arrivalEmaUs * s.meta.fragCount, 2'000'000);
        if (confirmedMissing) {
            if (s.repairUntilUs != 0) {
                // Confirmed repair has a fixed, RTT-derived window; recover at
                // its deadline without letting later fragments extend it.
                if (nowUs >= s.repairUntilUs) {
                    declareLoss();
                    return;
                }
            } else if (nowUs - headSinceUs_ > waitBudgetUs && nowUs - s.lastFragmentUs > stallBudget) {
                declareLoss();
                return;
            }
        } else if (s.speculativeUntilUs != 0) {
            // Speculative tail repair must not discard a frame still sending
            // fragments in order. Once its bounded window expires it can only
            // fail after a real stall; a later confirmation starts a fresh
            // confirmed-repair window in collectNacks().
            if (nowUs >= s.speculativeUntilUs && nowUs - s.lastFragmentUs > stallBudget) {
                declareLoss();
                return;
            }
        } else if (nowUs - headSinceUs_ > waitBudgetUs && nowUs - s.lastFragmentUs > stallBudget) {
            // A paced frame can outlast frameTimeoutUs when the bottleneck is
            // slower than the sender's pacer (or queueing adds latency). Do not
            // discard the blocking frame while its fragments are still arriving.
            declareLoss();
            return;
        }
    }
    // All fragments of the next frame lost: it can neither complete nor be
    // NACKed, only a key frame restarts the stream.
    if (gapSinceUs_ && nowUs - gapSinceUs_ > frameTimeoutUs)
        declareLoss();
}

void Reassembler::collectNacks(uint64_t nowUs, uint64_t rttUs, std::vector<NackRequest>& out) {
    // Every incomplete frame is repaired in parallel: at high loss rates most
    // frames miss a fragment, and repairing only the chain head would starve
    // the ones behind it.
    for (auto it = slots_.begin(); it != slots_.end(); ++it) {
        auto& [id, s] = *it;
        if (s.complete())
            continue;
        const uint64_t interval = nackIntervalUs(rttUs);
        // Fragments are paced, not sent atomically. Holes below the highest
        // received index are confirmed loss, because later fragments have
        // already passed through the sender. Missing tail fragments beyond it
        // may simply not have been sent yet; treat them as lost only once a
        // newer frame has started (which proves serialization finished) or
        // after a grace period derived from observed inter-fragment spacing.
        const bool newerFrameStarted = std::next(it) != slots_.end();
        // Parity-only slots have no received data and therefore no valid
        // confirmed-hole bitmap yet.
        const bool confirmedHole = s.received != 0 && s.received != s.highestSeen + 1;
        const bool confirmed = newerFrameStarted || confirmedHole;
        const bool tailMayBeLost =
            newerFrameStarted || nowUs - s.lastFragmentUs >= serializationGraceUs(s.arrivalEmaUs);

        if (confirmed) {
            // Confirmed repair gets one fixed RTT-derived window from its first
            // valid request. It is never extended by fragments or retries.
            if (s.repairUntilUs != 0 && nowUs >= s.repairUntilUs)
                continue;
            const bool firstConfirmed = s.repairUntilUs == 0;
            if (!firstConfirmed && s.lastNackUs != 0 && nowUs - s.lastNackUs < interval)
                continue;
            if (firstConfirmed)
                s.repairUntilUs = nowUs + repairWindowUs(interval);
            // A reply must still fit inside the capped window. An over-cap
            // RTT gets no futile request, but the frame still recovers at the
            // fixed deadline above.
            if (nowUs + interval > s.repairUntilUs)
                continue;
        } else {
            if (!tailMayBeLost)
                continue;
            // Speculative tail repair has its own bounded window so it cannot
            // consume the later confirmed-missing repair opportunity.
            if (s.speculativeUntilUs != 0 && nowUs >= s.speculativeUntilUs)
                continue;
            if (s.lastNackUs != 0 && nowUs - s.lastNackUs < interval)
                continue;
            if (s.speculativeUntilUs == 0)
                s.speculativeUntilUs = nowUs + repairWindowUs(interval);
            if (nowUs + interval > s.speculativeUntilUs)
                continue;
        }

        NackRequest req{id, s.meta.fragCount, s.missing};
        if (!tailMayBeLost) {
            const size_t byte = s.highestSeen / 8;
            req.bitmap[byte] &= static_cast<uint8_t>((1u << (s.highestSeen % 8)) - 1);
            std::fill(req.bitmap.begin() + byte + 1, req.bitmap.end(), 0);
        }
        s.lastNackUs = nowUs;
        out.push_back(std::move(req));
    }
}

void Reassembler::deliver(std::map<uint32_t, Slot>::iterator it, std::vector<CompleteFrame>& out) {
    Slot& s = it->second;
    out.push_back({s.meta.frameId, s.meta.type, s.meta.codec, s.meta.captureTsUs, std::move(s.data)});
    lastDelivered_ = s.meta.frameId;
    needKey_ = false;
    ignoreThrough_.reset();
    slots_.erase(slots_.begin(), std::next(it));
}

void Reassembler::drain(std::vector<CompleteFrame>& out) {
    for (;;) {
        // A complete key frame restarts the chain; prefer the newest one.
        auto key = slots_.end();
        for (auto it = slots_.begin(); it != slots_.end(); ++it)
            if (it->second.complete() && it->second.meta.type == FrameType::Key)
                key = it;
        if (key != slots_.end()) {
            deliver(key, out);
            continue;
        }
        if (!needKey_ && lastDelivered_) {
            auto next = slots_.find(*lastDelivered_ + 1);
            if (next != slots_.end() && next->second.complete()) {
                deliver(next, out);
                continue;
            }
        }
        break;
    }
}

}  // namespace remoteflash
