#pragma once

#include "remoteflash/protocol.h"
#include "remoteflash/relay_protocol.h"

namespace remoteflash {

// RFSG authorization records keep version 6; the managed session handshake has
// its own version so the two wire formats can evolve independently.
inline constexpr uint8_t kGrantVersion = 6;
inline constexpr uint8_t kManagedProtocolVersion = 7;
inline constexpr uint8_t kGrantView = 1 << 0;
inline constexpr uint8_t kGrantInput = 1 << 1;
inline constexpr uint8_t kGrantClipboard = 1 << 2;
inline constexpr uint8_t kGrantFile = 1 << 3;
inline constexpr uint8_t kGrantPermissions = kGrantView | kGrantInput | kGrantClipboard | kGrantFile;
inline constexpr uint64_t kGrantMaxLeaseSec = 30;

// RFSG | version | issuer SHA-256 | deployment SHA-256 | org UUID bytes |
// device ASCII | host-key SHA-256 | actor UUID bytes | permissions |
// issued u64 LE | expires u64 LE | JTI | controller Ed25519 key | signature.
inline constexpr std::array<uint8_t, 5> kGrantHeader{'R', 'F', 'S', 'G', kGrantVersion};
inline constexpr size_t kGrantSignedSize = 207;
inline constexpr size_t kGrantSize = kGrantSignedSize + kIdentitySignatureSize;
using SessionGrantBytes = std::array<uint8_t, kGrantSize>;
using GrantProof = std::array<uint8_t, kIdentitySignatureSize>;

struct SessionGrant {
    CryptoKey issuer{};
    CryptoKey deployment{};
    std::array<uint8_t, 16> organization{};
    std::array<uint8_t, relay::kIdSize> device{};
    CryptoKey host{};
    std::array<uint8_t, 16> actor{};
    uint8_t permissions = 0;
    uint64_t issued = 0;
    uint64_t expires = 0;
    std::array<uint8_t, 16> jti{};
    std::array<uint8_t, kIdentityPublicKeySize> controller{};
    std::array<uint8_t, kIdentitySignatureSize> signature{};
};

inline bool parseSessionGrant(std::span<const uint8_t> bytes, SessionGrant& grant) {
    if (bytes.size() != kGrantSize || !std::equal(kGrantHeader.begin(), kGrantHeader.end(), bytes.begin()))
        return false;
    ByteReader r(bytes.subspan(kGrantHeader.size()));
    return r.get(grant.issuer, grant.deployment, grant.organization, grant.device, grant.host, grant.actor,
                 grant.permissions, grant.issued, grant.expires, grant.jti, grant.controller, grant.signature) &&
           r.rest().empty() && (grant.permissions & kGrantView) && !(grant.permissions & ~kGrantPermissions) &&
           grant.expires > grant.issued && grant.expires - grant.issued <= kGrantMaxLeaseSec &&
           relay::validId(reinterpret_cast<const char*>(grant.device.data()));
}

inline uint32_t grantAllow(uint8_t permissions) {
    uint32_t allow = 0;
    if (permissions & kGrantInput)
        allow |= kCapKeyPhysical | kCapTextEdit | kCapPointer;
    if (permissions & kGrantClipboard)
        allow |= kCapClipToHost | kCapClipFromHost;
    if (permissions & kGrantFile)
        allow |= kCapFileUpload | kCapFileBrowse | kCapFileModify;
    if ((permissions & (kGrantInput | kGrantClipboard)) == (kGrantInput | kGrantClipboard))
        allow |= kCapPasteVersioned;
    return allow;
}

inline constexpr size_t kManagedOpenSize = 1 + kSessionOpenBodySize + kGrantSize + kIdentitySignatureSize;
static_assert(kManagedOpenSize <= kMaxDatagram - kPacketHeaderSize - kAeadTagSize);

inline size_t buildManagedOpen(std::span<uint8_t> out, const SessionOpenMsg& open, const SessionGrantBytes& bytes,
                               const GrantProof& proof) {
    return protocol_detail::writeFields(out, ReliableApp::ManagedOpen, open.caps, open.allow, open.nonce, bytes, proof);
}

inline bool parseManagedOpen(std::span<const uint8_t> msg, SessionOpenMsg& open, SessionGrantBytes& bytes,
                             GrantProof& proof) {
    return msg.size() == kManagedOpenSize && msg[0] == static_cast<uint8_t>(ReliableApp::ManagedOpen) &&
           protocol_detail::readTaggedBody<kManagedOpenSize - 1>(msg, open.caps, open.allow, open.nonce, bytes,
                                                                 proof) &&
           open.nonce != 0;
}

struct GrantBinding {
    std::array<uint8_t, kIdentityPublicKeySize> issuerKey{};
    CryptoKey deployment{};
    std::array<uint8_t, 16> organization{};
    std::array<uint8_t, relay::kIdSize> device{};
    CryptoKey host{};
};

CryptoKey grantHash(std::span<const uint8_t> value);
CryptoKey grantHandshakeHash(const HandshakePublicKey& clientKey, const KeyReply& reply);
bool validateSessionGrant(const SessionGrantBytes& bytes, const GrantBinding& binding, uint64_t now,
                          SessionGrant& grant);
bool signGrantProof(GrantProof& proof, const SessionGrantBytes& bytes, const SessionOpenMsg& open,
                    const CryptoKey& handshakeHash, const uint8_t secret[kIdentitySecretKeySize]);
bool verifyGrantProof(const GrantProof& proof, const SessionGrantBytes& bytes, const SessionOpenMsg& open,
                      const CryptoKey& handshakeHash, const uint8_t controller[kIdentityPublicKeySize]);

}  // namespace remoteflash
