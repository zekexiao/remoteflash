#include "passwords.h"

#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <ctime>
#include <filesystem>
#include <fstream>
#include <sstream>

#include "remoteflash/crypto.h"
#include "remoteflash/protocol.h"
#include "state_dir.h"

namespace {

constexpr size_t kTempLength = 6;

const char* tempPasswordModeName(Passwords::TempPasswordMode mode) {
    switch (mode) {
    case Passwords::TempPasswordMode::AfterUse: return "after-use";
    case Passwords::TempPasswordMode::Daily: return "daily";
    }
    return "after-use";
}

}  // namespace

std::string Passwords::path() const {
    return remoteflash::state::file("password.dat");
}

uint64_t Passwords::nowSeconds() {
    return static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::seconds>(std::chrono::system_clock::now().time_since_epoch()).count());
}

std::string Passwords::todayString() {
    std::time_t t = std::time(nullptr);
    std::tm tm{};
#ifdef _WIN32
    localtime_s(&tm, &t);
#else
    localtime_r(&t, &tm);
#endif
    char out[16];
    std::snprintf(out, sizeof(out), "%04d%02d%02d", tm.tm_year + 1900, tm.tm_mon + 1, tm.tm_mday);
    return out;
}

std::string Passwords::generateTemp() {
    // Unambiguous alphanumeric: no 0/o, 1/l/i lookalikes - these passwords get
    // read aloud and typed by hand. 31^6 is ~890M combinations, and the
    // rotation policy means each one is short-lived anyway.
    static constexpr char kAlphabet[] = "abcdefghjkmnpqrstuvwxyz23456789";
    std::string password(kTempLength, 'a');
    for (char& c : password)
        c = kAlphabet[remoteflash::cryptoRandomUniform(sizeof(kAlphabet) - 1)];
    return password;
}

std::string Passwords::generateReconnect() {
    // 32 random bytes base64url without padding: 43 chars, inside
    // kReconnectCredentialMaxBytes and mixed into the handshake keys like any
    // other password.
    uint8_t bytes[32];
    for (uint8_t& b : bytes)
        b = static_cast<uint8_t>(remoteflash::cryptoRandomUniform(256));
    static constexpr char kAlphabet[] = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789-_";
    std::string out;
    out.reserve(43);
    size_t i = 0;
    for (; i + 2 < sizeof(bytes); i += 3) {
        const uint32_t v =
            (static_cast<uint32_t>(bytes[i]) << 16) | (static_cast<uint32_t>(bytes[i + 1]) << 8) | bytes[i + 2];
        out.push_back(kAlphabet[(v >> 18) & 63]);
        out.push_back(kAlphabet[(v >> 12) & 63]);
        out.push_back(kAlphabet[(v >> 6) & 63]);
        out.push_back(kAlphabet[v & 63]);
    }
    if (i < sizeof(bytes)) {
        const uint32_t v = static_cast<uint32_t>(bytes[i]) << 16 |
                           (i + 1 < sizeof(bytes) ? static_cast<uint32_t>(bytes[i + 1]) << 8 : 0);
        out.push_back(kAlphabet[(v >> 18) & 63]);
        out.push_back(kAlphabet[(v >> 12) & 63]);
        if (i + 1 < sizeof(bytes))
            out.push_back(kAlphabet[(v >> 6) & 63]);
    }
    return out;
}

void Passwords::init(const std::string& fixed) {
    std::lock_guard lk(m_);
    if (!fixed.empty()) {
        temp_ = fixed;
        fixed_ = true;
        return;
    }
    // File format: password, creation date, expiration mode. The mode line is
    // optional because pre-mode installs wrote only the first two. Anything
    // damaged or missing means a fresh one; losing one is a nuisance, never a
    // failure.
    const std::string p = path();
    if (!p.empty()) {
        struct Stored {
            std::string password;
            std::string date;
            TempPasswordMode mode = TempPasswordMode::AfterUse;
            std::vector<Reconnect> reconnects;
        };
        const auto readStore = [&](const std::string& file, Stored& stored) {
            std::ifstream in(file);
            if (!in || !std::getline(in, stored.password) || !std::getline(in, stored.date) ||
                stored.password.size() != kTempLength ||
                stored.password.find_first_not_of("abcdefghijklmnopqrstuvwxyz0123456789") != std::string::npos ||
                stored.date.empty())
                return false;
            std::string mode;
            if (!std::getline(in, mode) || mode.empty() || mode == "after-use")
                stored.mode = TempPasswordMode::AfterUse;
            else if (mode == "daily")
                stored.mode = TempPasswordMode::Daily;
            else
                return false;
            std::string line;
            while (std::getline(in, line)) {
                if (!line.empty() && line.back() == '\r')
                    line.pop_back();
                if (line.empty())
                    continue;
                std::istringstream fields(line);
                std::string tag, token;
                uint64_t expires = 0;
                if (fields >> tag >> expires >> token && tag == "R" && expires != 0 &&
                    remoteflash::validReconnectCredential(token))
                    stored.reconnects.push_back({std::move(token), expires});
            }
            return true;
        };
        Stored stored;
        if (readStore(p, stored)) {
            temp_ = stored.password;
            createdDate_ = stored.date;
            tempPasswordMode_ = stored.mode;
            reconnects_ = std::move(stored.reconnects);
            pruneReconnectsLocked(nowSeconds());
            persistLocked();
            return;
        }
    }
    temp_ = generateTemp();
    createdDate_ = todayString();
    persistLocked();
}

