#pragma once

// Filesystem identity and path rules shared by the upload receiver and the
// file browser. Both features touch the disk as the console user of the
// session rather than as the process itself: a service-launched host runs as
// SYSTEM, and following a user's directory with SYSTEM rights would cross a
// junction the user planted.

#include <atomic>
#include <cstdint>
#include <filesystem>
#include <optional>
#include <string>
#include <string_view>
#include <vector>

#include "remoteflash/os.h"
#include "remoteflash/protocol.h"

#ifdef RF_OS_WINDOWS
#include <windows.h>
#include <wtsapi32.h>

#include "utf8_conv.h"
#endif

// -1 = detect, 0 = never required, 1 = always required (tests only).
inline std::atomic<int> g_impersonationRequiredOverride{-1};
inline bool impersonationRequired();

#ifdef RF_OS_WINDOWS

// The service-launched host runs as SYSTEM inside the user's session. Its own
// process token resolves Downloads to the system profile, so every received
// file would land somewhere the user never sees. WTSQueryUserToken only works
// for SYSTEM (SeTcbPrivilege); a portable per-user host gets nullptr and keeps
// its own profile.
inline HANDLE sessionUserToken() {
    DWORD session = 0;
    if (!ProcessIdToSessionId(GetCurrentProcessId(), &session))
        return nullptr;
    HANDLE token = nullptr;
    if (!WTSQueryUserToken(session, &token))
        return nullptr;
    return token;
}

// Impersonates the session user for the lifetime of the object. Acting as the
// user rather than as SYSTEM is a security property, not just a convenience:
// a local user can replace their Downloads folder with a junction, and SYSTEM
// must not follow it with its own rights.
class UserImpersonation {
public:
    UserImpersonation() : token_(sessionUserToken()) {
        if (token_)
            active_ = ImpersonateLoggedOnUser(token_) != FALSE;
    }
    ~UserImpersonation() {
        if (active_)
            RevertToSelf();
        if (token_)
            CloseHandle(token_);
    }
    UserImpersonation(const UserImpersonation&) = delete;
    UserImpersonation& operator=(const UserImpersonation&) = delete;

    HANDLE token() const { return token_; }
    bool ok() const { return active_ || !impersonationRequired(); }

private:
    HANDLE token_ = nullptr;
    bool active_ = false;
};

#else

// The Linux host runs as the desktop user, so no impersonation is needed.
class UserImpersonation {
public:
    void* token() const { return nullptr; }
    bool ok() const { return !impersonationRequired(); }
};

#endif

inline bool impersonationRequired() {
    const int required = g_impersonationRequiredOverride.load();
#ifdef RF_OS_WINDOWS
    if (required != -1)
        return required != 0;
    static const bool systemProcess = [] {
        HANDLE token = nullptr;
        if (!OpenProcessToken(GetCurrentProcess(), TOKEN_QUERY, &token))
            return false;
        DWORD size = 0;
        GetTokenInformation(token, TokenUser, nullptr, 0, &size);
        bool system = false;
        if (size > 0) {
            std::vector<uint8_t> buffer(size);
            if (GetTokenInformation(token, TokenUser, buffer.data(), size, &size)) {
                const auto* user = reinterpret_cast<const TOKEN_USER*>(buffer.data());
                system = IsWellKnownSid(user->User.Sid, WinLocalSystemSid) != FALSE;
            }
        }
        CloseHandle(token);
        return system;
    }();
    return systemProcess;
#else
    return required == 1;
#endif
}

// Native path from a UTF-8 wire path. Windows paths are UTF-16, every other
// platform uses the bytes as they are.
inline std::filesystem::path nativePath(std::string_view utf8) {
#ifdef RF_OS_WINDOWS
    return std::filesystem::path(utf8ToWide(std::string(utf8)));
#else
    return std::filesystem::path(std::string(utf8));
#endif
}

// Native path back to UTF-8 for the wire.
inline std::string utf8Path(const std::filesystem::path& p) {
#ifdef RF_OS_WINDOWS
    return wideToUtf8(p.wstring());
#else
    return p.string();
#endif
}

