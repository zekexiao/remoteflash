#pragma once

#include <cstdlib>
#include <filesystem>
#include <string>

#include "remoteflash/os.h"

#ifdef RF_OS_WINDOWS
#include <windows.h>
#include <aclapi.h>
#include <sddl.h>
#endif

namespace remoteflash::state {

// Location of the persistent host state (device id, identity key, temporary
// password, logs). A per-user portable host keeps it in
// %APPDATA%\remoteflash; the service overrides it to C:\ProgramData\remoteflash
// so the identity and password survive logoff and are shared by every session
// the service launches.
inline std::string& overrideDir() {
    static std::string dir;
    return dir;
}

inline void setDir(std::string dir) {
    while (!dir.empty() && (dir.back() == '\\' || dir.back() == '/'))
        dir.pop_back();
    overrideDir() = std::move(dir);
}

inline std::string dir() {
    if (!overrideDir().empty())
        return overrideDir();
#ifdef RF_OS_WINDOWS
    const char* appdata = std::getenv("APPDATA");
    if (appdata && *appdata)
        return std::string(appdata) + "\\remoteflash";
#else
    if (const char* xdg = std::getenv("XDG_CONFIG_HOME"); xdg && *xdg)
        return std::string(xdg) + "/remoteflash";
    if (const char* home = std::getenv("HOME"); home && *home)
        return std::string(home) + "/.config/remoteflash";
#endif
    return {};
}

inline std::string file(const char* name) {
    const std::string base = dir();
    if (base.empty())
        return {};
#ifdef RF_OS_WINDOWS
    return base + "\\" + name;
#else
    return base + "/" + name;
#endif
}

// Restricts the directory DACL to SYSTEM (full) and Administrators (full),
// removing inherited ACEs, and makes new children inherit the same. Only used
// for the service-owned directory: it holds the host identity private key and
// the temporary password, which must not be readable by ordinary users. The
// directory is created if it does not exist yet.
inline void hardenAcl(const std::string& path) {
#ifdef RF_OS_WINDOWS
    if (path.empty())
        return;
    std::error_code ec;
    std::filesystem::create_directories(path, ec);
    PSECURITY_DESCRIPTOR sd = nullptr;
    if (!ConvertStringSecurityDescriptorToSecurityDescriptorA("D:P(A;OICI;FA;;;SY)(A;OICI;FA;;;BA)", SDDL_REVISION_1,
                                                              &sd, nullptr))
        return;
    PACL dacl = nullptr;
    BOOL present = FALSE;
    BOOL defaulted = FALSE;
    if (GetSecurityDescriptorDacl(sd, &present, &dacl, &defaulted) && present) {
        SetNamedSecurityInfoA(const_cast<char*>(path.c_str()), SE_FILE_OBJECT,
                              DACL_SECURITY_INFORMATION | PROTECTED_DACL_SECURITY_INFORMATION, nullptr, nullptr, dacl,
                              nullptr);
    }
    LocalFree(sd);
#else
    (void)path;
#endif
}

// POSIX counterpart for the per-user state directory: identity.key and
// password.dat must not be readable by other local users, whatever the umask
// or the permissions of $HOME. Mode 0700 on the directory covers files written
// later; existing files are tightened to 0600 as well.
inline void restrictToOwner(const std::string& path) {
#ifndef RF_OS_WINDOWS
    if (path.empty())
        return;
    namespace fs = std::filesystem;
    std::error_code ec;
    fs::create_directories(path, ec);
    fs::permissions(path, fs::perms::owner_all, fs::perm_options::replace, ec);
    for (const auto& entry : fs::recursive_directory_iterator(path, ec)) {
        if (entry.is_symlink(ec))
            continue;
        if (entry.is_directory(ec))
            fs::permissions(entry.path(), fs::perms::owner_all, fs::perm_options::replace, ec);
        else if (entry.is_regular_file(ec))
            fs::permissions(entry.path(), fs::perms::owner_read | fs::perms::owner_write, fs::perm_options::replace,
                            ec);
    }
#else
    (void)path;
#endif
}

}  // namespace remoteflash::state
