#pragma once

#include <cstdint>
#include <mutex>
#include <string>
#include <vector>

// Temporary-password lifecycle for the host. The temporary password has two
// expiration modes: after its first successful use, or when the local date
// changes. The date change remains a backstop in after-use mode too, and manual
// refresh always rotates immediately. The password and mode are persisted so a
// host restart does not invalidate passwords already handed out. With --password
// the lifecycle is overridden entirely: fixed value, no persistence, no rotation
// (standalone/testing use).
//
// The permanent password is different in kind: the user chooses it and it
// never rotates. The control center owns its persistence and passes it to the
// host at launch; this class only holds the current value.
class Passwords {
public:
    enum class TempPasswordMode {
        AfterUse,
        Daily,
    };

    // A short-lived credential issued to a session over the encrypted channel so
    // it can reconnect after the temporary password rotated (for example after
    // the service relaunches the host on a console session switch). Valid until
    // its wall-clock expiry; persisted with the password so a host restart keeps
    // it usable for the reconnect window.
    static constexpr uint32_t kReconnectTtlSeconds = 600;
    static constexpr size_t kMaxReconnectCredentials = 16;

    struct Entry {
        std::string value;
        bool isTemp = false;
        bool isReconnect = false;
    };

    // Loads or creates the persisted temporary password. `fixed` (from
    // --password) overrides the lifecycle when non-empty.
    void init(const std::string& fixed);

    // Expiration policy. AfterUse expires on the first successful connection;
    // Daily allows reuse until the local date changes.
    void setTempPasswordMode(TempPasswordMode mode);
    TempPasswordMode tempPasswordMode() const;

    // Every password a client may connect with right now: the temporary one,
    // the permanent one when set, and unexpired reconnect credentials.
    // nowSec == 0 uses the current wall clock (tests pass an explicit time).
    std::vector<Entry> validPasswords(uint64_t nowSec = 0) const;

    // Rotation. All return the new temporary password, or an empty string when the
    // fixed override, date check, or expiration mode means nothing changed.
    std::string rotateTemp();
    std::string rotateTempIfStale();
    // One-time-use semantics: rotates only in AfterUse mode, after a session
    // authenticated with the temporary password.
    std::string rotateTempAfterUse();

    // Issues a reconnect credential valid for ttlSec from nowSec (0 = real
    // clock). Returns an empty string when --password fixes the lifecycle.
    std::string issueReconnect(uint32_t ttlSec = kReconnectTtlSeconds, uint64_t nowSec = 0);
    // Extends a live reconnect credential on reconnection; false when unknown.
    bool extendReconnect(const std::string& token, uint32_t ttlSec = kReconnectTtlSeconds, uint64_t nowSec = 0);
    bool reconnectEnabled() const;

    void setPermanent(std::string password);

private:
    struct Reconnect {
        std::string token;
        uint64_t expiresSec = 0;
    };

    std::string path() const;
    void persistLocked() const;
    void pruneReconnectsLocked(uint64_t nowSec);
    static uint64_t nowSeconds();
    static std::string todayString();
    static std::string generateTemp();
    static std::string generateReconnect();
    std::string rotateTempLocked();

    mutable std::mutex m_;
    std::string temp_;
    std::string permanent_;
    std::string createdDate_;  // local date YYYYMMDD
    TempPasswordMode tempPasswordMode_ = TempPasswordMode::AfterUse;
    std::vector<Reconnect> reconnects_;
    bool fixed_ = false;
};
