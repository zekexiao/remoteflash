#pragma once

// Shared state between an OLE clipboard file object (which runs on a
// clipboard/COM thread and blocks in GetData) and the session network thread
// that actually pulls each requested file through the reliable transfer path.
// It is platform neutral and bounded: a prompt opens one request per file
// index, the network side starts it once, and revocation wakes every waiter
// with failure.

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <memory>
#include <mutex>
#include <string>
#include <vector>

#include "remoteflash/protocol.h"
#include "remoteflash/win_file_clipboard.h"

namespace remoteflash {

class ClipFileBridge final : public ClipFileContentSource {
public:
    ClipFileBridge(uint64_t clock, std::shared_ptr<std::atomic<bool>> authToken,
                   std::vector<ClipFileDesc> descriptors)
        : clock_(clock), auth_(std::move(authToken)), descriptors_(std::move(descriptors)) {
        entries_.resize(descriptors_.size());
    }

    uint64_t clock() const { return clock_; }
    const std::vector<ClipFileDesc>& descriptors() const { return descriptors_; }

    bool authorized() const override {
        if (cancelled_.load(std::memory_order_relaxed))
            return false;
        return !auth_ || auth_->load(std::memory_order_relaxed);
    }

    // Called from the OLE GetData thread. Requests the file once and waits
    // until the network side stages it or the clipboard/session is revoked.
    bool acquire(uint32_t index, std::string& localPathUtf8) override {
        std::unique_lock lk(mutex_);
        if (index >= descriptors_.size() || descriptors_[index].isDirectory() || !authorized())
            return false;
        Entry& entry = entries_[index];
        if (entry.state == Entry::Idle) {
            entry.state = Entry::Requested;
            cv_.notify_all();
        }
        cv_.wait(lk, [&] {
            return entry.state == Entry::Done || entry.state == Entry::Failed || entry.state == Entry::Cancelled ||
                   cancelled_.load(std::memory_order_relaxed) || (auth_ && !auth_->load(std::memory_order_relaxed));
        });
        if (entry.state == Entry::Done && authorized() && !entry.path.empty()) {
            localPathUtf8 = entry.path;
            return true;
        }
        return false;
    }

    // Network side: picks the next file index the clipboard asked for. Marks
    // it Active with the network-chosen request id once a request was
    // accepted by the wire queue, so a full window retries without duplicating.
    bool nextPending(uint32_t& index) {
        std::lock_guard lk(mutex_);
        for (uint32_t i = 0; i < entries_.size(); ++i) {
            if (entries_[i].state == Entry::Requested) {
                index = i;
                return true;
            }
        }
        return false;
    }

    void markActive(uint32_t index, uint32_t requestId) {
        std::lock_guard lk(mutex_);
        if (index >= entries_.size())
            return;
        Entry& entry = entries_[index];
        if (entry.state == Entry::Requested) {
            entry.state = Entry::Active;
            entry.requestId = requestId;
        }
    }

    void complete(uint32_t index, const std::string& path) {
        {
            std::lock_guard lk(mutex_);
            if (index >= entries_.size())
                return;
            Entry& entry = entries_[index];
            entry.state = Entry::Done;
            entry.path = path;
        }
        cv_.notify_all();
    }

    void fail(uint32_t index) {
        {
            std::lock_guard lk(mutex_);
            if (index >= entries_.size())
                return;
            Entry& entry = entries_[index];
            if (entry.state != Entry::Done) {
                entry.state = Entry::Failed;
                entry.path.clear();
            }
        }
        cv_.notify_all();
    }

    void cancelAll() {
        {
            std::lock_guard lk(mutex_);
            cancelled_.store(true, std::memory_order_relaxed);
            for (auto& entry : entries_) {
                if (entry.state != Entry::Done) {
                    entry.state = Entry::Cancelled;
                    entry.path.clear();
                }
            }
        }
        cv_.notify_all();
    }

    // Network side can cancel a single failed request without killing the
    // clipboard list if the user may retry pasting another file.
    void releaseRequest(uint32_t index) {
        std::lock_guard lk(mutex_);
        if (index >= entries_.size())
            return;
        Entry& entry = entries_[index];
        if (entry.state == Entry::Active) {
            entry.state = Entry::Idle;
            entry.requestId = 0;
        }
    }

    void clearDone() {
        std::lock_guard lk(mutex_);
        for (auto& entry : entries_)
            if (entry.state == Entry::Done) {
                entry.state = Entry::Idle;
                entry.path.clear();
            }
    }

private:
    struct Entry {
        enum State : uint8_t { Idle, Requested, Active, Done, Failed, Cancelled };
        State state = Idle;
        uint32_t requestId = 0;
        std::string path;
    };

    uint64_t clock_ = 0;
    std::shared_ptr<std::atomic<bool>> auth_;
    std::vector<ClipFileDesc> descriptors_;
    std::vector<Entry> entries_;
    mutable std::mutex mutex_;
    std::condition_variable cv_;
    std::atomic<bool> cancelled_{false};
};

}  // namespace remoteflash
