#pragma once
#include "remoteflash/reliable.h"

namespace remoteflash {
// Per-session state. Retry on every scheduling pass when the shared window is
// full, while retaining at most one unacknowledged status message.
struct HostStatusDelivery {
    uint64_t revision = 0;
    std::optional<uint32_t> messageId;

    bool ready(const ReliableTx& tx, uint64_t currentRevision) const {
        return currentRevision != 0 && currentRevision != revision &&
               (!messageId || !tx.pending(*messageId));
    }
    bool queue(ReliableTx& tx, uint64_t currentRevision, std::span<const uint8_t> bytes) {
        if (!ready(tx, currentRevision))
            return false;
        auto id = tx.queue(bytes);
        if (!id)
            return false;
        messageId = id;
        revision = currentRevision;
        return true;
    }
};
} // namespace remoteflash
