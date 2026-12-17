#pragma once

#include <atomic>
#include <cstdint>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "remoteflash/clipboard_file_bridge.h"
#include "remoteflash/protocol.h"
#include "remoteflash/win_file_clipboard.h"

// One remote clipboard version the host must write to the local clipboard.
struct IncomingClip {
    uint64_t sessionId = 0;
    uint64_t clock = 0;
    uint8_t mode = 0;  // remoteflash::ClipMode
    std::string data;  // UTF-8 text, PNG, encoded file list, or empty for Clear
    // Shared with the session's authorization epoch. The network thread clears
    // it when the clipboard permission or session goes away; the worker checks
    // it again right before touching the OS clipboard.
    std::shared_ptr<std::atomic<bool>> authorized;
    // Delayed content source for ClipMode::Files (client-sourced files pulled
    // through the host network thread only when the shell pastes).
    std::shared_ptr<remoteflash::ClipFileContentSource> fileSource;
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
    // Files copied locally: public descriptors (also encoded in data) and the
    // absolute local paths the host may serve after the client pastes.
    std::vector<remoteflash::ClipFileDesc> files;
    std::vector<std::string> filePaths;
    // Rich HTML accompanying a local Text copy (Windows HTML Format). Sent as
    // ClipMode::Html to peers that advertise kCapClipHtml; peers without that
    // capability receive the plain text in `data`.
    std::string html;
    bool operator==(const LocalClip& other) const {
        return mode == other.mode && data == other.data && files == other.files && html == other.html;
    }
};

struct ClipboardState {
    std::mutex m;
    std::deque<LocalClip> outgoing;         // local copies awaiting transmission
    std::deque<IncomingClip> incoming;      // remote versions awaiting local application
    std::deque<ClipApplyResult> results;    // completed remote applications
    LocalClip lastKnown{static_cast<uint8_t>(remoteflash::ClipMode::Clear), {}};
    // Network thread asks the clipboard thread to drop a remote file clipboard
    // (session ended or clipboard authorization was revoked).
    bool clearRemoteFiles = false;
    // Last version actually installed on the local clipboard.
    uint8_t appliedMode = static_cast<uint8_t>(remoteflash::ClipMode::Clear);
    uint64_t appliedSourceSessionId = 0;  // nonzero for a client-sourced file clipboard
    // Shared bridge for the currently installed client-sourced file clipboard;
    // the network thread pulls file contents through it on paste demand.
    std::shared_ptr<remoteflash::ClipFileBridge> activeFileBridge;
    uint64_t activeFileSessionId = 0;
    // Version bookkeeping for "paste the version I sent" (§5). A local copy
    // after the applied version invalidates it even when the text is equal.
    uint64_t appliedSessionId = 0;
    uint64_t appliedClock = 0;
    uint8_t appliedOrigin = 0;
    uint64_t appliedLocalGen = 0;
    uint64_t localGen = 0;
};

void clipboardThread(ClipboardState& clip);
