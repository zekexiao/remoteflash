#include "file_receiver.h"

#ifdef _WIN32
#include <windows.h>
#include <shlobj.h>
#include <wtsapi32.h>
#endif

#include <algorithm>
#include <cstdlib>
#include <cstring>
#include <filesystem>
#include <fstream>
#include <string>
#include <string_view>

#include "file_access.h"
#include "remoteflash/clock.h"
#include "remoteflash/log.h"

using namespace remoteflash;

namespace {

#ifdef _WIN32
std::filesystem::path receiveDir(HANDLE token) {
    wchar_t* wide = nullptr;
    std::filesystem::path dir;
    if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_Downloads, 0, token, &wide)) && wide) {
        dir = std::filesystem::path(wide) / L"remoteflash";
        CoTaskMemFree(wide);
    } else {
        dir = std::filesystem::temp_directory_path() / L"remoteflash";
    }
    std::error_code ec;
    std::filesystem::create_directories(dir, ec);
    return dir;
}
#else
// XDG_DOWNLOAD_DIR from $XDG_CONFIG_HOME/user-dirs.dirs (xdg-user-dirs), which
// holds localized or relocated folders as `XDG_DOWNLOAD_DIR="$HOME/..."`.
std::filesystem::path xdgDownloadDir(const std::string& home) {
    std::filesystem::path config;
    if (const char* xdg = std::getenv("XDG_CONFIG_HOME"); xdg && *xdg)
        config = xdg;
    else if (!home.empty())
        config = std::filesystem::path(home) / ".config";
    else
        return {};
    std::ifstream in(config / "user-dirs.dirs");
    std::string line;
    while (std::getline(in, line)) {
        constexpr std::string_view key = "XDG_DOWNLOAD_DIR=\"";
        if (line.rfind(key, 0) != 0 || line.size() < key.size() + 1 || line.back() != '"')
            continue;
        std::string value = line.substr(key.size(), line.size() - key.size() - 1);
        if (value.rfind("$HOME", 0) == 0) {
            if (home.empty())
                return {};
            value = home + value.substr(5);
        }
        if (value.empty() || value.front() != '/')
            return {};
        return value;
    }
    return {};
}

std::filesystem::path receiveDir(void*) {
    std::filesystem::path dir;
    const char* homeEnv = std::getenv("HOME");
    const std::string home = homeEnv ? homeEnv : "";
    if (const char* xdg = std::getenv("XDG_DOWNLOAD_DIR"); xdg && *xdg)
        dir = xdg;
    else if (auto configured = xdgDownloadDir(home); !configured.empty())
        dir = std::move(configured);
    else if (!home.empty())
        dir = std::filesystem::path(home) / "Downloads";
    else
        dir = std::filesystem::temp_directory_path();
    dir /= "remoteflash";
    std::error_code ec;
    std::filesystem::create_directories(dir, ec);
    return dir;
}

#endif

std::string sanitizeFileName(const std::string& raw) {
    std::string name;
    for (const char c : raw) {
        if (c == '/' || c == '\\' || c == ':' || static_cast<unsigned char>(c) < 32) {
            name.clear();
            continue;
        }
        name.push_back(c);
    }
    if (name.empty() || name == "." || name == "..")
        name = "remoteflash-file";
    return name;
}

std::filesystem::path dedupePath(const std::filesystem::path& dir, const std::string& name) {
    // A name whose status cannot be read counts as taken, so an existing file
    // is never truncated; an empty result makes the following open fail.
    const auto isFree = [](const std::filesystem::path& p) {
        std::error_code ec;
        return !std::filesystem::exists(p, ec) && !ec;
    };
    const std::filesystem::path base = dir / nativePath(name);
    if (isFree(base))
        return base;
    const auto stem = base.stem().native();
    const auto ext = base.extension().native();
    for (int i = 1; i < 100; ++i) {
        std::filesystem::path candidate =
            dir / std::filesystem::path(stem).concat(" (" + std::to_string(i) + ")").concat(ext);
        if (isFree(candidate))
            return candidate;
    }
    return {};
}

