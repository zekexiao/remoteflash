#include "file_browser.h"

#include <algorithm>
#include <chrono>

#ifdef __linux__
#include <cerrno>
#include <cstdio>
#include <cstring>
#include <fcntl.h>
#include <sys/syscall.h>
#include <unistd.h>
#ifndef RENAME_NOREPLACE
#define RENAME_NOREPLACE (1u << 0)
#endif
#endif
#ifdef __APPLE__
#include <cerrno>
#include <cstdio>
#ifndef RENAME_EXCL
#define RENAME_EXCL 0x00000004
#endif
#endif

#include "file_access.h"
#include "remoteflash/clock.h"
#include "remoteflash/log.h"

using namespace remoteflash;

namespace {

// Seconds since the Unix epoch of a filesystem timestamp. The epoch of
// file_time_type is implementation defined, so the value is derived from
// "now" instead of assuming a fixed base.
uint64_t toUnixSeconds(std::filesystem::file_time_type ft) {
    const auto delta = ft - std::filesystem::file_time_type::clock::now();
    const auto now = std::chrono::system_clock::now();
    const auto secs = std::chrono::duration_cast<std::chrono::seconds>(now.time_since_epoch()).count() +
                      std::chrono::duration_cast<std::chrono::seconds>(delta).count();
    return secs > 0 ? static_cast<uint64_t>(secs) : 0;
}

// The kind of an entry as the client sees it. Symbolic links are reported as
// links and never followed, so a link into a directory the client may not
// read does not turn into a directory listing.
uint8_t entryType(const std::filesystem::file_status& status) {
    switch (status.type()) {
    case std::filesystem::file_type::symlink: return static_cast<uint8_t>(DirEntryType::Symlink);
    case std::filesystem::file_type::directory: return static_cast<uint8_t>(DirEntryType::Directory);
    case std::filesystem::file_type::regular: return static_cast<uint8_t>(DirEntryType::File);
    default: return static_cast<uint8_t>(DirEntryType::Other);
    }
}

// Deletes a file or an empty directory. There is no recursive delete: a
// directory that still holds entries answers NotEmpty.
FileOpStatus runDelete(const std::string& path) {
    const FilePathResult resolved = resolveHostEntryPath(path);
    if (resolved.status != FilePathStatus::Ok)
        return resolved.status == FilePathStatus::Denied ? FileOpStatus::Denied : FileOpStatus::Failed;
    UserImpersonation imp;
    if (!imp.ok())
        return FileOpStatus::Denied;
    std::error_code ec;
    const auto status = std::filesystem::symlink_status(resolved.path, ec);
    if (ec || !std::filesystem::exists(status))
        return FileOpStatus::NotFound;
    if (std::filesystem::is_directory(status)) {
        std::filesystem::directory_iterator it(resolved.path, ec);
        if (ec)
            return FileOpStatus::Failed;
        if (it != std::filesystem::directory_iterator())
            return FileOpStatus::NotEmpty;
    }
    if (!std::filesystem::remove(resolved.path, ec) || ec)
        return FileOpStatus::Failed;
    return FileOpStatus::Ok;
}

// Renames an entry inside its own directory. The new name is a single
// component and an existing target is never overwritten.
FileOpStatus runRename(const std::string& path, const std::string& arg) {
    if (!validEntryName(arg))
        return FileOpStatus::Failed;
    const FilePathResult resolved = resolveHostEntryPath(path);
    if (resolved.status != FilePathStatus::Ok)
        return resolved.status == FilePathStatus::Denied ? FileOpStatus::Denied : FileOpStatus::Failed;
    UserImpersonation imp;
    if (!imp.ok())
        return FileOpStatus::Denied;
    std::error_code ec;
    const auto status = std::filesystem::symlink_status(resolved.path, ec);
    if (ec || !std::filesystem::exists(status))
        return FileOpStatus::NotFound;
    std::filesystem::path parent = resolved.path.parent_path();
    if (parent.empty())
        parent = resolved.path;
    const std::filesystem::path target = parent / nativePath(arg);
#if defined(_WIN32)
    // MoveFileExW without MOVEFILE_REPLACE_EXISTING fails atomically when the
    // target already exists; there is no precheck-to-rename race.
    if (MoveFileExW(resolved.path.c_str(), target.c_str(), 0))
        return FileOpStatus::Ok;
    const DWORD error = GetLastError();
    if (error == ERROR_ALREADY_EXISTS || error == ERROR_FILE_EXISTS)
        return FileOpStatus::Exists;
    if (error == ERROR_FILE_NOT_FOUND || error == ERROR_PATH_NOT_FOUND)
        return FileOpStatus::NotFound;
    return FileOpStatus::Failed;
#elif defined(__linux__)
    // renameat2(RENAME_NOREPLACE) performs the no-overwrite check in the
    // kernel, so another process creating the target between a precheck and
    // the rename can no longer be silently replaced.
    const long rc = syscall(SYS_renameat2, AT_FDCWD, resolved.path.c_str(), AT_FDCWD, target.c_str(),
                            static_cast<unsigned>(RENAME_NOREPLACE));
    if (rc == 0)
        return FileOpStatus::Ok;
    if (errno == EEXIST)
        return FileOpStatus::Exists;
    if (errno == ENOENT)
        return FileOpStatus::NotFound;
    if (errno != ENOSYS && errno != EINVAL)
        return FileOpStatus::Failed;
    // Filesystems without RENAME_NOREPLACE: keep a non-overwriting fallback
    // for files/symlinks via linkat, and old precheck for directories.
    std::error_code linkEc;
    const auto linkStatus = std::filesystem::symlink_status(resolved.path, linkEc);
    if (linkEc)
        return FileOpStatus::Failed;
    if (!std::filesystem::is_directory(linkStatus)) {
        if (linkat(AT_FDCWD, resolved.path.c_str(), AT_FDCWD, target.c_str(), 0) != 0)
            return errno == EEXIST ? FileOpStatus::Exists : FileOpStatus::Failed;
        if (unlink(resolved.path.c_str()) != 0)
            return FileOpStatus::Failed;
        return FileOpStatus::Ok;
    }
    std::error_code existsEc;
    if (std::filesystem::symlink_status(target, existsEc).type() != std::filesystem::file_type::not_found)
        return existsEc ? FileOpStatus::Failed : FileOpStatus::Exists;
    std::filesystem::rename(resolved.path, target, ec);
    return ec ? FileOpStatus::Failed : FileOpStatus::Ok;
#elif defined(__APPLE__)
    if (renamex_np(resolved.path.c_str(), target.c_str(), RENAME_EXCL) == 0)
        return FileOpStatus::Ok;
    if (errno == EEXIST)
        return FileOpStatus::Exists;
    if (errno == ENOENT)
        return FileOpStatus::NotFound;
    return FileOpStatus::Failed;
#else
    std::error_code existsEc;
    const auto targetStatus = std::filesystem::symlink_status(target, existsEc);
    if (existsEc && targetStatus.type() != std::filesystem::file_type::not_found)
        return FileOpStatus::Failed;
    if (std::filesystem::exists(targetStatus))
        return FileOpStatus::Exists;
    std::filesystem::rename(resolved.path, target, ec);
    if (ec)
        return FileOpStatus::Failed;
    return FileOpStatus::Ok;
#endif
}

// Creates one directory level. The parent has to exist, and an existing
// target is reported instead of being reused.
FileOpStatus runMkdir(const std::string& path) {
    const FilePathResult resolved = resolveHostPath(path);
    if (resolved.status != FilePathStatus::Ok)
        return resolved.status == FilePathStatus::Denied ? FileOpStatus::Denied : FileOpStatus::Failed;
    UserImpersonation imp;
    if (!imp.ok())
        return FileOpStatus::Denied;
    std::error_code ec;
    const std::filesystem::path parent = resolved.path.parent_path();
    if (!std::filesystem::is_directory(parent, ec) || ec)
        return FileOpStatus::Failed;  // only a single level is created
    const bool there = std::filesystem::exists(resolved.path, ec);
    if (ec)
        return FileOpStatus::Failed;
    if (there)
        return FileOpStatus::Exists;
    if (!std::filesystem::create_directory(resolved.path, ec) || ec)
        return FileOpStatus::Failed;
    return FileOpStatus::Ok;
}

}  // namespace

