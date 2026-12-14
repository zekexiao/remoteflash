#pragma once

#include <deque>
#include <span>
#include <utility>

#include "remoteflash/reassembler.h"

namespace remoteflash::detail {

inline bool queueDecodeBatch(std::deque<CompleteFrame>& queue, std::span<CompleteFrame> batch) {
    // A repair can release several reference-dependent frames at once.
    // Only frames already waiting count as decoder backlog.
    constexpr size_t kMaxBacklog = 3;
    if (queue.size() >= kMaxBacklog) {
        queue.clear();
        return false;
    }
    for (auto& frame : batch)
        queue.push_back(std::move(frame));
    return true;
}

}  // namespace remoteflash::detail
