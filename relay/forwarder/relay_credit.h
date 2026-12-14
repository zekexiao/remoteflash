#pragma once

#include "common.h"
#include <sodium.h>
#include <algorithm>
#include <chrono>
#include <cstring>
#include <ctime>

namespace relayd {
// TFR header, pairing token, random binding incarnation, sequence, cumulative
// bytes, UTC seconds, flags (TCP=1, closed=2, idle=4, applied sequence in
// bits 3..47, pending frame bytes in 48..62), HMAC-SHA256. A reply echoes
// incarnation and sequence, replacing the last three int64s with the absolute
// byte ceiling, expiration and bytes/sec. All integers are little endian.
struct RelayCredit {
    using Clock = std::chrono::steady_clock;
    static constexpr uint8_t report = 0x70, grant = 0x71;
    static constexpr size_t size = 93;
    using Packet = std::array<uint8_t, size>;
    uint64_t incarnation = 0, sequence = 0, accepted = 0, used = 0, ceiling = 0, rate = 0, idleSequence = 0;
    bool tcp = false, closed = false;
    uint64_t pending = 0;
    Clock::time_point blocked{};
    double balance = 0;
    Clock::time_point updated{}, next{}, deadline{}, retire{}, activeUntil{};

    explicit RelayCredit(bool isTcp) : tcp(isTcp) { randombytes_buf(&incarnation, sizeof(incarnation)); }
    static uint64_t get(const uint8_t* p) {
        uint64_t v = 0;
        for (unsigned i = 0; i < 8; ++i)
            v |= uint64_t(p[i]) << (8 * i);
        return v;
    }
    static void put(uint8_t* p, uint64_t v) {
        for (unsigned i = 0; i < 8; ++i)
            p[i] = static_cast<uint8_t>(v >> (8 * i));
    }
    static void sign(const uint8_t* p, const std::string& secret, uint8_t* mac) {
        crypto_auth_hmacsha256_state state;
        crypto_auth_hmacsha256_init(&state, reinterpret_cast<const uint8_t*>(secret.data()), secret.size());
        crypto_auth_hmacsha256_update(&state, p, size - 32);
        crypto_auth_hmacsha256_final(&state, mac);
    }
    Packet request(const Token& token, const std::string& secret) {
        Packet p{};
        std::memcpy(p.data(), remoteflash::relay::kMagic, 4);
        p[4] = report;
        std::memcpy(p.data() + 5, token.data(), token.size());
        put(p.data() + 21, incarnation);
        put(p.data() + 29, ++sequence);
        put(p.data() + 37, used);
        put(p.data() + 45, std::time(nullptr));
        // Stop spending before returning credit. Delayed grants issued before
        // this report can no longer resurrect the surrendered balance.
        const bool idle = Clock::now() >= activeUntil;
        if (idle) {
            idleSequence = sequence;
            rate = 0;
            ceiling = used;
        }
        put(p.data() + 53, (tcp ? 1 : 0) | (closed ? 2 : 0) | (idle ? 4 : 0) | (accepted << 3) | (pending << 48));
        sign(p.data(), secret, p.data() + 61);
        next = Clock::now() + std::chrono::milliseconds(idle && !closed ? 5000 : accepted ? 1000 : 250);
        return p;
    }
    void apply(const uint8_t* p, const std::string& secret) {
        uint8_t mac[32];
        sign(p, secret, mac);
        const auto seq = get(p + 29), expires = get(p + 45), now = static_cast<uint64_t>(std::time(nullptr));
        if (sodium_memcmp(p + 61, mac, 32) || get(p + 21) != incarnation || seq <= accepted || seq < idleSequence ||
            seq > sequence || expires <= now || expires > now + 3 || (get(p + 53) && get(p + 37) < used))
            return;
        const auto t = Clock::now();
        // Never apply a new rate retroactively to time spent waiting for credit.
        if (accepted && (!rate || t >= deadline)) {
            updated = t;
            balance = 0;
        }
        rate = get(p + 53);
        ceiling = rate ? get(p + 37) : used;
        const auto until = std::chrono::system_clock::from_time_t(static_cast<std::time_t>(expires));
        deadline = t + std::chrono::duration_cast<Clock::duration>(until - std::chrono::system_clock::now());
        if (!accepted) {
            balance = 1200;
            updated = t;
        }
        accepted = seq;
    }
    bool spend(size_t bytes) {
        auto t = Clock::now();
        if (t >= activeUntil)
            next = t;
        activeUntil = t + std::chrono::seconds(5);
        pending = bytes;
        if (closed || !rate || t >= deadline || bytes > ceiling - used) {
            if (blocked == Clock::time_point{})
                blocked = t;
            return false;
        }
        blocked = {};
        balance =
            std::min(std::max(1200., rate * 0.1), balance + std::chrono::duration<double>(t - updated).count() * rate);
        updated = t;
        if (balance < bytes)
            return false;
        balance -= bytes;
        used += bytes;
        pending = 0;
        return true;
    }
    void refund(size_t bytes) {
        balance += bytes;
        used -= bytes;
    }
    void close() {
        closed = true;
        next = Clock::now();
        retire = next + std::chrono::seconds(10);
    }
};
} // namespace relayd