void FileBrowser::onDirList(const DirListMsg& msg, uint64_t sessionId, FileBrowserTransport& tx) {
    // A new listing supersedes the running one of this session: the client
    // only shows the newest request, and the pages of the old one would be
    // mixed into its view.
    listings_.erase(sessionId);

    std::string requested = msg.path;
#ifdef _WIN32
    if (requested.empty()) {
        // The root view of a Windows host is the list of its drives. The
        // drives of the console user are the ones the client may use, so the
        // enumeration runs as that user.
        Listing st;
        st.sessionId = sessionId;
        st.requestId = msg.requestId;
        st.rootView = true;
        {
            UserImpersonation imp;
            if (!imp.ok()) {
                sendDirPage(sessionId, msg.requestId, DirStatus::Denied, {}, {}, true, tx);
                return;
            }
            const DWORD drives = GetLogicalDrives();
            for (int i = 0; i < 26; ++i) {
                if (!(drives & (1u << i)))
                    continue;
                st.rootNames.push_back(std::string(1, static_cast<char>('A' + i)) + ":\\");
            }
        }
        listings_[sessionId] = std::move(st);
        return;
    }
#else
    if (requested.empty())
        requested = "/";  // Linux has exactly one root
#endif

    const FilePathResult resolved = resolveHostPath(requested);
    if (resolved.status != FilePathStatus::Ok || resolved.utf8.size() > kFilePathMax) {
        remoteflash::log::warn("file browser: unusable listing path\n");
        const DirStatus status = resolved.status == FilePathStatus::Denied ? DirStatus::Denied : DirStatus::Failed;
        sendDirPage(sessionId, msg.requestId, status, {}, {}, true, tx);
        return;
    }

    Listing st;
    st.sessionId = sessionId;
    st.requestId = msg.requestId;
    st.dir = resolved.path;
    st.displayPath = resolved.utf8;
    {
        // Every touch of the disk runs as the console user: a SYSTEM host
        // must not see (or list) what the user may not see.
        UserImpersonation imp;
        if (!imp.ok()) {
            sendDirPage(sessionId, msg.requestId, DirStatus::Denied, resolved.utf8, {}, true, tx);
            return;
        }
        std::error_code ec;
        const auto status = std::filesystem::status(resolved.path, ec);
        if (ec || !std::filesystem::exists(status)) {
            sendDirPage(sessionId, msg.requestId, DirStatus::NotFound, resolved.utf8, {}, true, tx);
            return;
        }
        if (!std::filesystem::is_directory(status)) {
            sendDirPage(sessionId, msg.requestId, DirStatus::NotADirectory, resolved.utf8, {}, true, tx);
            return;
        }
        st.it = std::filesystem::directory_iterator(resolved.path, std::filesystem::directory_options::none, ec);
        if (ec) {
            sendDirPage(sessionId, msg.requestId, DirStatus::Failed, resolved.utf8, {}, true, tx);
            return;
        }
    }
    listings_[sessionId] = std::move(st);
}

