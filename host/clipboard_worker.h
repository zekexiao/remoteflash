#pragma once

#include <atomic>
#include <cstddef>
#include <utility>

#include "clipboard_sync.h"
#include "remoteflash/session_state.h"

template <typename Clipboard>
void runClipboardWorker(ClipboardState& clip, Clipboard& board, const std::atomic<bool>& run, size_t resultLimit) {
    using namespace remoteflash;
    while (run) {
        bool clearFiles = false;
        {
            std::lock_guard lk(clip.m);
            clearFiles = std::exchange(clip.clearRemoteFiles, false);
        }
        if (clearFiles)
            board.clearRemoteFiles();

        // Apply remote versions before polling for local changes.
        for (;;) {
            IncomingClip item;
            {
                std::lock_guard lk(clip.m);
                if (clip.incoming.empty())
                    break;
                item = std::move(clip.incoming.front());
                clip.incoming.pop_front();
            }
            const bool authorized = !item.authorized || item.authorized->load(std::memory_order_relaxed);
            const bool applied =
                authorized && (item.mode == static_cast<uint8_t>(ClipMode::Clear)
                                   ? board.clear()
                                   : board.write(item.mode, item.data, item.fileSource));
            if (authorized)
                board.remoteHandled();

            std::lock_guard lk(clip.m);
            if (applied) {
                clip.lastKnown = {item.mode, item.data};
                clip.appliedSessionId = item.sessionId;
                clip.appliedClock = item.clock;
                clip.appliedOrigin = ClipOrigin::Client;
                clip.appliedLocalGen = clip.localGen;
                clip.appliedMode = item.mode;
                clip.appliedSourceSessionId =
                    item.mode == static_cast<uint8_t>(ClipMode::Files) ? item.sessionId : 0;
                if (item.mode == static_cast<uint8_t>(ClipMode::Files)) {
                    clip.activeFileBridge = std::dynamic_pointer_cast<ClipFileBridge>(item.fileSource);
                    clip.activeFileSessionId = clip.activeFileBridge ? item.sessionId : 0;
                } else {
                    if (clip.activeFileBridge)
                        clip.activeFileBridge->cancelAll();
                    clip.activeFileBridge.reset();
                    clip.activeFileSessionId = 0;
                }
            }
            const auto status = static_cast<uint8_t>(!authorized ? ClipStatus::Denied
                                                     : applied   ? ClipStatus::Applied
                                                                 : ClipStatus::Failed);
            clip.results.push_back({item.sessionId, item.clock, status, item.mode, std::move(item.data)});
            while (clip.results.size() > resultLimit)
                clip.results.pop_front();
        }

        if (auto local = board.pollLocalChange()) {
            std::lock_guard lk(clip.m);
            // A local clipboard change invalidates the paste clock even
            // when the content matches and there is nothing to send back.
            ++clip.localGen;
            if (local->mode != 0) {
                clip.appliedMode = local->mode;
                clip.appliedSourceSessionId = 0;
                if (clip.activeFileBridge) {
                    clip.activeFileBridge->cancelAll();
                    clip.activeFileBridge.reset();
                    clip.activeFileSessionId = 0;
                }
            }
            if (local->mode != 0 && *local != clip.lastKnown) {
                clip.lastKnown = *local;
                std::erase_if(clip.outgoing,
                              [](const auto& queued) { return queued.mode == static_cast<uint8_t>(ClipMode::Png); });
                clip.outgoing.push_back(std::move(*local));
                while (clip.outgoing.size() > 4)
                    clip.outgoing.pop_front();
            }
        }
        board.finishPoll();
    }
}