void Passwords::persistLocked() const {
    const std::string p = path();
    if (p.empty())
        return;
    if (const auto slash = p.find_last_of('\\'); slash != std::string::npos) {
        std::error_code ec;
        std::filesystem::create_directories(p.substr(0, slash), ec);
    }
    std::ofstream out(p, std::ios::trunc);
    if (!out)
        return;
    out << temp_ << '\n' << createdDate_ << '\n' << tempPasswordModeName(tempPasswordMode_) << '\n';
    for (const auto& reconnect : reconnects_)
        out << "R " << reconnect.expiresSec << ' ' << reconnect.token << '\n';
}

void Passwords::pruneReconnectsLocked(uint64_t nowSec) {
    std::erase_if(reconnects_, [nowSec](const Reconnect& r) { return r.expiresSec <= nowSec; });
    while (reconnects_.size() > kMaxReconnectCredentials)
        reconnects_.erase(reconnects_.begin());
}

void Passwords::setTempPasswordMode(TempPasswordMode mode) {
    std::lock_guard lk(m_);
    if (tempPasswordMode_ == mode)
        return;
    tempPasswordMode_ = mode;
    if (!fixed_)
        persistLocked();
}

Passwords::TempPasswordMode Passwords::tempPasswordMode() const {
    std::lock_guard lk(m_);
    return tempPasswordMode_;
}

std::vector<Passwords::Entry> Passwords::validPasswords(uint64_t nowSec) const {
    if (nowSec == 0)
        nowSec = nowSeconds();
    std::lock_guard lk(m_);
    std::vector<Entry> out;
    if (!temp_.empty())
        out.push_back({temp_, true, false});
    if (!permanent_.empty())
        out.push_back({permanent_, false, false});
    for (const auto& reconnect : reconnects_)
        if (reconnect.expiresSec > nowSec)
            out.push_back({reconnect.token, false, true});
    return out;
}

std::string Passwords::issueReconnect(uint32_t ttlSec, uint64_t nowSec) {
    if (ttlSec == 0)
        return {};
    if (nowSec == 0)
        nowSec = nowSeconds();
    std::lock_guard lk(m_);
    if (fixed_)
        return {};
    pruneReconnectsLocked(nowSec);
    std::string token = generateReconnect();
    reconnects_.push_back({token, nowSec + ttlSec});
    while (reconnects_.size() > kMaxReconnectCredentials)
        reconnects_.erase(reconnects_.begin());
    persistLocked();
    return token;
}

bool Passwords::extendReconnect(const std::string& token, uint32_t ttlSec, uint64_t nowSec) {
    if (token.empty() || ttlSec == 0)
        return false;
    if (nowSec == 0)
        nowSec = nowSeconds();
    std::lock_guard lk(m_);
    if (fixed_)
        return false;
    pruneReconnectsLocked(nowSec);
    for (auto& reconnect : reconnects_) {
        if (reconnect.token == token) {
            const uint64_t expiry = nowSec + ttlSec;
            if (expiry > reconnect.expiresSec)
                reconnect.expiresSec = expiry;
            persistLocked();
            return true;
        }
    }
    return false;
}

bool Passwords::reconnectEnabled() const {
    std::lock_guard lk(m_);
    return !fixed_;
}

std::string Passwords::rotateTempLocked() {
    if (fixed_)
        return {};
    temp_ = generateTemp();
    createdDate_ = todayString();
    persistLocked();
    return temp_;
}

std::string Passwords::rotateTemp() {
    std::lock_guard lk(m_);
    return rotateTempLocked();
}

std::string Passwords::rotateTempIfStale() {
    std::lock_guard lk(m_);
    if (temp_.empty() || createdDate_ == todayString())
        return {};
    return rotateTempLocked();
}

std::string Passwords::rotateTempAfterUse() {
    std::lock_guard lk(m_);
    if (tempPasswordMode_ != TempPasswordMode::AfterUse)
        return {};
    return rotateTempLocked();
}

void Passwords::setPermanent(std::string password) {
    std::lock_guard lk(m_);
    permanent_ = std::move(password);
}