FileGetInfo FileBrowser::inspectFileGet(const FileGetMsg& msg, FileBrowserTransport& tx) {
    FileGetInfo info;
    if (msg.transferId == 0)
        return info;
    const FilePathResult resolved = resolveHostPath(msg.path);
    if (resolved.status != FilePathStatus::Ok) {
        info.status = resolved.status == FilePathStatus::Denied ? FileGetStatus::Denied : FileGetStatus::Failed;
        return info;
    }
    info.path = resolved.utf8;
    {
        UserImpersonation imp;
        if (!imp.ok()) {
            info.status = FileGetStatus::Denied;
            return info;
        }
        std::error_code ec;
        const auto status = std::filesystem::status(resolved.path, ec);
        if (ec || !std::filesystem::exists(status)) {
            info.status = FileGetStatus::NotFound;
            return info;
        }
        if (!std::filesystem::is_regular_file(status)) {
            info.status = FileGetStatus::NotAFile;
            return info;
        }
        std::error_code sizeEc;
        const uint64_t size = std::filesystem::file_size(resolved.path, sizeEc);
        if (sizeEc)
            return info;
        if (!tx.allowDownload(size)) {
            info.status = FileGetStatus::Denied;
            return info;
        }
        if (size > kFileBrowserMaxBytes)
            return info;
        const uint64_t chunks = (size + kFileChunkSize - 1) / kFileChunkSize;
        if (chunks > 0xffffffffull || msg.startChunk > chunks)
            return info;
        info.fileSize = size;
        info.chunkCount = static_cast<uint32_t>(chunks);
        info.startChunk = msg.startChunk;
        info.name = utf8Path(resolved.path.filename());
    }
    info.status = FileGetStatus::Ok;
    return info;
}