// Outcome of canonicalizing a client supplied path.
enum class FilePathStatus : uint8_t {
    Ok = 0,
    Invalid = 1,  // empty, not absolute, embedded NUL or longer than the wire limit
    Failed = 2,   // the OS refused to canonicalize the path
    Denied = 3,   // user impersonation is required but unavailable
};

struct FilePathResult {
    FilePathStatus status = FilePathStatus::Invalid;
    std::filesystem::path path;  // canonical path
    std::string utf8;            // canonical path as UTF-8
};

// Validates an absolute UTF-8 path that arrived over the wire before it
// reaches the disk.
inline std::optional<std::filesystem::path> validatedHostNativePath(const std::string& utf8) {
    if (utf8.empty() || utf8.size() > remoteflash::kFilePathMax)
        return std::nullopt;
    if (utf8.find('\0') != std::string::npos)
        return std::nullopt;
#ifdef RF_OS_WINDOWS
    // The device namespaces are not directories a user browses: "\\?\" skips
    // the path parser and "\\.\" names devices. A client has no business in
    // either, and canonicalizing them yields paths that look ordinary later.
    if (utf8.size() >= 4 && (utf8[0] == '\\' || utf8[0] == '/') && (utf8[1] == '\\' || utf8[1] == '/') &&
        (utf8[2] == '?' || utf8[2] == '.') && (utf8[3] == '\\' || utf8[3] == '/'))
        return std::nullopt;
#endif
    const std::filesystem::path native = nativePath(utf8);
    if (!native.is_absolute())
        return std::nullopt;  // a relative path would resolve against the host's cwd
    return native;
}

// Canonicalizes as the console user: a SYSTEM host must not follow a link
// the user is not allowed to traverse. weakly_canonical() lets a path that
// does not exist yet (a directory the client wants to create) still resolve;
// a failure is reported as Failed - an unreadable prefix is not ignored.
inline FilePathStatus canonicalHostPath(const std::filesystem::path& input, std::filesystem::path& canonical) {
    std::error_code ec;
    UserImpersonation imp;
    if (!imp.ok())
        return FilePathStatus::Denied;
    canonical = std::filesystem::weakly_canonical(input, ec);
    return ec ? FilePathStatus::Failed : FilePathStatus::Ok;
}

inline FilePathResult resolveHostPath(const std::string& utf8) {
    const auto native = validatedHostNativePath(utf8);
    if (!native)
        return {};
    FilePathResult out;
    out.status = canonicalHostPath(*native, out.path);
    if (out.status == FilePathStatus::Ok)
        out.utf8 = utf8Path(out.path);
    return out;
}

// Resolves the parent of an entry but keeps its final component unresolved:
// deleting or renaming a symlink has to act on the symlink itself.
inline FilePathResult resolveHostEntryPath(const std::string& utf8) {
    const auto native = validatedHostNativePath(utf8);
    if (!native)
        return {};
    std::filesystem::path trimmed = *native;
    while (trimmed.filename().empty()) {
        const std::filesystem::path parent = trimmed.parent_path();
        if (parent.empty() || parent == trimmed)
            return {};
        trimmed = parent;
    }
    const std::filesystem::path filename = trimmed.filename();
    const std::filesystem::path parent = trimmed.parent_path();
    if (filename.empty() || filename == "." || filename == ".." || parent.empty() || parent == trimmed)
        return {};
    FilePathResult out;
    std::filesystem::path canonicalParent;
    out.status = canonicalHostPath(parent, canonicalParent);
    if (out.status == FilePathStatus::Ok) {
        out.path = canonicalParent / filename;
        out.utf8 = utf8Path(out.path);
    }
    return out;
}

// True when `name` may be used as a single path component: no separator, not
// "." or ".." and within the name limit of the protocol.
inline bool validEntryName(const std::string& name) {
    if (name.empty() || name.size() > remoteflash::kFileMetaMaxName)
        return false;
    if (name == "." || name == "..")
        return false;
    for (const char c : name) {
        if (c == '/' || c == '\\')
            return false;
    }
    return true;
}
