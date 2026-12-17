#pragma once

// State machines for host-side delivery and client-side tracking of
// FileVerifyResult. Kept header-only so the unit tests exercise the exact
// out-of-order and full-window cases without a network session.

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <deque>

namespace remoteflash {

// Client upload verification state. Host progress (all chunk FileResults)
// and the file-level verification result can arrive in either order: both
// are remembered independently and the upload finishes only once both hold.
struct UploadVerifyState {
    enum class Action : uint8_t { Pending, Finish, Fail };

    bool hashSent = false;
    bool verifiedOk = false;
    bool awaiting = false;
    bool finished = false;

    Action onResult(uint8_t status) {
        if (status != 0)
            return Action::Fail;
        verifiedOk = true;
        awaiting = false;
        return finished ? Action::Finish : Action::Pending;
    }

    Action onProgress(bool uploadFinished) {
        if (!uploadFinished)
            return Action::Pending;
        finished = true;
        if (!hashSent || verifiedOk) {
            awaiting = false;
            return Action::Finish;
        }
        awaiting = true;
        return Action::Pending;
    }

    void resetResult() {
        verifiedOk = false;
        awaiting = false;
        finished = false;
    }

    void reset() {
        hashSent = false;
        resetResult();
    }
};

// Host-side results waiting for room in the reliable window (8 messages).
// A repeated result for the same file coalesces to its latest status; the
// queue is bounded so a dead transfer cannot grow host state without limit.
class VerifyResultQueue {
public:
    struct Item {
        uint32_t fileId = 0;
        uint8_t status = 0;
    };
    static constexpr size_t kMax = 32;

    void push(uint32_t fileId, uint8_t status) {
        const auto it = std::find_if(items_.begin(), items_.end(),
                                     [fileId](const Item& item) { return item.fileId == fileId; });
        if (it != items_.end()) {
            it->status = status;
            return;
        }
        if (items_.size() >= kMax)
            items_.pop_front();
        items_.push_back({fileId, status});
    }

    bool empty() const { return items_.empty(); }
    size_t size() const { return items_.size(); }
    const Item& front() const { return items_.front(); }
    void pop_front() { items_.pop_front(); }
    void clear() { items_.clear(); }

private:
    std::deque<Item> items_;
};

}  // namespace remoteflash