FileGetStatus FileBrowser::onFileGet(const FileGetMsg& msg, uint64_t sessionId, FileBrowserTransport& tx) {
    FileGetMetaMsg meta;
    meta.transferId = msg.transferId;
    meta.status = static_cast<uint8_t>(FileGetStatus::Failed);

    if (msg.transferId == 0) {
        sendFileMeta(sessionId, meta, tx);
        return FileGetStatus::Failed;
    }
    const FilePathResult resolved = resolveHostPath(msg.path);
    if (resolved.status != FilePathStatus::Ok) {
        if (resolved.status == FilePathStatus::Denied)
            meta.status = static_cast<uint8_t>(FileGetStatus::Denied);
        sendFileMeta(sessionId, meta, tx);
        return resolved.status == FilePathStatus::Denied ? FileGetStatus::Denied : FileGetStatus::Failed;
    }

    Download d;
    d.sessionId = sessionId;
    d.transferId = msg.transferId;
    d.path = resolved.path;
    d.displayName = utf8Path(resolved.path.filename());
    {
        UserImpersonation imp;
        if (!imp.ok()) {
            meta.status = static_cast<uint8_t>(FileGetStatus::Denied);
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::Denied;
        }
        std::error_code ec;
        const auto status = std::filesystem::status(resolved.path, ec);
        if (ec || !std::filesystem::exists(status)) {
            meta.status = static_cast<uint8_t>(FileGetStatus::NotFound);
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::NotFound;
        }
        if (!std::filesystem::is_regular_file(status)) {
            meta.status = static_cast<uint8_t>(FileGetStatus::NotAFile);
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::NotAFile;
        }
        std::error_code sizeEc;
        const uint64_t size = std::filesystem::file_size(resolved.path, sizeEc);
        if (sizeEc) {
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::Failed;
        }
        if (!tx.allowDownload(size)) {
            meta.status = static_cast<uint8_t>(FileGetStatus::Denied);
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::Denied;
        }
        if (size > kFileBrowserMaxBytes) {
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::Failed;
        }
        const uint64_t chunks = (size + kFileChunkSize - 1) / kFileChunkSize;
        if (chunks > 0xffffffffull || msg.startChunk > chunks) {
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::Failed;
        }
        d.fileSize = size;
        d.chunkCount = static_cast<uint32_t>(chunks);
        d.startChunk = msg.startChunk;
        d.nextChunk = msg.startChunk;
        d.ackedPrefix = msg.startChunk;
        d.lastTouchedUs = nowUs();
        // The handle is opened as the console user. From here on the read
        // uses that handle, so the file cannot be swapped for another one
        // behind the client's back.
        d.in.open(resolved.path, std::ios::binary | std::ios::in);
        if (!d.in) {
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::Failed;
        }
        std::error_code timeEc;
        meta.mtimeSec = toUnixSeconds(std::filesystem::last_write_time(resolved.path, timeEc));
    }

    meta.status = static_cast<uint8_t>(FileGetStatus::Ok);
    meta.chunkCount = d.chunkCount;
    meta.fileSize = d.fileSize;
    meta.name = d.displayName;
    sendFileMeta(sessionId, meta, tx);

    if (d.startChunk >= d.chunkCount) {
        remoteflash::log::info("file browser: %s is already complete on the client\n", d.displayName.c_str());
        return FileGetStatus::Ok;
    }
    remoteflash::log::info("file browser: sending %s (%llu bytes, %u chunks)\n", d.displayName.c_str(),
                           static_cast<unsigned long long>(d.fileSize), d.chunkCount);
    // A repeated transfer id replaces the previous attempt.
    downloads_[sessionId][msg.transferId] = std::move(d);
    return FileGetStatus::Ok;
}

