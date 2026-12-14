#pragma once

#include <atomic>
#include <cstdint>
#include <mutex>
#include <vector>

#include "remoteflash/protocol.h"

// Cross-thread host state. Per-client media requirements live in ClientState
// so the capture loop can aggregate across all active sessions under one lock.
struct HostSharedState {
    // run is the process-wide shutdown flag.
    std::atomic<bool> run{true};
    std::mutex disconnectMutex;
    std::vector<uint64_t> disconnectRequests;
};

extern HostSharedState g_shared;
