#pragma once

// Cryptographic helpers for the optional credentials in relay_protocol.h.
//
// The protocol header stays dependency-free; anything that signs or verifies
// lives here and needs libsodium. Relay binaries, the host and the shared
// session layer all already link it.

#include <sodium.h>

#include <chrono>
#include <cstdint>
#include <cstring>
#include <string_view>

#include "remoteflash/relay_protocol.h"

namespace remoteflash::relay {

inline uint64_t authNowSec() {
    return static_cast<uint64_t>(
        std::chrono::duration_cast<std::chrono::seconds>(std::chrono::system_clock::now().time_since_epoch()).count());
}

inline bool authTimestampFresh(uint64_t ts, uint64_t now = authNowSec()) {
    const uint64_t skew = now > ts ? now - ts : ts - now;
    return skew <= kAuthTimestampSkewSec;
}

inline size_t writeAuthHeader(uint8_t* out, AuthMode mode, uint64_t timestamp, uint16_t payloadLen) {
    out[0] = static_cast<uint8_t>(mode);
    for (int i = 0; i < 8; ++i)
        out[1 + i] = static_cast<uint8_t>(timestamp >> (8 * i));
    out[9] = static_cast<uint8_t>(payloadLen & 0xff);
    out[10] = static_cast<uint8_t>(payloadLen >> 8);
    return kAuthHeaderSize;
}

inline void hmacSha256(uint8_t out[kAccessKeyMacSize], std::string_view key, const uint8_t* data, size_t size) {
    // HMAC keys have no length limit here: derive a fixed 32-byte key so a
    // passphrase longer than libsodium's 64-byte HMAC limit still works. The
    // derivation is plain SHA-256 so the master can reproduce it with its
    // standard library.
    static const int sodiumReady = sodium_init();
    (void)sodiumReady;
    uint8_t keyBytes[32];
    crypto_hash_sha256(keyBytes, reinterpret_cast<const unsigned char*>(key.data()), key.size());
    crypto_auth_hmacsha256_state st;
    crypto_auth_hmacsha256_init(&st, keyBytes, sizeof(keyBytes));
    crypto_auth_hmacsha256_update(&st, data, size);
    crypto_auth_hmacsha256_final(&st, out);
}

// Appends a timestamp and random nonce covered by the HMAC. Returns the total message size.
inline size_t appendAccessKeyAuth(uint8_t* out, size_t baseLen, std::string_view key, uint64_t nowSec = authNowSec()) {
    if (key.empty())
        return baseLen;
    if (sodium_init() < 0)
        return 0;
    writeAuthHeader(out + baseLen, AuthMode::AccessKey, nowSec, kAccessKeyNonceSize);
    randombytes_buf(out + baseLen + kAuthHeaderSize, kAccessKeyNonceSize);
    const size_t signedLen = baseLen + kAuthHeaderSize + kAccessKeyNonceSize;
    hmacSha256(out + signedLen, key, out, signedLen);
    return signedLen + kAccessKeyMacSize;
}

// Appends mode=Account + the already-signed device certificate / session
// ticket. The payload carries its own trailing ed25519 signature.
inline size_t appendAccountAuth(uint8_t* out, size_t baseLen, const uint8_t* payload, size_t payloadLen,
                                uint64_t nowSec = authNowSec()) {
    if (!payload || payloadLen == 0 || payloadLen > 0xffff)
        return baseLen;
    writeAuthHeader(out + baseLen, AuthMode::Account, nowSec, static_cast<uint16_t>(payloadLen));
    std::memcpy(out + baseLen + kAuthHeaderSize, payload, payloadLen);
    return baseLen + kAuthHeaderSize + payloadLen;
}

struct AuthInfo {
    AuthMode mode = AuthMode::None;
    uint64_t timestamp = 0;
    const uint8_t* payload = nullptr;
    size_t payloadLen = 0;
};

// Validates the trailer on a Register/LookupId.
// - accessKey non-empty enables AccessKey mode.
// - accountPubKey non-null enables Account mode (payload signature checked
//   here; the caller still validates the payload type and expiry).
// With both empty only untrailed messages are accepted as AuthMode::None.
inline bool verifyAuth(const uint8_t* msg, size_t size, size_t baseLen, std::string_view accessKey,
                       const uint8_t* accountPubKey, AuthInfo& info) {
    info = {};
    if (size == baseLen) {
        info.mode = AuthMode::None;
        return true;
    }
    // An open master tolerates (and ignores) credentials a client has
    // configured for a keyed deployment.
    if (accessKey.empty() && !accountPubKey) {
        info.mode = AuthMode::None;
        return true;
    }
    if (size < baseLen + kAuthHeaderSize)
        return false;

    const auto mode = static_cast<AuthMode>(msg[baseLen]);
    uint64_t ts = 0;
    for (int i = 0; i < 8; ++i)
        ts |= static_cast<uint64_t>(msg[baseLen + 1 + i]) << (8 * i);
    const size_t payloadLen = static_cast<size_t>(msg[baseLen + 9]) | (static_cast<size_t>(msg[baseLen + 10]) << 8);
    if (size != baseLen + kAuthHeaderSize + payloadLen + (mode == AuthMode::AccessKey ? kAccessKeyMacSize : 0))
        return false;

    info.mode = mode;
    info.timestamp = ts;
    if (mode == AuthMode::AccessKey) {
        if (accessKey.empty() || payloadLen != kAccessKeyNonceSize || !authTimestampFresh(ts))
            return false;
        uint8_t expect[kAccessKeyMacSize];
        const size_t signedLen = baseLen + kAuthHeaderSize + payloadLen;
        hmacSha256(expect, accessKey, msg, signedLen);
        if (sodium_memcmp(expect, msg + signedLen, sizeof(expect)) != 0)
            return false;
        return true;
    }
    if (mode == AuthMode::Account) {
        if (!accountPubKey || payloadLen < kAccountSignatureSize)
            return false;
        const uint8_t* payload = msg + baseLen + kAuthHeaderSize;
        const uint8_t* sig = payload + payloadLen - kAccountSignatureSize;
        if (crypto_sign_verify_detached(sig, payload, payloadLen - kAccountSignatureSize, accountPubKey) != 0)
            return false;
        info.payload = payload;
        info.payloadLen = payloadLen;
        return true;
    }
    return false;
}

// Worker Binds use a separate MAC domain: even with the same deployment
// secret a legacy worker cannot accept a credit-bound authorization.
inline void buildCreditTokenMac(uint8_t out[kRelayTokenMacSize], const uint8_t token[kTokenSize],
                                std::string_view secret) {
    constexpr std::string_view domain = "RF-credit-v2:";
    uint8_t input[domain.size() + kTokenSize];
    std::memcpy(input, domain.data(), domain.size());
    std::memcpy(input + domain.size(), token, kTokenSize);
    hmacSha256(out, secret, input, sizeof(input));
}

inline bool verifyCreditTokenMac(const uint8_t token[kTokenSize], const uint8_t mac[kRelayTokenMacSize],
                                 std::string_view secret) {
    if (secret.empty())
        return false;
    uint8_t expect[kRelayTokenMacSize];
    buildCreditTokenMac(expect, token, secret);
    return sodium_memcmp(expect, mac, sizeof(expect)) == 0;
}

// Standalone rendezvous retains its locally issued token format.
inline void buildTokenMac(uint8_t out[kRelayTokenMacSize], const uint8_t token[kTokenSize], std::string_view secret) {
    hmacSha256(out, secret, token, kTokenSize);
}

inline bool verifyTokenMac(const uint8_t token[kTokenSize], const uint8_t mac[kRelayTokenMacSize],
                           std::string_view secret) {
    if (secret.empty())
        return true;
    uint8_t expect[kRelayTokenMacSize];
    buildTokenMac(expect, token, secret);
    return sodium_memcmp(expect, mac, sizeof(expect)) == 0;
}

}  // namespace remoteflash::relay