FileGetStatus FileBrowser::onClipFileGet(uint64_t sessionId, uint32_t transferId, const std::string& pathUtf8,
                                         uint64_t expectedSize, const std::string& displayName,
                                         FileBrowserTransport& tx) {
    FileGetMetaMsg meta;
    meta.transferId = transferId;
    meta.status = static_cast<uint8_t>(FileGetStatus::Failed);
    if (transferId == 0) {
        sendFileMeta(sessionId, meta, tx);
        return FileGetStatus::Failed;
    }
    Download d;
    d.sessionId = sessionId;
    d.transferId = transferId;
    d.displayName = displayName;
    d.clipboard = true;
    const auto resolved = validatedHostNativePath(pathUtf8);
    if (!resolved) {
        sendFileMeta(sessionId, meta, tx);
        return FileGetStatus::Failed;
    }
    {
        UserImpersonation imp;
        if (!imp.ok()) {
            meta.status = static_cast<uint8_t>(FileGetStatus::Denied);
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::Denied;
        }
        std::error_code ec;
        const auto status = std::filesystem::status(*resolved, ec);
        if (ec || !std::filesystem::exists(status)) {
            meta.status = static_cast<uint8_t>(FileGetStatus::NotFound);
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::NotFound;
        }
        if (!std::filesystem::is_regular_file(status)) {
            meta.status = static_cast<uint8_t>(FileGetStatus::NotAFile);
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::NotAFile;
        }
        std::error_code sizeEc;
        const uint64_t size = std::filesystem::file_size(*resolved, sizeEc);
        if (sizeEc || size != expectedSize) {
            meta.status = static_cast<uint8_t>(FileGetStatus::Denied);
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::Denied;
        }
        if (!tx.allowDownload(size) || size > kFileBrowserMaxBytes) {
            meta.status = static_cast<uint8_t>(FileGetStatus::Denied);
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::Denied;
        }
        const uint64_t chunks = (size + kFileChunkSize - 1) / kFileChunkSize;
        if (chunks > 0xffffffffull) {
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::Failed;
        }
        d.path = *resolved;
        d.fileSize = size;
        d.chunkCount = static_cast<uint32_t>(chunks);
        d.startChunk = 0;
        d.nextChunk = 0;
        d.ackedPrefix = 0;
        d.lastTouchedUs = nowUs();
        d.in.open(d.path, std::ios::binary | std::ios::in);
        if (!d.in) {
            sendFileMeta(sessionId, meta, tx);
            return FileGetStatus::Failed;
        }
        std::error_code timeEc;
        meta.mtimeSec = toUnixSeconds(std::filesystem::last_write_time(d.path, timeEc));
    }
    meta.status = static_cast<uint8_t>(FileGetStatus::Ok);
    meta.chunkCount = d.chunkCount;
    meta.fileSize = d.fileSize;
    meta.name = d.displayName;
    if (meta.name.size() > kFileMetaMaxName)
        meta.name.resize(kFileMetaMaxName);
    sendFileMeta(sessionId, meta, tx);
    if (d.startChunk >= d.chunkCount) {
        d.in.close();
        return FileGetStatus::Ok;
    }
    downloads_[sessionId][transferId] = std::move(d);
    return FileGetStatus::Ok;
}

void FileBrowser::onFileAck(const FileAckMsg& msg, uint64_t sessionId) {
    auto it = downloads_.find(sessionId);
    if (it == downloads_.end())
        return;
    auto entry = it->second.find(msg.transferId);
    if (entry == it->second.end())
        return;  // the transfer belongs to another session or is gone
    Download& d = entry->second;
    if (msg.status != 0) {
        remoteflash::log::warn("file browser: client could not write chunk %u of %s\n", msg.chunkIndex,
                               d.displayName.c_str());
        d.in.close();
        it->second.erase(entry);
        if (it->second.empty())
            downloads_.erase(it);
        return;
    }
    if (msg.chunkIndex < d.startChunk || msg.chunkIndex >= d.nextChunk)
        return;  // a chunk this transfer never sent
    d.lastTouchedUs = nowUs();
    if (msg.chunkIndex == d.ackedPrefix) {
        ++d.ackedPrefix;
        while (d.outOfOrder.erase(d.ackedPrefix) > 0)
            ++d.ackedPrefix;
    } else if (msg.chunkIndex > d.ackedPrefix) {
        // Out of order acknowledgements only matter until the prefix reaches
        // them; the set stays small in practice and is capped so a client
        // cannot grow it without bound.
        if (d.outOfOrder.size() < 1024)
            d.outOfOrder.insert(msg.chunkIndex);
    }
    if (d.ackedPrefix < d.chunkCount)
        return;
    remoteflash::log::info("file browser: %s complete\n", d.displayName.c_str());
    d.in.close();
    it->second.erase(entry);
    if (it->second.empty())
        downloads_.erase(it);
}

void FileBrowser::onFileCtl(const FileCtlMsg& msg, uint64_t sessionId) {
    auto it = downloads_.find(sessionId);
    if (it == downloads_.end())
        return;
    auto entry = it->second.find(msg.transferId);
    if (entry == it->second.end())
        return;
    Download& d = entry->second;
    switch (static_cast<FileCtlAction>(msg.action)) {
    case FileCtlAction::Pause:
        // The handle stays open: a paused transfer continues on the same
        // file when it resumes.
        d.paused = true;
        d.lastTouchedUs = nowUs();
        return;
    case FileCtlAction::Resume:
        // Everything from the first unconfirmed chunk on is sent again.
        // `ackedPrefix` is the index of the next chunk that still needs an
        // acknowledgement, so it is also the first chunk that has to go out
        // again - resuming at `ackedPrefix + 1` would skip a chunk that was
        // never sent (or never confirmed) and leave a hole in the file. The
        // client writes by offset, so a repeated chunk is harmless.
        d.paused = false;
        d.lastTouchedUs = nowUs();
        d.nextChunk = d.ackedPrefix;
        d.outOfOrder.clear();
        return;
    case FileCtlAction::Cancel:
        d.in.close();
        it->second.erase(entry);
        if (it->second.empty())
            downloads_.erase(it);
        return;
    }
}

