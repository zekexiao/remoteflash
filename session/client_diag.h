#pragma once

#include <algorithm>
#include <cctype>
#include <string>
#include <string_view>

namespace remoteflash {

// Structured native client diagnostics share the existing "client" native log
// sink (client_yyyy-MM-dd.log, also used by managed ClientLog). Keep values to
// bounded single-line tokens; never include addresses, credentials or payload.
inline std::string clientDiagToken(std::string_view value, size_t maxLen = 48) {
    std::string out;
    out.reserve(std::min(value.size(), maxLen));
    for (const unsigned char ch : value) {
        if (out.size() >= maxLen)
            break;
        const bool ok = std::isalnum(ch) != 0 || ch == '_' || ch == '.' || ch == '-';
        out.push_back(ok ? static_cast<char>(ch) : '_');
    }
    if (out.empty())
        return "unknown";
    return out;
}

inline const char* clientPathToken(bool tcp, bool direct) {
    return tcp ? "tcp" : (direct ? "direct_udp" : "relay_udp");
}

inline const char* clientPathTokenFromStats(int pathKind) {
    return pathKind == 2 ? "tcp" : pathKind == 1 ? "direct_udp" : pathKind == 0 ? "relay_udp" : "unknown";
}

}  // namespace remoteflash
