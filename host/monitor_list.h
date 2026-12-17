#pragma once

// Builds the MonitorListResult payload from platform enumeration. Kept free of
// OS types so host_state_tests can verify current marking, UTF-8 truncation and
// the wire limits without a desktop.

#include <algorithm>
#include <cstdint>
#include <functional>
#include <string>
#include <string_view>
#include <vector>

#include "media/media.h"
#include "remoteflash/protocol.h"

namespace remoteflash::host {

// Produces a legal, length-bounded UTF-8 monitor name. Invalid bytes and
// control characters are dropped, truncation never splits a codepoint, and an
// empty result falls back to a stable display label.
inline std::string sanitizeMonitorName(std::string_view raw, int index) {
    std::string out;
    out.reserve(std::min<size_t>(raw.size(), kMonitorNameMaxBytes));
    size_t i = 0;
    while (i < raw.size() && out.size() < kMonitorNameMaxBytes) {
        const auto c = static_cast<unsigned char>(raw[i]);
        if (c < 0x80) {
            ++i;
            if (c < 0x20 || c == 0x7F)
                continue;
            out.push_back(static_cast<char>(c));
            continue;
        }
        size_t len = 0;
        uint32_t cp = 0;
        if ((c & 0xE0) == 0xC0 && c >= 0xC2) {
            len = 2;
            cp = c & 0x1F;
        } else if ((c & 0xF0) == 0xE0) {
            len = 3;
            cp = c & 0x0F;
        } else if ((c & 0xF8) == 0xF0 && c <= 0xF4) {
            len = 4;
            cp = c & 0x07;
        } else {
            ++i;
            continue;
        }
        if (i + len > raw.size()) {
            ++i;
            continue;
        }
        bool valid = true;
        for (size_t k = 1; k < len; ++k) {
            const auto b = static_cast<unsigned char>(raw[i + k]);
            if ((b & 0xC0) != 0x80) {
                valid = false;
                break;
            }
            cp = (cp << 6) | (b & 0x3F);
        }
        if (valid && len == 3 && (cp < 0x800 || (cp >= 0xD800 && cp <= 0xDFFF)))
            valid = false;
        if (valid && len == 4 && (cp < 0x10000 || cp > 0x10FFFF))
            valid = false;
        if (!valid) {
            ++i;
            continue;
        }
        if (out.size() + len > kMonitorNameMaxBytes)
            break;
        out.append(raw.data() + i, len);
        i += len;
    }
    if (out.empty())
        out = "Display " + std::to_string(index + 1);
    return out;
}

// Confirms the display a capture actually opened matches the requested
// enumeration index and, when supplied, its platform identity (Windows device
// ID as UTF-8, Linux XRandR name). Empty expectations check only the index.
inline bool monitorSelectionMatches(int requestedIndex, int actualIndex, std::string_view expectedName,
                                    std::string_view actualName, std::string_view expectedId,
                                    std::string_view actualId) {
    if (requestedIndex < 0 || actualIndex != requestedIndex)
        return false;
    if (!expectedId.empty() && expectedId != actualId)
        return false;
    if (!expectedName.empty() && expectedName != actualName)
        return false;
    return true;
}

inline MonitorListResultMsg buildMonitorListResult(uint32_t requestId, const std::vector<media::MonitorInfo>& monitors,
                                                   const std::function<bool(const media::MonitorInfo&)>& isCurrent) {
    MonitorListResultMsg result;
    result.requestId = requestId;
    result.status = MonitorListStatus::Ok;
    uint8_t previous = 0;
    bool havePrevious = false;
    for (const auto& monitor : monitors) {
        if (result.monitors.size() >= kMonitorMaxCount)
            break;
        if (monitor.index < 0 || monitor.index > 255)
            continue;
        const auto index = static_cast<uint8_t>(monitor.index);
        if (havePrevious && index <= previous)
            continue;
        const int width = monitor.bounds.right - monitor.bounds.left;
        const int height = monitor.bounds.bottom - monitor.bounds.top;
        if (width <= 0 || height <= 0 || width > 65535 || height > 65535)
            continue;
        MonitorEntry entry;
        entry.index = index;
        entry.flags = monitor.primary ? kMonitorFlagPrimary : 0;
        if (isCurrent && isCurrent(monitor))
            entry.flags |= kMonitorFlagCurrent;
        entry.width = static_cast<uint16_t>(width);
        entry.height = static_cast<uint16_t>(height);
        entry.left = monitor.bounds.left;
        entry.top = monitor.bounds.top;
        entry.right = monitor.bounds.right;
        entry.bottom = monitor.bounds.bottom;
        entry.name = sanitizeMonitorName(monitor.name, monitor.index);
        result.monitors.push_back(std::move(entry));
        previous = index;
        havePrevious = true;
    }
    if (result.monitors.empty())
        result.status = MonitorListStatus::Failed;
    return result;
}

}  // namespace remoteflash::host