bool reopenForResume(IncomingFile& f) {
    if (f.out.is_open())
        f.out.close();
    f.out.open(f.path, std::ios::binary | std::ios::in | std::ios::out);
    if (!f.out)
        return false;
    f.out.seekp(0, std::ios::end);
    const auto end = f.out.tellp();
    if (end < 0 || static_cast<uint64_t>(end) != f.fileSize) {
        f.out.close();
        return false;
    }
    return true;
}

}  // namespace

uint64_t incomingRemainingBytes(const IncomingFile& file) {
    uint64_t remaining = 0;
    for (uint32_t i = 0; i < file.chunkCount; ++i) {
        if (file.bitmap[i / 64] & (1ull << (i % 64)))
            continue;
        const uint64_t offset = static_cast<uint64_t>(i) * kFileChunkSize;
        remaining += static_cast<uint64_t>(std::min<uint64_t>(kFileChunkSize, file.fileSize - offset));
    }
    return remaining;
}

FileUploadPlan inspectFileMeta(const IncomingFileMap& files, UploadOwner owner, std::span<const uint8_t> p) {
    FileUploadPlan plan;
    FileMetaMsg meta;
    if (!parseFileMeta(p, meta))
        return plan;
    plan.fileId = meta.fileId;
    plan.fileSize = meta.fileSize;
    const uint32_t chunkCount = meta.chunkCount;
    const uint64_t fileSize = meta.fileSize;
    if (fileSize > 64ull * 1024 * 1024 * 1024)
        return plan;
    const std::string name = sanitizeFileName(meta.name);
    const uint64_t expectedChunks = fileSize == 0 ? 0 : (fileSize + kFileChunkSize - 1) / kFileChunkSize;
    if (chunkCount != expectedChunks)
        return plan;
    std::string targetDirKey;
    if (!meta.dir.empty()) {
        const FilePathResult resolved = resolveHostPath(meta.dir);
        if (resolved.status != FilePathStatus::Ok)
            return plan;
        UserImpersonation imp;
        if (!imp.ok())
            return plan;
        std::error_code ec;
        if (!std::filesystem::is_directory(resolved.path, ec) || ec)
            return plan;
        targetDirKey = resolved.utf8;
    }
    plan.chunkCount = chunkCount;
    plan.declared = fileSize;
    plan.name = name;
    plan.targetDir = targetDirKey;
    const auto existing = files.find(FileKey{owner, plan.fileId});
    if (existing != files.end()) {
        const IncomingFile& f = existing->second;
        const bool same = f.chunkCount == chunkCount && f.fileSize == fileSize && f.displayName == name &&
                          f.targetDir == targetDirKey;
        bool usable = false;
        if (same && f.owner == owner) {
            std::error_code ec;
            if (f.received == f.chunkCount) {
                usable = std::filesystem::exists(f.path, ec) && !ec;
            } else if (f.retiredAtUs == 0 && f.out.is_open()) {
                usable = true;
            } else {
                usable = std::filesystem::exists(f.path, ec) && !ec &&
                         std::filesystem::file_size(f.path, ec) == fileSize && !ec;
            }
        }
        if (usable)
            plan.declared = incomingRemainingBytes(f);
    }
    plan.ok = true;
    return plan;
}

bool matchesFileUploadContract(const IncomingFile& file, const FileUploadPlan& plan) {
    return file.fileSize == plan.fileSize && file.chunkCount == plan.chunkCount && file.displayName == plan.name &&
           file.targetDir == plan.targetDir;
}

