#pragma once

#include <cstdint>
#include <optional>

#include "remoteflash/protocol.h"

namespace remoteflash {

// Orders host MediaInfo updates for one client candidate path epoch by the
// sender's reliable message id. Reliable UDP messages may complete out of
// order, so a MediaInfo that is older than the last applied/staged one must
// not overwrite mediaPolicyOptions. Message ids keep climbing per sender path
// across reliable resets, while a new SessionOpen reply starts a fresh epoch
// and discards MediaInfo ids at or below the reply's own id.
class MediaInfoOrder {
public:
    // A MediaInfo completed while this candidate is pending activation.
    // Returns true when it became the newest staged update.
    bool stage(uint32_t messageId, const MediaInfoMsg& msg) {
        if (messageId == 0 || (hasStaged_ && messageId <= stagedId_))
            return false;
        staged_ = msg;
        stagedId_ = messageId;
        hasStaged_ = true;
        return true;
    }

    // Starts an epoch at the SessionOpen reply's reliable message id.
    // Returns the staged MediaInfo belonging to this epoch for the client's
    // media info snapshot, if any. Staged updates from an older epoch are
    // dropped.
    std::optional<MediaInfoMsg> beginEpoch(uint32_t openMessageId) {
        lastMessageId_ = openMessageId;
        policyOptions_ = 0;
        std::optional<MediaInfoMsg> activation;
        if (hasStaged_ && stagedId_ > openMessageId) {
            activation = staged_;
            policyOptions_ = staged_.policyOptions;
            lastMessageId_ = stagedId_;
        }
        hasStaged_ = false;
        staged_ = {};
        stagedId_ = 0;
        return activation;
    }

    // Applies a MediaInfo on the active candidate. Returns true only for a
    // strictly newer message id; policyChanged reports whether the host's
    // policy options actually moved (for re-evaluating the effective allow).
    bool accept(uint32_t messageId, const MediaInfoMsg& msg, bool& policyChanged) {
        policyChanged = false;
        if (messageId == 0 || messageId <= lastMessageId_)
            return false;
        lastMessageId_ = messageId;
        policyChanged = policyOptions_ != msg.policyOptions;
        policyOptions_ = msg.policyOptions;
        return true;
    }

    uint8_t policyOptions() const { return policyOptions_; }
    uint32_t lastMessageId() const { return lastMessageId_; }

private:
    uint32_t lastMessageId_ = 0;
    uint8_t policyOptions_ = 0;
    bool hasStaged_ = false;
    MediaInfoMsg staged_{};
    uint32_t stagedId_ = 0;
};

}  // namespace remoteflash
