#pragma once

#include <atomic>
#include <cstdint>
#include <deque>
#include <memory>
#include <mutex>
#include <string>

#include "remoteflash/protocol.h"

// One remote clipboard version the host must write to the local clipboard.
struct IncomingClip {
    uint64_t sessionId = 0;
    uint64_t clock = 0;
    uint8_t mode = 0;  // remoteflash::ClipMode
    std::string data;  // UTF-8 text, PNG, or empty for Clear
    // Shared with the session's authorization epoch. The network thread clears
    // it when the clipboard permission or session goes away; the worker checks
    // it again right before touching the OS clipboard.
    std::shared_ptr<std::atomic<bool>> authorized;
};

// Result of applying one remote version; the network thread turns it into a
// ClipResult for the originating session and mirrors applied changes to other
// connected sessions.
struct ClipApplyResult {
    uint64_t sessionId = 0;
    uint64_t clock = 0;
    uint8_t status = 0;  // remoteflash::ClipStatus
    uint8_t mode = 0;    // remoteflash::ClipMode
    std::string data;
};

// Local clipboard changes, waiting for the network thread to assign a clock
// and publish them as ClipUpdate.
struct LocalClip {
    uint8_t mode = 0;  // remoteflash::ClipMode
    std::string data;
    bool operator==(const LocalClip&) const = default;
};

struct ClipboardState {
    std::mutex m;
    std::deque<LocalClip> outgoing;         // local copies awaiting transmission
    std::deque<IncomingClip> incoming;      // remote versions awaiting local application
    std::deque<ClipApplyResult> results;    // completed remote applications
    LocalClip lastKnown{static_cast<uint8_t>(remoteflash::ClipMode::Clear), {}};
    // Version bookkeeping for "paste the version I sent" (§5). A local copy
    // after the applied version invalidates it even when the text is equal.
    uint64_t appliedSessionId = 0;
    uint64_t appliedClock = 0;
    uint8_t appliedOrigin = 0;
    uint64_t appliedLocalGen = 0;
    uint64_t localGen = 0;
};

void clipboardThread(ClipboardState& clip);
