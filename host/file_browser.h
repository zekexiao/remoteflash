#pragma once

// Host side of the remote file browser: directory listings, file downloads
// and file operations.
//
// The browser owns the per-session state (one running listing, the download
// transfers) and never blocks the network loop for more than a few
// milliseconds: a listing is enumerated incrementally across housekeeping
// ticks, and a download only reads the next chunk when the reliable channel
// has room for it.
//
// The state is keyed by the host's session id rather than by the client's
// SessionOpen nonce: the nonce may be zero, and several unrelated clients
// then share it, while the session id is unique per connection.

#include <cstdint>
#include <filesystem>
#include <fstream>
#include <set>
#include <span>
#include <string>
#include <unordered_map>
#include <vector>

#include "remoteflash/protocol.h"

// How the browser reaches the client. The host owns the reliable channel and
// the browser only asks for bytes to be queued, which keeps the module
// testable without a transport.
class FileBrowserTransport {
public:
    virtual bool allowDownload(uint64_t) { return true; }
    virtual bool readyForData(size_t) { return true; }
    virtual ~FileBrowserTransport() = default;
    // Queues one reliable application message. False when the channel refuses
    // it (too many messages in flight, or the path is gone).
    virtual bool queueMessage(std::span<const uint8_t> msg) = 0;
    // Reliable messages still waiting for their acknowledgement.
    virtual size_t inFlight() const = 0;
};

// Largest file the host serves or accepts.
inline constexpr uint64_t kFileBrowserMaxBytes = 64ull * 1024 * 1024 * 1024;

// Reliable messages in flight before the browser stops sending. The channel
// itself allows eight; the browser keeps a wide margin so that control
// traffic (clipboard, input) still fits.
inline constexpr size_t kFileBrowserMaxInFlight = 4;

// Chunks of one download that may be unacknowledged at the same time.
inline constexpr size_t kFileBrowserMaxUnacked = 4;

// Wall clock budget for one enumeration step.
inline constexpr uint64_t kFileBrowserScanBudgetUs = 4000;

// Messages one session may hold back while the reliable channel is full.
inline constexpr size_t kFileBrowserMaxPending = 4;

// A download that neither sends nor is confirmed for this long is dropped.
inline constexpr uint64_t kFileBrowserTransferTtlUs = 60'000'000;

inline bool downloadStale(bool paused, uint64_t lastTouchedUs, uint64_t nowUs, bool budgetWaiting = false) {
    if (budgetWaiting)
        return false;
    // Pause retains the open handle for 30 minutes. Resume resets the deadline.
    // This bounds resources without changing ordinary pause/continue behavior.
    return nowUs - lastTouchedUs > (paused ? 30ull * 60 * 1'000'000 : kFileBrowserTransferTtlUs);
}

inline bool transferExpired(bool paused, uint64_t& touched, uint64_t now, bool waiting) {
    if (waiting && !paused)
        touched = now;
    return downloadStale(paused, touched, now, waiting && !paused);
}

// Bytes a listing page may spend on entries when the echoed path is
// `pathBytes` long. The whole message has to stay inside kDirListResultMax.
inline size_t dirPageEntryBudget(size_t pathBytes) {
    const size_t overhead = 1 + remoteflash::kDirListResultHeaderSize + pathBytes;
    if (overhead >= remoteflash::kDirListResultMax)
        return 0;
    return remoteflash::kDirListResultMax - overhead;
}

// Read-only preflight of a download request. The host asks the master for a
// quota decision using this size before any handle is opened or metadata/data
// is sent; onFileGet repeats the checks and supplies the actual answer.
struct FileGetInfo {
    remoteflash::FileGetStatus status = remoteflash::FileGetStatus::Failed;
    uint64_t fileSize = 0;
    uint32_t chunkCount = 0;
    uint32_t startChunk = 0;
    std::string name;
    std::string path;  // canonical host path actually inspected
    uint64_t remainingBytes() const {
        if (startChunk >= chunkCount)
            return 0;
        const uint64_t offset = static_cast<uint64_t>(startChunk) * remoteflash::kFileChunkSize;
        return fileSize > offset ? fileSize - offset : 0;
    }
    uint32_t remainingChunks() const { return startChunk >= chunkCount ? 0 : chunkCount - startChunk; }
};

class FileBrowser {
public:
    // --- client requests -------------------------------------------------
    // Each answer travels through the transport; the browser never writes to
    // the socket itself. An answer the channel refuses is kept per session
    // and sent again from pump(), ahead of anything newer.
    void onDirList(const remoteflash::DirListMsg& msg, uint64_t sessionId, FileBrowserTransport& tx);
    remoteflash::FileGetStatus onFileGet(const remoteflash::FileGetMsg& msg, uint64_t sessionId,
                                         FileBrowserTransport& tx);
    // Clipboard file copy (host local files -> client) uses the same download
    // pump and FileGetMeta/FileData/FileAck messages but the host chose the
    // path from its clipboard snapshot, so no client path is resolved here.
    remoteflash::FileGetStatus onClipFileGet(uint64_t sessionId, uint32_t transferId, const std::string& pathUtf8,
                                             uint64_t expectedSize, const std::string& displayName,
                                             FileBrowserTransport& tx);
    FileGetInfo inspectFileGet(const remoteflash::FileGetMsg& msg, FileBrowserTransport& tx);
    void onFileAck(const remoteflash::FileAckMsg& msg, uint64_t sessionId);
    void onFileCtl(const remoteflash::FileCtlMsg& msg, uint64_t sessionId);
    void onFileOp(const remoteflash::FileOpMsg& msg, uint64_t sessionId, FileBrowserTransport& tx);

