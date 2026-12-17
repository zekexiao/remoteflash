#pragma once

// The session handshake's identity half, shared by both endpoints: the host signs
// its KeyReply with the ed25519 identity it registered at the master, and the
// reply carries the matching public key. In device-id mode the client verifies
// against the key the master supplied (or a pin); in direct IP mode it verifies
// the reply against the carried key, shows the fingerprint on first contact and
// pins it. Keeping transcript construction in one place means the two sides can
// never disagree about what was signed.
//
// The transcript covers the client's Hello key, the KEM ciphertext, the identity
// key and the version, so a KeyReply replayed from another handshake never
// verifies: the attacker would have to find a ciphertext that matches this
// Hello, which is exactly what the KEM makes hard.

#include <cstring>

#include "remoteflash/crypto.h"
#include "remoteflash/protocol.h"

namespace remoteflash {

// Long-term ed25519 identity. The host owns the secret; clients only ever hold
// the public half. `valid` is false when key generation failed, in which case
// no signature is produced and clients that know the key reject the reply.
struct IdentityKey {
    uint8_t pk[kIdentityPublicKeySize] = {};
    uint8_t sk[kIdentitySecretKeySize] = {};
    bool valid = false;
};

inline void signKeyReply(KeyReply& reply, const HandshakePublicKey& clientKey, const IdentityKey& identity) {
    if (!identity.valid)
        return;
    std::memcpy(reply.identityKey.data(), identity.pk, kIdentityPublicKeySize);
    uint8_t transcript[kHandshakeTranscriptSize];
    buildHandshakeTranscript(transcript, clientKey, reply);
    reply.hasSignature = identitySign(reply.signature.data(), {transcript, sizeof(transcript)}, identity.sk);
}

inline bool verifyKeyReply(const KeyReply& reply, const HandshakePublicKey& clientKey,
                           const uint8_t expectedPk[kIdentityPublicKeySize]) {
    if (!reply.hasSignature || std::memcmp(reply.identityKey.data(), expectedPk, kIdentityPublicKeySize) != 0)
        return false;
    uint8_t transcript[kHandshakeTranscriptSize];
    buildHandshakeTranscript(transcript, clientKey, reply);
    return identityVerify(reply.signature.data(), {transcript, sizeof(transcript)}, expectedPk);
}

}  // namespace remoteflash