void FileBrowser::onFileOp(const FileOpMsg& msg, uint64_t sessionId, FileBrowserTransport& tx) {
    FileOpStatus status = FileOpStatus::Failed;
    switch (static_cast<FileOpKind>(msg.op)) {
    case FileOpKind::Delete: status = runDelete(msg.path); break;
    case FileOpKind::Rename: status = runRename(msg.path, msg.arg); break;
    case FileOpKind::Mkdir: status = runMkdir(msg.path); break;
    }
    sendFileOpResult(sessionId, msg.requestId, status, tx);
}

void FileBrowser::denyDirList(uint64_t sessionId, uint32_t requestId, FileBrowserTransport& tx) {
    sendDirPage(sessionId, requestId, DirStatus::Denied, {}, {}, true, tx);
}

void FileBrowser::denyFileGet(uint64_t sessionId, uint32_t transferId, FileBrowserTransport& tx) {
    FileGetMetaMsg meta;
    meta.transferId = transferId;
    meta.status = static_cast<uint8_t>(FileGetStatus::Denied);
    sendFileMeta(sessionId, meta, tx);
}

void FileBrowser::denyFileOp(uint64_t sessionId, uint32_t requestId, FileBrowserTransport& tx) {
    sendFileOpResult(sessionId, requestId, FileOpStatus::Denied, tx);
}

void FileBrowser::pump(uint64_t sessionId, FileBrowserTransport& tx) {
    // What the channel refused earlier goes first: a listing page or a
    // download meta that is overtaken by newer data would be dropped by the
    // client, and a lost page silently shortens a directory.
    if (!flushPending(sessionId, tx))
        return;
    pumpListing(sessionId, tx);
    pumpDownloads(sessionId, tx);
}

void FileBrowser::closeSession(uint64_t sessionId) {
    listings_.erase(sessionId);
    pending_.erase(sessionId);
    const auto it = downloads_.find(sessionId);
    if (it == downloads_.end())
        return;
    for (auto& entry : it->second)
        entry.second.in.close();
    downloads_.erase(it);
}

bool FileBrowser::hasDownload(uint64_t sessionId, uint32_t transferId) const {
    const auto it = downloads_.find(sessionId);
    return it != downloads_.end() && it->second.count(transferId) > 0;
}

bool FileBrowser::isClipboardDownload(uint64_t sessionId, uint32_t transferId) const {
    const auto it = downloads_.find(sessionId);
    if (it == downloads_.end())
        return false;
    const auto entry = it->second.find(transferId);
    return entry != it->second.end() && entry->second.clipboard;
}

size_t FileBrowser::downloadCount(uint64_t sessionId) const {
    const auto it = downloads_.find(sessionId);
    return it == downloads_.end() ? 0 : it->second.size();
}

size_t FileBrowser::pendingCount(uint64_t sessionId) const {
    const auto it = pending_.find(sessionId);
    return it == pending_.end() ? 0 : it->second.size();
}

bool FileBrowser::hasListing(uint64_t sessionId) const {
    return listings_.find(sessionId) != listings_.end();
}

