#pragma once

#include <filesystem>
#include <string>
#include <string_view>

namespace remoteflash {

// UTF-8 text -> native path. Invalid UTF-8 yields an empty path.
inline std::filesystem::path pathFromUtf8(std::string_view utf8) noexcept {
    try {
        return std::filesystem::path(std::u8string_view(reinterpret_cast<const char8_t*>(utf8.data()), utf8.size()));
    } catch (...) {
        return {};
    }
}

// Native path -> UTF-8 text.
inline std::string pathToUtf8(const std::filesystem::path& p) {
    try {
        const std::u8string utf8 = p.u8string();
        return std::string(reinterpret_cast<const char*>(utf8.data()), utf8.size());
    } catch (...) {
        return {};
    }
}

// Last component of a path that may use either separator (a remote host path), no filesystem parsing.
inline std::string_view lastPathComponent(std::string_view path) {
    size_t end = path.size();
    while (end > 0 && (path[end - 1] == '/' || path[end - 1] == '\\'))
        --end;
    path = path.substr(0, end);
    const size_t separator = path.find_last_of("/\\");
    return separator == std::string_view::npos ? path : path.substr(separator + 1);
}

}  // namespace remoteflash
