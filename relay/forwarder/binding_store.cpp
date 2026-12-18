#include "binding_store.h"

#include <sodium.h>

#include <cerrno>
#include <cstring>
#include <fstream>
#include <vector>

#include "remoteflash/os.h"

#ifdef RF_OS_WINDOWS
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <sddl.h>
#else
#include <fcntl.h>
#include <sys/file.h>
#include <sys/stat.h>
#include <unistd.h>
#endif

namespace relayd {
namespace {

namespace wire = remoteflash::relay;
using std::filesystem::path;

constexpr char kMagic[] = "RFB1";
constexpr size_t kHeaderSize = sizeof(kMagic) - 1;
constexpr size_t kEntrySize = wire::kIdSize + wire::kIdentityKeySize;
constexpr size_t kMaxBindings = 16384;
constexpr size_t kMaxSize = kHeaderSize + kEntrySize * kMaxBindings;

#ifdef RF_OS_WINDOWS
HANDLE openPrivate(const path& name, DWORD disposition) {
    PSECURITY_DESCRIPTOR descriptor = nullptr;
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(L"D:P(A;;GA;;;OW)(A;;GA;;;SY)", SDDL_REVISION_1,
                                                              &descriptor, nullptr))
        return INVALID_HANDLE_VALUE;
    SECURITY_ATTRIBUTES security{sizeof(security), descriptor, FALSE};
    HANDLE file = CreateFileW(name.c_str(), GENERIC_READ | GENERIC_WRITE, 0, &security, disposition,
                              FILE_ATTRIBUTE_NORMAL | FILE_FLAG_OPEN_REPARSE_POINT, nullptr);
    LocalFree(descriptor);
    if (file != INVALID_HANDLE_VALUE) {
        BY_HANDLE_FILE_INFORMATION info{};
        if (!GetFileInformationByHandle(file, &info) ||
            (info.dwFileAttributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY))) {
            CloseHandle(file);
            return INVALID_HANDLE_VALUE;
        }
    }
    return file;
}
#else
bool privateRegularFile(int fd) {
    struct stat st{};
    return fstat(fd, &st) == 0 && S_ISREG(st.st_mode) && st.st_uid == geteuid() && (st.st_mode & 0077) == 0;
}
#endif

}  // namespace

BindingStore::~BindingStore() {
    if (lock_ != -1) {
#ifdef RF_OS_WINDOWS
        CloseHandle(reinterpret_cast<HANDLE>(lock_));
#else
        close(static_cast<int>(lock_));
#endif
    }
}

bool BindingStore::open(const path& name) {
    path_ = name;
    path lockName = name;
    lockName += ".lock";
#ifdef RF_OS_WINDOWS
    lock_ = reinterpret_cast<std::intptr_t>(openPrivate(lockName, OPEN_ALWAYS));
    if (lock_ == -1)
        return false;
    const DWORD attributes = GetFileAttributesW(name.c_str());
    if (attributes == INVALID_FILE_ATTRIBUTES)
        return GetLastError() == ERROR_FILE_NOT_FOUND && save(bindings_);
    if (attributes & (FILE_ATTRIBUTE_REPARSE_POINT | FILE_ATTRIBUTE_DIRECTORY))
        return false;
#else
    const int lockFd = ::open(lockName.c_str(), O_RDWR | O_CREAT | O_CLOEXEC | O_NOFOLLOW | O_NONBLOCK, 0600);
    lock_ = lockFd;
    if (lockFd < 0 || !privateRegularFile(lockFd) || flock(lockFd, LOCK_EX | LOCK_NB) != 0)
        return false;
    const int fd = ::open(name.c_str(), O_RDWR | O_NOFOLLOW | O_CLOEXEC | O_NONBLOCK);
    if (fd < 0)
        return errno == ENOENT && save(bindings_);
    const bool valid = privateRegularFile(fd);
    close(fd);
    if (!valid)
        return false;
#endif
    std::error_code ec;
    const auto length = std::filesystem::file_size(name, ec);
    if (ec || length < kHeaderSize || length > kMaxSize || (length - kHeaderSize) % kEntrySize != 0)
        return false;
    std::ifstream stream(name, std::ios::binary);
    std::vector<char> data(static_cast<size_t>(length));
    if (!stream.read(data.data(), data.size()) || stream.peek() != std::char_traits<char>::eof() ||
        std::memcmp(data.data(), kMagic, kHeaderSize) != 0)
        return false;
    for (size_t off = kHeaderSize; off < data.size(); off += kEntrySize) {
        const char* id = data.data() + off;
        IdentityKey key{};
        std::memcpy(key.data(), id + wire::kIdSize, key.size());
        if (!wire::validId(id) || sodium_is_zero(key.data(), key.size()) ||
            !bindings_.emplace(std::string(id, wire::kIdSize), key).second)
            return false;
    }
    return true;
}

