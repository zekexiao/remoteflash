#pragma once

#include <chrono>
#include <cstdio>
#include <cstdint>
#include <filesystem>
#include <fstream>
#include <string>

#include "remoteflash/os.h"

#ifdef RF_OS_WINDOWS
#include <io.h>
#include <windows.h>
#else
#include <fcntl.h>
#include <unistd.h>
#endif

#include "remoteflash/resource_policy.h"

inline bool replaceStateFile(const std::string& checkpoint, const std::string& text) {
    const auto temp = checkpoint + ".tmp";
    auto* out = std::fopen(temp.c_str(), "wb");
    if (!out)
        return false;
    bool ok = std::fwrite(text.data(), 1, text.size(), out) == text.size() && std::fflush(out) == 0;
#ifdef RF_OS_WINDOWS
    ok = ok && _commit(_fileno(out)) == 0;
#else
    ok = ok && fsync(fileno(out)) == 0;
#endif
    if (std::fclose(out) || !ok)
        return false;
#ifdef RF_OS_WINDOWS
    if (!MoveFileExA(temp.c_str(), checkpoint.c_str(), MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH))
        return false;
#else
    if (std::rename(temp.c_str(), checkpoint.c_str()))
        return false;
    const int dir = open(std::filesystem::path(checkpoint).parent_path().c_str(), O_RDONLY | O_DIRECTORY);
    if (dir < 0)
        return false;
    const int result = fsync(dir);
    close(dir);
    if (result)
        return false;
#endif
    return true;
}

// Network-loop state shared by every transfer. One chunk may start immediately,
// then the next waits for its byte cost. Upload and download also share the path
// budget, so opening more transfers cannot multiply an entitlement.
struct FileBudget {
    using P = remoteflash::ResourcePolicy;
    uint64_t day = 0, month = 0, daily = 0, monthly = 0;
    uint64_t serialFloor = 0;
    bool failed = false;
    std::string checkpoint;
    // Only the high-water mark and counters survive a restart. A signed,
    // unexpired registration response is still needed to authorize sessions.
    bool load(const std::string& path) {
        checkpoint = path;
        std::error_code ec;
        if (!std::filesystem::exists(path, ec))
            return !ec;
        std::ifstream in(path);
        return bool(in >> serialFloor >> day >> month >> daily >> monthly);
    }
    bool save(uint64_t serial) {
        if (serial < serialFloor || checkpoint.empty())
            return false;
        const auto text = std::to_string(serial) + " " + std::to_string(day) + " " + std::to_string(month) + " " +
                          std::to_string(daily) + " " + std::to_string(monthly) + "\n";
        if (!replaceStateFile(checkpoint, text))
            return false;
        serialFloor = serial;
        return true;
    }
    uint64_t nextUpload = 0, nextDownload = 0, nextPath[3]{};

    void roll(uint64_t seconds) {
        using namespace std::chrono;
        const uint64_t today = seconds / 86400;
        if (day == today)
            return;
        day = today;
        daily = 0;
        const year_month_day date{sys_days{days{static_cast<int>(today)}}};
        const auto current = static_cast<unsigned>(int(date.year()) * 12) + unsigned(date.month());
        if (month != current) {
            month = current;
            monthly = 0;
        }
    }
    static bool fits(uint64_t used, uint64_t amount, uint64_t limit) { return used <= limit && amount <= limit - used; }
    bool permits(const P& p, uint64_t batch, uint64_t amount) const {
        return fits(batch, amount, p.limits[P::BatchBytes]) && fits(daily, amount, p.limits[P::DailyBytes]) &&
               fits(monthly, amount, p.limits[P::MonthlyBytes]);
    }
    bool ready(unsigned route, bool upload, uint64_t now) const {
        return now >= nextPath[route] && now >= (upload ? nextUpload : nextDownload);
    }
    bool charge(const P& p, unsigned route, bool upload, uint64_t bytes, uint64_t now, uint64_t serial) {
        if (failed)
            return false;
        auto deadline = [now, bytes](uint64_t rate) {
            return rate == 0 || rate >= UINT32_MAX ? now : now + (bytes * 8000 + rate - 1) / rate;
        };
        nextPath[route] = deadline(p.paths[route].file);
        (upload ? nextUpload : nextDownload) = deadline(p.limits[upload ? P::UploadKbps : P::DownloadKbps]);
        daily += bytes;
        monthly += bytes;
        if (!save(serial)) {
            failed = true;
            return false;
        }
        return true;
    }
};