void FileBrowser::pumpListing(uint64_t sessionId, FileBrowserTransport& tx) {
    const auto lit = listings_.find(sessionId);
    if (lit == listings_.end())
        return;
    Listing& st = lit->second;
    if (tx.inFlight() >= kFileBrowserMaxInFlight)
        return;  // the channel is busy; the listing continues on the next tick

    const size_t budget = dirPageEntryBudget(st.displayPath.size());
    if (budget == 0) {
        // A path that does not fit into a page leaves nothing to send.
        sendDirPage(sessionId, st.requestId, DirStatus::Failed, st.displayPath, {}, true, tx);
        listings_.erase(lit);
        return;
    }

    std::vector<DirEntry> entries;
    size_t spent = 0;
    bool exhausted = false;
    if (st.rootView) {
        while (st.rootIndex < st.rootNames.size()) {
            const std::string& name = st.rootNames[st.rootIndex];
            const size_t cost = kDirEntryHeaderSize + name.size();
            if (spent + cost > budget)
                break;
            DirEntry e;
            e.type = static_cast<uint8_t>(DirEntryType::Directory);
            e.name = name;
            spent += cost;
            entries.push_back(std::move(e));
            ++st.rootIndex;
        }
        exhausted = st.rootIndex >= st.rootNames.size();
    } else {
        // The enumeration runs a few milliseconds at a time so the network
        // thread keeps answering other clients in between.
        const uint64_t deadline = nowUs() + kFileBrowserScanBudgetUs;
        UserImpersonation imp;
        if (!imp.ok()) {
            sendDirPage(sessionId, st.requestId, DirStatus::Denied, st.displayPath, {}, true, tx);
            listings_.erase(lit);
            return;
        }
        while (st.it != st.end) {
            if (nowUs() >= deadline)
                break;
            const std::filesystem::directory_entry& de = *st.it;
            const std::string name = utf8Path(de.path().filename());
            const size_t cost = kDirEntryHeaderSize + name.size();
            const bool skippable = name.empty() || name.size() > kFileMetaMaxName;
            if (!skippable && spent + cost > budget)
                break;  // the page is full; this entry continues on the next tick
            std::error_code ec;
            const auto status = de.symlink_status(ec);
            uint8_t type = static_cast<uint8_t>(DirEntryType::Other);
            uint64_t size = 0;
            uint64_t mtime = 0;
            if (!ec) {
                type = entryType(status);
                if (type == static_cast<uint8_t>(DirEntryType::File)) {
                    std::error_code sizeEc;
                    size = static_cast<uint64_t>(std::filesystem::file_size(de.path(), sizeEc));
                }
                std::error_code timeEc;
                mtime = toUnixSeconds(std::filesystem::last_write_time(de.path(), timeEc));
            }
            std::error_code incEc;
            st.it.increment(incEc);
            if (incEc) {
                exhausted = true;
                break;
            }
            if (skippable)
                continue;  // a name the protocol cannot carry is skipped
            DirEntry e;
            e.type = type;
            e.size = size;
            e.mtimeSec = mtime;
            e.name = name;
            spent += cost;
            entries.push_back(std::move(e));
        }
        if (st.it == st.end)
            exhausted = true;
    }

    if (entries.empty() && !exhausted)
        return;  // the scan budget ran out before the first entry
    const uint32_t requestId = st.requestId;
    const std::string displayPath = st.displayPath;
    sendDirPage(sessionId, requestId, DirStatus::Ok, displayPath, std::move(entries), exhausted, tx);
    if (exhausted)
        listings_.erase(lit);
}

void FileBrowser::pumpDownloads(uint64_t sessionId, FileBrowserTransport& tx) {
    const auto it = downloads_.find(sessionId);
    if (it == downloads_.end())
        return;
    // Reading a chunk is a synchronous disk read. The listing scan has a
    // budget for the same reason, so the downloads get one too: a cold file
    // on a network share must not stall the whole network loop.
    const uint64_t deadline = nowUs() + kFileBrowserScanBudgetUs;
    bool outOfTime = false;
    for (auto& entry : it->second) {
        if (outOfTime)
            break;
        Download& d = entry.second;
        if (d.paused || d.failed)
            continue;
        // The next chunk is only read when the channel has room for it and
        // the client confirmed the previous ones.
        while (tx.inFlight() < kFileBrowserMaxInFlight && d.unacked() <= kFileBrowserMaxUnacked) {
            if (nowUs() >= deadline) {
                outOfTime = true;
                break;
            }
            const ChunkResult result = sendChunk(d, tx);
            if (result == ChunkResult::Sent)
                continue;
            if (result == ChunkResult::Failed)
                d.failed = true;
            break;
        }
    }
    // The timestamp is taken after the sending loop: the loop moves the
    // touch time of the transfers it worked on.
    const uint64_t now = nowUs();
    for (auto entry = it->second.begin(); entry != it->second.end();) {
        // A transfer that the client neither confirms nor cancels is dropped
        // after a minute, so a vanished client does not keep a handle open.
        const bool waiting = !entry->second.paused && !tx.readyForData(1);
        const bool stale = transferExpired(entry->second.paused, entry->second.lastTouchedUs, now, waiting);
        if (entry->second.failed || stale) {
            if (stale)
                remoteflash::log::warn("file browser: download of %s timed out\n", entry->second.displayName.c_str());
            entry->second.in.close();
            entry = it->second.erase(entry);
        } else {
            ++entry;
        }
    }
    if (it->second.empty())
        downloads_.erase(it);
}

