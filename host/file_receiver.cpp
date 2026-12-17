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
#include "remoteflash/crypto.h"
#include "remoteflash/log.h"
#include "common/state_dir.h"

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
    if (meta.flags & kFileMetaFlagClipboard)
        return plan;  // clipboard pulls use the staged path, not the receive folder
    if (!meta.hasHash)
        return plan;  // normal uploads always carry the current hash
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
    plan.flags = meta.flags;
    plan.hasHash = meta.hasHash;
    plan.hash = meta.hash;
    const auto existing = files.find(FileKey{owner, plan.fileId});
    if (existing != files.end()) {
        const IncomingFile& f = existing->second;
        const bool same = f.chunkCount == chunkCount && f.fileSize == fileSize && f.displayName == name &&
                          f.targetDir == targetDirKey && f.flags == meta.flags && f.hasHash == meta.hasHash &&
                          (!meta.hasHash || f.hash == meta.hash);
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
           file.targetDir == plan.targetDir && file.flags == plan.flags && file.hasHash == plan.hasHash &&
           (!plan.hasHash || file.hash == plan.hash);
}

static void finishIncomingFile(IncomingFileMap& files, const FileKey& key, IncomingFile& f) {
    f.out.close();
    if (f.received == f.chunkCount) {
        if (f.hasHash && !f.verified) {
            f.verifying = true;
            f.verifyOffset = 0;
            f.hasher.emplace();
            f.hasher->update(std::span<const uint8_t>{});  // initialize the hash state
            f.verifyIn.close();
        } else {
            remoteflash::log::info("file transfer: %s complete (%llu bytes)\n", f.displayName.c_str(),
                                   static_cast<unsigned long long>(f.fileSize));
        }
    }
    (void)files;
    (void)key;
}

