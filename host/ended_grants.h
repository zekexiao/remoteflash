#pragma once
#include <map>
#include "file_budget.h"
#include "remoteflash/grant_revocation.h"

// Terminal state dominates all active messages for this JTI, even in the same
// second. Keep it across restarts for a full lease plus allowed clock skew.
struct EndedGrants {
    using Jti = remoteflash::relay::Jti;
    std::map<Jti, uint64_t> until;
    std::string path;
    bool failed = false;
    bool load(std::string file, uint64_t now) {
        path = std::move(file);
        std::error_code ec;
        if (!std::filesystem::exists(path, ec))
            return !ec;
        std::ifstream in(path, std::ios::binary);
        if (!in)
            return false;
        while (in.peek() != EOF) {
            Jti id{};
            uint64_t expiry = 0;
            if (!in.read(reinterpret_cast<char*>(id.data()), id.size()) ||
                !in.read(reinterpret_cast<char*>(&expiry), 8))
                return false;
            if (expiry > now)
                until[id] = expiry;
        }
        return !in.bad();
    }
    bool blocked(const Jti& id, uint64_t now) const {
        auto it = until.find(id);
        return failed || (it != until.end() && it->second > now);
    }
    bool end(const Jti& id, uint64_t now) {
        if (failed)
            return false;
        std::erase_if(until, [now](const auto& item) { return item.second <= now; });
        if (until.contains(id))
            return true;
        until[id] = now + remoteflash::kGrantMaxLeaseSec + 30;
        std::string payload;
        for (const auto& [key, expiry] : until) {
            payload.append(reinterpret_cast<const char*>(key.data()), key.size());
            payload.append(reinterpret_cast<const char*>(&expiry), 8);
        }
        failed = !replaceStateFile(path, payload);
        return !failed;
    }
};