FileBrowser::ChunkResult FileBrowser::sendChunk(Download& d, FileBrowserTransport& tx) {
    const uint64_t offset = static_cast<uint64_t>(d.nextChunk) * kFileChunkSize;
    if (offset >= d.fileSize)
        return ChunkResult::Complete;  // everything is on the wire
    const size_t want = static_cast<size_t>(std::min<uint64_t>(kFileChunkSize, d.fileSize - offset));
    if (!tx.readyForData(want))
        return ChunkResult::Blocked;
    chunkBuf_.resize(1 + kFileDataHeaderSize + want);
    d.in.clear();
    d.in.seekg(static_cast<std::streamoff>(offset));
    d.in.read(reinterpret_cast<char*>(chunkBuf_.data() + 1 + kFileDataHeaderSize), static_cast<std::streamsize>(want));
    if (static_cast<size_t>(d.in.gcount()) != want) {
        remoteflash::log::warn("file browser: read of %s failed at byte %llu\n", d.displayName.c_str(),
                               static_cast<unsigned long long>(offset));
        return ChunkResult::Failed;
    }
    FileDataMsg data;
    data.transferId = d.transferId;
    data.chunkIndex = d.nextChunk;
    data.data = {chunkBuf_.data() + 1 + kFileDataHeaderSize, want};
    const size_t n = buildFileData(chunkBuf_, data);
    if (!n)
        return ChunkResult::Failed;
    if (!tx.queueMessage({chunkBuf_.data(), n}))
        return ChunkResult::Blocked;  // the channel is full; the next tick continues
    ++d.nextChunk;
    d.lastTouchedUs = nowUs();
    return ChunkResult::Sent;
}

void FileBrowser::queueOrStash(uint64_t sessionId, std::span<const uint8_t> msg, FileBrowserTransport& tx) {
    if (tx.queueMessage(msg))
        return;
    // Dropping the message would leave the client waiting for an answer that
    // never comes - and a lost listing page shortens a directory without any
    // sign. It is kept and sent from the next pump(), ahead of newer data.
    auto& queue = pending_[sessionId];
    if (queue.size() >= kFileBrowserMaxPending) {
        remoteflash::log::warn("file browser: dropping the oldest held-back message of session %llu\n",
                               static_cast<unsigned long long>(sessionId));
        queue.erase(queue.begin());
    }
    queue.emplace_back(msg.begin(), msg.end());
    remoteflash::log::warn("file browser: channel full, holding %zu message(s) of session %llu\n", queue.size(),
                           static_cast<unsigned long long>(sessionId));
}

bool FileBrowser::flushPending(uint64_t sessionId, FileBrowserTransport& tx) {
    const auto it = pending_.find(sessionId);
    if (it == pending_.end())
        return true;
    auto& queue = it->second;
    while (!queue.empty()) {
        const std::vector<uint8_t>& msg = queue.front();
        if (!tx.queueMessage({msg.data(), msg.size()}))
            return false;
        queue.erase(queue.begin());
    }
    pending_.erase(it);
    return true;
}

void FileBrowser::sendDirPage(uint64_t sessionId, uint32_t requestId, DirStatus status, const std::string& path,
                              std::vector<DirEntry>&& entries, bool last, FileBrowserTransport& tx) {
    DirListResultMsg res;
    res.requestId = requestId;
    res.status = static_cast<uint8_t>(status);
    res.last = last;
    res.path = path;
    res.entries = std::move(entries);
    pageBuf_.resize(kDirListResultMax);
    const size_t n = buildDirListResult(pageBuf_, res);
    if (!n) {
        remoteflash::log::warn("file browser: listing page of %zu entries does not fit\n", res.entries.size());
        return;
    }
    queueOrStash(sessionId, {pageBuf_.data(), n}, tx);
}

void FileBrowser::sendFileMeta(uint64_t sessionId, const FileGetMetaMsg& meta, FileBrowserTransport& tx) {
    std::vector<uint8_t> buf(1 + kFileGetMetaHeaderSize + meta.name.size());
    const size_t n = buildFileGetMeta(buf, meta);
    if (!n) {
        remoteflash::log::warn("file browser: cannot build download meta\n");
        return;
    }
    queueOrStash(sessionId, {buf.data(), n}, tx);
}

void FileBrowser::sendFileOpResult(uint64_t sessionId, uint32_t requestId, FileOpStatus status,
                                   FileBrowserTransport& tx) {
    uint8_t buf[16];
    const size_t n = buildFileOpResult(buf, requestId, status);
    if (!n) {
        remoteflash::log::warn("file browser: cannot build operation result\n");
        return;
    }
    queueOrStash(sessionId, std::span<const uint8_t>(buf, n), tx);
}
