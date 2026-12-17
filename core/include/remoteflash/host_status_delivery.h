#pragma once
#include <optional>

#include "remoteflash/protocol.h"
#include "remoteflash/reliable.h"
#include "remoteflash/session_grant.h"

namespace remoteflash {
// Per-session state. Retry on every scheduling pass when the shared window is
// full, while retaining at most one unacknowledged status message.
struct HostStatusDelivery {
    uint64_t revision = 0;
    std::optional<uint32_t> messageId;

    bool ready(const ReliableTx& tx, uint64_t currentRevision) const {
        return currentRevision != 0 && currentRevision != revision && (!messageId || !tx.pending(*messageId));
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

// Eligibility for one session on a scheduling pass. Read-only status is
// available to every activated encrypted session, including viewing sessions
// with no input/clipboard permissions. Managed sessions still need an
// unexpired kGrantView lease.
struct HostStatusGate {
    bool hasPath = false;
    bool dropped = false;
    bool active = false;
    bool encrypted = false;
    bool managed = false;
    bool hasGrant = false;
    uint8_t grantPermissions = 0;
    uint64_t leaseDeadlineUs = 0;

    bool allowed(uint64_t nowUs) const {
        if (!hasPath || dropped || !active || !encrypted)
            return false;
        if (managed && !hasGrant)
            return false;
        if (hasGrant && (!(grantPermissions & kGrantView) || nowUs >= leaseDeadlineUs))
            return false;
        return true;
    }
};

// Caches the shared sampler snapshot at most once per second. Every
// housekeeping pass still retries the current revision against each session's
// reliable window, so a full window recovers on the next pass instead of
// waiting for another sample.
struct HostStatusPoller {
    uint64_t lastPollUs = 0;
    uint64_t revision = 0;
    HostStatusMsg sample{};

    bool due(uint64_t nowUs) const { return nowUs >= lastPollUs && nowUs - lastPollUs >= 1'000'000; }
    bool poll(uint64_t nowUs, uint64_t snapshotRevision, const HostStatusMsg& snapshotSample) {
        if (!due(nowUs))
            return false;
        lastPollUs = nowUs;
        revision = snapshotRevision;
        sample = snapshotSample;
        return true;
    }
};

// Builds one HostStatus for a session if its revision is deliverable. The
// caller checks HostStatusGate first.
inline bool queueHostStatus(HostStatusDelivery& delivery, ReliableTx& tx, uint64_t revision,
                            const HostStatusMsg& sample) {
    if (!delivery.ready(tx, revision))
        return false;
    uint8_t bytes[kHostStatusBodySize + 1];
    const size_t size = buildHostStatus(bytes, sample);
    if (!size)
        return false;
    return delivery.queue(tx, revision, {bytes, size});
}
}  // namespace remoteflash