    // --- refusals --------------------------------------------------------
    // The host answers a request it may not execute with an explicit denial
    // instead of staying silent, so the client can show the reason.
    void denyDirList(uint64_t sessionId, uint32_t requestId, FileBrowserTransport& tx);
    void denyFileGet(uint64_t sessionId, uint32_t transferId, FileBrowserTransport& tx);
    void denyFileOp(uint64_t sessionId, uint32_t requestId, FileBrowserTransport& tx);

    // --- loop pump -------------------------------------------------------
    // Advances one session's listing and downloads. Called from the host's
    // housekeeping pass; never blocks longer than a few milliseconds.
    void pump(uint64_t sessionId, FileBrowserTransport& tx);

    // --- lifecycle -------------------------------------------------------
    // Closes the download handles of one session and drops its listing.
    void closeSession(uint64_t sessionId);

    // --- introspection ---------------------------------------------------
    bool hasDownload(uint64_t sessionId, uint32_t transferId) const;
    bool isClipboardDownload(uint64_t sessionId, uint32_t transferId) const;
    size_t downloadCount(uint64_t sessionId) const;
    bool hasListing(uint64_t sessionId) const;
    size_t pendingCount(uint64_t sessionId) const;

private:
    // One directory listing. The iterator walks the directory across several
    // ticks; `rootNames` holds the drive letters of the Windows root view.
    struct Listing {
        uint64_t sessionId = 0;
        uint32_t requestId = 0;
        bool rootView = false;
        std::vector<std::string> rootNames;
        size_t rootIndex = 0;
        std::filesystem::path dir;
        std::string displayPath;
        std::filesystem::directory_iterator it;
        std::filesystem::directory_iterator end;
        bool exhausted = false;
    };

    // One download. The handle was opened as the session user, so the read
    // does not depend on the process token any more.
    struct Download {
        uint64_t sessionId = 0;
        uint32_t transferId = 0;
        std::filesystem::path path;
        std::string displayName;
        std::fstream in;
        uint64_t fileSize = 0;
        uint32_t chunkCount = 0;
        uint32_t startChunk = 0;
        uint32_t nextChunk = 0;
        uint32_t ackedPrefix = 0;
        std::set<uint32_t> outOfOrder;
        uint64_t lastTouchedUs = 0;
        uint64_t clipExpectedSize = 0;
        bool paused = false;
        bool failed = false;
        bool clipboard = false;  // content came from the clipboard permission, not file browsing

        // Chunks that were sent but not confirmed by the client.
        uint32_t unacked() const {
            const uint32_t sent = nextChunk - startChunk;
            const uint32_t acked = (ackedPrefix - startChunk) + static_cast<uint32_t>(outOfOrder.size());
            return sent > acked ? sent - acked : 0;
        }
    };

    enum class ChunkResult { Sent, Blocked, Failed, Complete };

    void pumpListing(uint64_t sessionId, FileBrowserTransport& tx);
    void pumpDownloads(uint64_t sessionId, FileBrowserTransport& tx);
    ChunkResult sendChunk(Download& d, FileBrowserTransport& tx);
    remoteflash::FileGetStatus prepareDownload(Download& d, remoteflash::FileGetMetaMsg* meta,
                                               const std::filesystem::path& path, uint32_t startChunk,
                                               bool requireExactSize, bool openHandle, FileBrowserTransport& tx);
    void eraseDownload(uint64_t sessionId, uint32_t transferId);
    void sendDirPage(uint64_t sessionId, uint32_t requestId, remoteflash::DirStatus status, const std::string& path,
                     std::vector<remoteflash::DirEntry>&& entries, bool last, FileBrowserTransport& tx);
    void sendFileMeta(uint64_t sessionId, const remoteflash::FileGetMetaMsg& meta, FileBrowserTransport& tx);
    void sendFileOpResult(uint64_t sessionId, uint32_t requestId, remoteflash::FileOpStatus status,
                          FileBrowserTransport& tx);
    // Queues one answer, or keeps it for the next tick when the channel is
    // full. Nothing is ever dropped silently.
    void queueOrStash(uint64_t sessionId, std::span<const uint8_t> msg, FileBrowserTransport& tx);
    // Sends what was kept back; false while something still waits, so the
    // caller does not overtake it with newer data.
    bool flushPending(uint64_t sessionId, FileBrowserTransport& tx);

    std::unordered_map<uint64_t, Listing> listings_;
    std::unordered_map<uint64_t, std::unordered_map<uint32_t, Download>> downloads_;
    std::unordered_map<uint64_t, std::vector<std::vector<uint8_t>>> pending_;
    std::vector<uint8_t> pageBuf_;
    std::vector<uint8_t> chunkBuf_;
};