const IdentityKey* BindingStore::find(const std::string& id) const {
    const auto it = bindings_.find(id);
    return it == bindings_.end() ? nullptr : &it->second;
}

bool BindingStore::add(const std::string& id, const IdentityKey& key) {
    if (bindings_.size() >= kMaxBindings)
        return false;
    auto [it, added] = bindings_.emplace(id, key);
    if (!added)
        return false;
    if (save(bindings_))
        return true;
    bindings_.erase(it);
    return false;
}

bool BindingStore::forget(const std::string& id) {
    auto binding = bindings_.extract(id);
    if (!binding || save(bindings_))
        return true;
    bindings_.insert(std::move(binding));
    return false;
}

bool BindingStore::save(const std::map<std::string, IdentityKey>& bindings) {
    std::vector<uint8_t> bytes;
    bytes.reserve(kHeaderSize + bindings.size() * kEntrySize);
    bytes.insert(bytes.end(), kMagic, kMagic + kHeaderSize);
    for (const auto& [id, key] : bindings) {
        bytes.insert(bytes.end(), id.begin(), id.end());
        bytes.insert(bytes.end(), key.begin(), key.end());
    }
    path temp = path_;
    temp += ".tmp-" + std::to_string(randombytes_random()) + "-" + std::to_string(randombytes_random());
#ifdef RF_OS_WINDOWS
    const HANDLE file = openPrivate(temp, CREATE_NEW);
    if (file == INVALID_HANDLE_VALUE)
        return false;
    DWORD written = 0;
    const bool flushed = WriteFile(file, bytes.data(), static_cast<DWORD>(bytes.size()), &written, nullptr) &&
                         written == bytes.size() && FlushFileBuffers(file);
    CloseHandle(file);
    if (flushed && MoveFileExW(temp.c_str(), path_.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        return true;
    DeleteFileW(temp.c_str());
#else
    const auto parent = path_.has_parent_path() ? path_.parent_path() : path(".");
    const int dir = ::open(parent.c_str(), O_RDONLY | O_DIRECTORY | O_CLOEXEC);
    if (dir < 0)
        return false;
    const int file = ::open(temp.c_str(), O_WRONLY | O_CREAT | O_EXCL | O_CLOEXEC, 0600);
    if (file < 0) {
        close(dir);
        return false;
    }
    size_t offset = 0;
    while (offset < bytes.size()) {
        const auto count = write(file, bytes.data() + offset, bytes.size() - offset);
        if (count < 0 && errno == EINTR)
            continue;
        if (count <= 0)
            break;
        offset += static_cast<size_t>(count);
    }
    const bool flushed = offset == bytes.size() && fsync(file) == 0;
    const bool closed = close(file) == 0;
    const bool replaced = flushed && closed && rename(temp.c_str(), path_.c_str()) == 0;
    const bool durable = replaced && fsync(dir) == 0;
    close(dir);
    if (replaced && !durable)
        std::terminate();
    if (durable)
        return true;
    unlink(temp.c_str());
#endif
    return false;
}

}  // namespace relayd