static FileOpResult handleFileMetaImpl(IncomingFileMap& files, UploadOwner owner, std::span<const uint8_t> p,
                                       bool strictContract, const std::filesystem::path* stagingDir = nullptr) {
    // The whole message, tag included: the shared parser reads the auth
    // prefix, the ids, the name and the optional target directory.
    FileOpResult result;
    result.part = kFileResultMetaPart;
    result.status = FileStatus::Rejected;
    FileMetaMsg meta;
    if (!parseFileMeta(p, meta))
        return result;
    result.fileId = meta.fileId;
    const bool staged = (meta.flags & kFileMetaFlagClipboard) != 0;
    if (staged != (stagingDir != nullptr) || (staged && !meta.dir.empty()) || (!staged && !meta.hasHash))
        return result;
    const uint32_t chunkCount = meta.chunkCount;
    const uint64_t fileSize = meta.fileSize;
    if (fileSize > 64ull * 1024 * 1024 * 1024)
        return result;
    const std::string name = sanitizeFileName(meta.name);
    const uint64_t expectedChunks = fileSize == 0 ? 0 : (fileSize + kFileChunkSize - 1) / kFileChunkSize;
    if (chunkCount != expectedChunks)
        return result;

    // The target directory is always present on the wire: an upload either
    // lands in the default receive directory when empty or in a directory the
    // client picked. The directory has to exist and has to be a directory,
    // and it is resolved as the session user so that a SYSTEM host cannot be
    // pointed at a path the console user may not reach. Clipboard staging is
    // host-chosen private storage and never follows client-supplied paths.
    std::filesystem::path targetDir;
    std::string targetDirKey;
    if (staged) {
        targetDir = *stagingDir;
        targetDirKey = "@clipboard:" + utf8Path(targetDir);
        std::error_code ec;
        std::filesystem::create_directories(targetDir, ec);
        if (ec || !std::filesystem::is_directory(targetDir, ec) || ec)
            return result;
    } else if (!meta.dir.empty()) {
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
                          f.targetDir == targetDirKey && f.flags == meta.flags && f.hasHash == meta.hasHash &&
                          (!meta.hasHash || f.hash == meta.hash);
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
    f.flags = meta.flags;
    f.hasHash = meta.hasHash;
    f.hash = meta.hash;
    f.lastTouchedUs = nowUs();
    std::filesystem::path path;
    if (staged) {
        path = targetDir / ("clip-" + std::to_string(result.fileId) + ".bin");
        std::error_code ec;
        std::filesystem::remove(path, ec);
        f.out.open(path, std::ios::binary | std::ios::out | std::ios::trunc);
    } else {
        // The directory lookup, dedupe probing and open all happen as the session
        // user; the later chunk writes go through the already-open handle.
        UserImpersonation imp;
        path = dedupePath(targetDir.empty() ? receiveDir(imp.token()) : targetDir, name);
        f.out.open(path, std::ios::binary | std::ios::out | std::ios::trunc);
    }
    f.path = path;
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
        IncomingFile& created = files[key];
        if (created.hasHash && !created.verified) {
            created.out.close();
            created.verifying = true;
            created.verifyOffset = 0;
            created.hasher.emplace();
            created.hasher->update(std::span<const uint8_t>{});
        } else {
            created.out.close();
            remoteflash::log::info("file transfer: %s complete (empty file)\n", name.c_str());
        }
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

FileOpResult handleFileMetaStaged(IncomingFileMap& files, UploadOwner owner, std::span<const uint8_t> p,
                                  const std::filesystem::path& stagingDir) {
    return handleFileMetaImpl(files, owner, p, true, &stagingDir);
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
        const FileKey key{owner, result.fileId};
        finishIncomingFile(files, key, f);
    }
    result.status = FileStatus::Accepted;
    return result;
}

bool verifyIncomingFile(IncomingFile& file, size_t budget, bool& done, bool& matched) {
    done = false;
    matched = false;
    if (!file.verifying)
        return false;
    if (!file.verifyIn.is_open()) {
        if (file.flags & kFileMetaFlagClipboard) {
            file.verifyIn.open(file.path, std::ios::binary);
        } else {
            UserImpersonation imp;
            if (!imp.ok()) {
                file.verifying = false;
                done = true;
                matched = false;
                return true;
            }
            file.verifyIn.open(file.path, std::ios::binary);
        }
        if (!file.verifyIn) {
            file.verifying = false;
            done = true;
            matched = false;
            return true;
        }
    }
    if (!file.hasher)
        file.hasher.emplace();
    std::vector<uint8_t> buffer(std::min<size_t>(budget, 256 * 1024));
    size_t left = budget;
    while (left > 0) {
        const size_t want = std::min(left, buffer.size());
        file.verifyIn.read(reinterpret_cast<char*>(buffer.data()), static_cast<std::streamsize>(want));
        const size_t got = static_cast<size_t>(file.verifyIn.gcount());
        if (got > 0) {
            file.hasher->update({buffer.data(), got});
            file.verifyOffset += got;
            left -= got;
        }
        if (got < want) {
            break;
        }
    }
    if (file.verifyIn.eof() || file.verifyOffset >= file.fileSize) {
        file.verifyIn.close();
        file.verifying = false;
        done = true;
        matched = file.verifyOffset == file.fileSize && file.hasher->finish() == file.hash;
        file.verified = matched;
    }
    return true;
}

bool saveIncomingFiles(const IncomingFileMap& files, const std::string& path) {
    if (path.empty())
        return false;
    const std::string temp = path + ".tmp";
    std::ofstream out(temp, std::ios::binary | std::ios::trunc);
    if (!out)
        return false;
    const char magic[8] = {'R', 'F', 'U', 'P', '0', '0', '0', '1'};
    out.write(magic, sizeof(magic));
    uint32_t count = 0;
    for (const auto& [key, f] : files) {
        if (key.owner.bySession || (f.flags & kFileMetaFlagClipboard))
            continue;
        ++count;
    }
    out.write(reinterpret_cast<const char*>(&count), sizeof(count));
    auto writeString = [&](const std::string& s) {
        const uint32_t len = static_cast<uint32_t>(s.size());
        out.write(reinterpret_cast<const char*>(&len), sizeof(len));
        out.write(s.data(), static_cast<std::streamsize>(s.size()));
    };
    for (const auto& [key, f] : files) {
        if (key.owner.bySession || (f.flags & kFileMetaFlagClipboard))
            continue;
        const uint64_t ownerId = key.owner.id;
        out.write(reinterpret_cast<const char*>(&ownerId), sizeof(ownerId));
        out.write(reinterpret_cast<const char*>(&key.fileId), sizeof(key.fileId));
        out.write(reinterpret_cast<const char*>(&f.chunkCount), sizeof(f.chunkCount));
        out.write(reinterpret_cast<const char*>(&f.fileSize), sizeof(f.fileSize));
        out.write(reinterpret_cast<const char*>(&f.received), sizeof(f.received));
        out.write(reinterpret_cast<const char*>(&f.flags), sizeof(f.flags));
        const uint8_t hasHash = f.hasHash ? 1 : 0;
        out.write(reinterpret_cast<const char*>(&hasHash), sizeof(hasHash));
        if (f.hasHash)
            out.write(reinterpret_cast<const char*>(f.hash.data()), f.hash.size());
        writeString(f.displayName);
        writeString(f.targetDir);
        writeString(utf8Path(f.path));
        const uint32_t bitmapBytes = static_cast<uint32_t>(f.bitmap.size() * sizeof(uint64_t));
        out.write(reinterpret_cast<const char*>(&bitmapBytes), sizeof(bitmapBytes));
        if (!f.bitmap.empty())
            out.write(reinterpret_cast<const char*>(f.bitmap.data()),
                      static_cast<std::streamsize>(f.bitmap.size() * sizeof(uint64_t)));
    }
    out.flush();
    if (!out.good()) {
        out.close();
        std::error_code ec;
        std::filesystem::remove(temp, ec);
        return false;
    }
    out.close();
    std::error_code ec;
    std::filesystem::rename(temp, path, ec);
    if (ec) {
        std::error_code copyEc;
        std::filesystem::copy_file(temp, path, std::filesystem::copy_options::overwrite_existing, copyEc);
        std::filesystem::remove(temp, ec);
        if (copyEc)
            return false;
    }
    return true;
}

bool loadIncomingFiles(IncomingFileMap& files, const std::string& path, uint64_t nowUs) {
    if (path.empty())
        return false;
    std::ifstream in(path, std::ios::binary);
    if (!in)
        return true;  // no persisted state yet
    char magic[8]{};
    in.read(magic, sizeof(magic));
    if (!in || std::memcmp(magic, "RFUP0001", 8) != 0)
        return false;
    uint32_t count = 0;
    in.read(reinterpret_cast<char*>(&count), sizeof(count));
    if (!in || count > 4096)
        return false;
    auto readString = [&](std::string& s) {
        uint32_t len = 0;
        in.read(reinterpret_cast<char*>(&len), sizeof(len));
        if (!in || len > 1024 * 1024)
            return false;
        s.resize(len);
        if (len)
            in.read(s.data(), static_cast<std::streamsize>(len));
        return in.good();
    };
    for (uint32_t i = 0; i < count; ++i) {
        uint64_t ownerId = 0;
        uint32_t fileId = 0;
        IncomingFile f;
        f.owner.bySession = false;
        in.read(reinterpret_cast<char*>(&ownerId), sizeof(ownerId));
        in.read(reinterpret_cast<char*>(&fileId), sizeof(fileId));
        in.read(reinterpret_cast<char*>(&f.chunkCount), sizeof(f.chunkCount));
        in.read(reinterpret_cast<char*>(&f.fileSize), sizeof(f.fileSize));
        in.read(reinterpret_cast<char*>(&f.received), sizeof(f.received));
        in.read(reinterpret_cast<char*>(&f.flags), sizeof(f.flags));
        uint8_t hasHash = 0;
        in.read(reinterpret_cast<char*>(&hasHash), sizeof(hasHash));
        if (!in)
            return false;
        f.hasHash = hasHash != 0;
        if (f.hasHash)
            in.read(reinterpret_cast<char*>(f.hash.data()), f.hash.size());
        std::string pathUtf8;
        if (!readString(f.displayName) || !readString(f.targetDir) || !readString(pathUtf8) || !in)
            return false;
        uint32_t bitmapBytes = 0;
        in.read(reinterpret_cast<char*>(&bitmapBytes), sizeof(bitmapBytes));
        if (!in || bitmapBytes > 1u << 24 || bitmapBytes % sizeof(uint64_t) != 0)
            return false;
        f.bitmap.resize(bitmapBytes / sizeof(uint64_t));
        if (bitmapBytes)
            in.read(reinterpret_cast<char*>(f.bitmap.data()), static_cast<std::streamsize>(bitmapBytes));
        if (!in || f.chunkCount > 0xffffffffu || f.received > f.chunkCount || (f.flags & kFileMetaFlagClipboard) ||
            f.bitmap.size() != (f.chunkCount + 63) / 64)
            continue;
        const auto native = validatedHostNativePath(pathUtf8);
        if (!native || pathUtf8.size() > kFilePathMax)
            continue;
        UserImpersonation imp;
        if (!imp.ok())
            continue;
        std::error_code ec;
        if (!std::filesystem::exists(*native, ec) || ec)
            continue;
        if (f.fileSize > 0 && std::filesystem::file_size(*native, ec) != f.fileSize)
            continue;
        f.owner.id = ownerId;
        f.path = *native;
        f.lastTouchedUs = nowUs;
        f.retiredAtUs = nowUs;
        if (f.received == f.chunkCount)
            f.retiredAtUs = 0;
        if (f.hasHash && !f.verified && f.received == f.chunkCount) {
            f.verifying = true;
            f.verifyOffset = 0;
            f.hasher.emplace();
            f.hasher->update(std::span<const uint8_t>{});
        }
        files[FileKey{f.owner, fileId}] = std::move(f);
    }
    return true;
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
