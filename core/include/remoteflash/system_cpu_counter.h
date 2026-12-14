#pragma once
#include <cstdint>
#include <optional>

namespace remoteflash {
// First observation, counter rollback, and zero deltas have no CPU value.
class SystemCpuCounter {
public:
    std::optional<uint16_t> update(uint64_t total, uint64_t idle) {
        std::optional<uint16_t> result;
        if (previous_ && total > total_ && idle >= idle_ && idle - idle_ <= total - total_) {
            const auto delta = total - total_;
            result = static_cast<uint16_t>(10000.0L * (delta - (idle - idle_)) / delta);
        }
        previous_ = true;
        total_ = total;
        idle_ = idle;
        return result;
    }
    void reset() { previous_ = false; }

private:
    bool previous_ = false;
    uint64_t total_ = 0, idle_ = 0;
};
} // namespace remoteflash