static FileOpResult handleFileMetaImpl(IncomingFileMap& files, UploadOwner owner, std::span<const uint8_t> p,
                                       bool strictContract) {
    // The whole message, tag included: the shared parser reads the auth
    // prefix, the ids, the name and the optional target directory.
    FileOpResult result;
    result.part = kFileResultMetaPart;
    result.status = FileStatus::Rejected;
    FileMetaMsg meta;
    if (!parseFileMeta(p, meta))
        return result;
    result.fileId = meta.fileId;
    const uint32_t chunkCount = meta.chunkCount;
    const uint64_t fileSize = meta.fileSize;
    if (fileSize > 64ull * 1024 * 1024 * 1024)
        return result;
    const std::string name = sanitizeFileName(meta.name);
    const uint64_t expectedChunks = fileSize == 0 ? 0 : (fileSize + kFileChunkSize - 1) / kFileChunkSize;
    if (chunkCount != expectedChunks)
        return result;

    // The optional target directory: an upload either lands in the default
    // receive directory or in a directory the client picked. The directory
    // has to exist and has to be a directory, and it is resolved as the
    // session user so that a SYSTEM host cannot be pointed at a path the
    // console user may not reach.
    std::filesystem::path targetDir;
    std::string targetDirKey;
    if (!meta.dir.empty()) {
        const FilePathResult resolved = resolveHostPath(meta.dir);
        if (resolved.status != FilePathStatus::Ok)
            return result;
        UserImpersonation imp;
        if (!imp.ok())
            return result;
        std::error_code ec;
        if (!std::filesystem::is_directory(resolved.path, ec) || ec)
            return result;
        targetDir = resolved.path;
        targetDirKey = resolved.utf8;
    }

    const FileKey key{owner, result.fileId};
    if (const auto existing = files.find(key); existing != files.end()) {
        IncomingFile& f = existing->second;
        // The target directory belongs to the identity of the upload: the
        // same file id in another directory is a different file.
        const bool same = f.chunkCount == chunkCount && f.fileSize == fileSize && f.displayName == name &&
                          f.targetDir == targetDirKey;
        const bool owned = f.owner == owner;
        if (strictContract && (!same || !owned)) {
            // A conflicting declaration for an existing owner/fileId must not
            // replace or reset the original upload record or partial file.
            return result;
        }
        if (same && owned) {
            // A complete upload (including an empty file) needs no handle; an
            // incomplete one was retired with the previous session and gets
            // reopened at its current length.
            std::error_code ignore;
            bool usable = f.received == f.chunkCount ? std::filesystem::exists(f.path, ignore) : true;
            if (f.received < f.chunkCount && !(f.retiredAtUs == 0 && f.out.is_open()))
                usable = reopenForResume(f);
            if (usable) {
                f.retiredAtUs = 0;
                f.lastTouchedUs = nowUs();
                result.status = FileStatus::Accepted;
                remoteflash::log::info("file transfer: resuming %s (%llu bytes, %u/%u chunks)\n", name.c_str(),
                                       static_cast<unsigned long long>(fileSize), f.received, f.chunkCount);
                return result;
            }
            if (strictContract)
                return result;
        }
        files.erase(existing);  // stale, another owner, or the partial file vanished
    }

    IncomingFile f;
    f.owner = owner;
    f.chunkCount = chunkCount;
    f.fileSize = fileSize;
    f.bitmap.resize((chunkCount + 63) / 64, 0);
    f.displayName = name;
    f.targetDir = targetDirKey;
    f.lastTouchedUs = nowUs();
    // The directory lookup, dedupe probing and open all happen as the session
    // user; the later chunk writes go through the already-open handle.
    UserImpersonation imp;
    const std::filesystem::path path = dedupePath(targetDir.empty() ? receiveDir(imp.token()) : targetDir, name);
    f.path = path;
    f.out.open(path, std::ios::binary | std::ios::out | std::ios::trunc);
    if (!f.out)
        return result;
    if (fileSize > 0) {
        f.out.seekp(static_cast<std::streamoff>(fileSize) - 1);
        f.out.put('\0');
    }
    remoteflash::log::info("file transfer: receiving %s (%llu bytes, %u chunks) -> %s\n", name.c_str(),
                           static_cast<unsigned long long>(fileSize), chunkCount,
                           reinterpret_cast<const char*>(path.filename().u8string().c_str()));
    files[key] = std::move(f);
    if (chunkCount == 0) {
        files[key].out.close();
        remoteflash::log::info("file transfer: %s complete (empty file)\n", name.c_str());
    }
    result.status = FileStatus::Accepted;
    return result;
}

FileOpResult handleFileMeta(IncomingFileMap& files, UploadOwner owner, std::span<const uint8_t> p) {
    return handleFileMetaImpl(files, owner, p, false);
}

FileOpResult handleFileMetaStrict(IncomingFileMap& files, UploadOwner owner, std::span<const uint8_t> p) {
    return handleFileMetaImpl(files, owner, p, true);
}

