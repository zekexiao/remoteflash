#pragma once
#include <cstdint>
#include <optional>

#include "remoteflash/protocol.h"

namespace remoteflash {

// Client-side storage for the last HostStatus sample. Expiry uses the local
// receive clock (hostStatusFresh); explicit clear is used when the session
// ends, reconnects, resets its epoch or changes path.
inline void storeHostStatus(std::optional<HostStatusMsg>& status, uint64_t& receivedUs, const HostStatusMsg& value,
                            uint64_t nowUs) {
    status = value;
    receivedUs = nowUs;
}

inline void clearHostStatus(std::optional<HostStatusMsg>& status, uint64_t& receivedUs) {
    status.reset();
    receivedUs = 0;
}

inline std::optional<HostStatusMsg> freshHostStatus(const std::optional<HostStatusMsg>& status, uint64_t receivedUs,
                                                    uint64_t nowUs) {
    if (!hostStatusFresh(receivedUs, nowUs))
        return std::nullopt;
    return status;
}

}  // namespace remoteflash