FileOpResult handleFileChunk(IncomingFileMap& files, UploadOwner owner, std::span<const uint8_t> p) {
    // auth(16) fileId(4) chunkIndex(4) data(...)
    FileOpResult result;
    result.status = FileStatus::Rejected;
    FileChunkMsg chunk;
    if (!parseFileChunk(p, chunk)) {
        // Best effort: report the ids so the sender can correlate the
        // rejection with the chunk it sent.
        if (p.size() >= 1 + kFileChunkHeaderSize) {
            std::memcpy(&result.fileId, p.data() + 1 + kAllowAuthSize, 4);
            std::memcpy(&result.part, p.data() + 1 + kAllowAuthSize + 4, 4);
        }
        return result;
    }
    result.fileId = chunk.fileId;
    result.part = chunk.chunkIndex;
    const auto it = files.find(FileKey{owner, result.fileId});
    if (it == files.end())
        return result;
    IncomingFile& f = it->second;
    if (f.owner != owner || f.retiredAtUs != 0 || result.part >= f.chunkCount)
        return result;
    const std::span<const uint8_t> data = chunk.data;
    const size_t expected = result.part == f.chunkCount - 1
                                ? static_cast<size_t>(f.fileSize - static_cast<uint64_t>(result.part) * kFileChunkSize)
                                : kFileChunkSize;
    if (data.size() != expected) {
        remoteflash::log::warn("file transfer: %s part %u has %zu bytes, expected %zu\n", f.displayName.c_str(),
                               result.part, data.size(), expected);
        result.status = FileStatus::Failed;
        return result;
    }
    const uint64_t bit = 1ull << (result.part % 64);
    if (f.bitmap[result.part / 64] & bit) {
        result.status = FileStatus::Accepted;  // duplicate chunk message
        return result;
    }
    f.out.seekp(static_cast<std::streamoff>(static_cast<uint64_t>(result.part) * kFileChunkSize));
    f.out.write(reinterpret_cast<const char*>(data.data()), static_cast<std::streamsize>(data.size()));
    f.out.flush();
    if (!f.out) {
        result.status = FileStatus::Failed;
        return result;
    }
    f.bitmap[result.part / 64] |= bit;
    ++f.received;
    f.lastTouchedUs = nowUs();
    if (f.received == f.chunkCount) {
        f.out.close();
        remoteflash::log::info("file transfer: %s complete (%llu bytes)\n", f.displayName.c_str(),
                               static_cast<unsigned long long>(f.fileSize));
    }
    result.status = FileStatus::Accepted;
    return result;
}

void cancelIncomingFile(IncomingFileMap& files, UploadOwner owner, uint32_t fileId) {
    const auto it = files.find(FileKey{owner, fileId});
    if (it == files.end())
        return;
    IncomingFile& f = it->second;
    const bool complete = f.received == f.chunkCount;
    if (f.out.is_open())
        f.out.close();
    if (!complete) {
        // A cancelled upload leaves nothing behind: the partial file is
        // removed. A file that was already complete stays where it is.
        std::error_code ec;
        std::filesystem::remove(f.path, ec);
        remoteflash::log::warn("file transfer: %s cancelled, partial file removed\n", f.displayName.c_str());
    }
    files.erase(it);
}

void closeIncomingFiles(IncomingFileMap& files, UploadOwner owner) {
    for (auto it = files.begin(); it != files.end();) {
        if (it->first.owner != owner) {
            ++it;
            continue;
        }
        IncomingFile& f = it->second;
        if (f.out.is_open()) {
            if (f.received != f.chunkCount)
                remoteflash::log::warn("file transfer: %s incomplete, authorization ended - keeping partial file\n",
                                       f.displayName.c_str());
            f.out.close();
        }
        it = files.erase(it);
    }
}

void retireIncomingFiles(IncomingFileMap& files, UploadOwner owner, uint64_t nowUs) {
    for (auto& [key, f] : files) {
        if (key.owner != owner)
            continue;
        if (f.out.is_open())
            f.out.close();
        f.retiredAtUs = nowUs;
        f.lastTouchedUs = nowUs;
    }
}

std::vector<uint8_t> incomingFileBitmap(const IncomingFile& f) {
    std::vector<uint8_t> bytes(fileBitmapBytes(f.chunkCount), 0);
    for (uint32_t i = 0; i < f.chunkCount; ++i) {
        if (f.bitmap[i / 64] & (1ull << (i % 64)))
            bytes[i / 8] |= static_cast<uint8_t>(1u << (i % 8));
    }
    return bytes;
}
