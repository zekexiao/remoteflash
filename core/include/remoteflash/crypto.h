#pragma once

#include <array>
#include <cstddef>
#include <cstdint>
#include <memory>
#include <span>
#include <string_view>

namespace remoteflash {

inline constexpr size_t kCryptoKeySize = 32;

using CryptoKey = std::array<uint8_t, kCryptoKeySize>;

// rx decrypts packets from the peer, tx encrypts packets to the peer.
struct SessionKeys {
    CryptoKey rx{};
    CryptoKey tx{};
};

bool cryptoInit();
uint32_t cryptoRandomUniform(uint32_t upperBound);

// The handshake key exchange is X-Wing: the hybrid of ML-KEM-768 and X25519
// that libsodium exposes through its crypto_kem interface. The client's
// encapsulation key rides in Hello, the host answers with a ciphertext in
// KeyReply, and both ends recover one 32-byte shared secret. X-Wing is what
// TLS 1.3 calls X25519MLKEM768: an attacker has to break the lattice KEM and
// the classical DH together, so neither a future quantum computer nor a
// classical break of either primitive is enough on its own.
inline constexpr size_t kKemPublicKeySize = 1216;    // crypto_kem_xwing_PUBLICKEYBYTES
inline constexpr size_t kKemSecretKeySize = 32;      // crypto_kem_xwing_SECRETKEYBYTES
inline constexpr size_t kKemCiphertextSize = 1120;   // crypto_kem_xwing_CIPHERTEXTBYTES
inline constexpr size_t kKemSharedSecretSize = 32;   // crypto_kem_xwing_SHAREDSECRETBYTES

using HandshakePublicKey = std::array<uint8_t, kKemPublicKeySize>;
using HandshakeCiphertext = std::array<uint8_t, kKemCiphertextSize>;

// The client's per-handshake key pair. libsodium keeps only the 32-byte seed
// as the secret key and expands it during decapsulation.
struct HandshakeKeyPair {
    HandshakePublicKey publicKey{};
    std::array<uint8_t, kKemSecretKeySize> secretKey{};
};

bool generateHandshakeKeyPair(HandshakeKeyPair& out);

// Host side: encapsulate to the client's Hello key. The ciphertext is the only
// thing the client needs to recover `shared`, and it is bound to `clientKey`.
bool handshakeEncapsulate(HandshakeCiphertext& ciphertext, CryptoKey& shared, const HandshakePublicKey& clientKey);

// Client side: recover the shared secret from KeyReply. X-Wing rejects a bad
// ciphertext implicitly - it returns a pseudorandom secret instead of an
// error - so a forged reply is caught by the echoed key hash, the signature
// and the session keys never authenticating, never here.
bool handshakeDecapsulate(CryptoKey& shared, const HandshakeKeyPair& keys, const HandshakeCiphertext& ciphertext);

// Digest of the client's Hello key, echoed in KeyReply so a stale or forged
// reply is dropped without a decapsulation attempt.
CryptoKey handshakeKeyHash(const HandshakePublicKey& key);

// Directional session keys for one candidate password. `shared` is the KEM
// secret; rx/tx are split off it by label and the password is mixed in
// afterwards, so guessing the key still leaves the password to break.
bool deriveClientSessionKeys(SessionKeys& out, const CryptoKey& shared, std::string_view password);
bool deriveServerSessionKeys(SessionKeys& out, const CryptoKey& shared, std::string_view password);
bool deriveManagedSessionKeys(SessionKeys& out, const CryptoKey& shared, bool host);

// Host long-term identity (ed25519). The secret key never leaves the host;
// the public key is registered with the master alongside the device id and
// reaches clients through LookupReply. The host signs its handshake key
// exchange with it, which closes the MITM hole the plaintext Hello/KeyReply
// exchange otherwise has against anyone in a position to relay or inject
// traffic (forwarder, network attacker) - only registration-time key swaps
// by the master itself remain, which client-side key pinning detects.
//
// The signature is what a quantum computer breaks first; it protects against
// impersonation, not against recording traffic today, so it is the later of
// the two upgrades.
inline constexpr size_t kIdentityPublicKeySize = 32;   // crypto_sign_PUBLICKEYBYTES
inline constexpr size_t kIdentitySecretKeySize = 64;   // crypto_sign_SECRETKEYBYTES
inline constexpr size_t kIdentitySignatureSize = 64;   // crypto_sign_BYTES

bool generateIdentityKeyPair(uint8_t pk[kIdentityPublicKeySize], uint8_t sk[kIdentitySecretKeySize]);
bool identitySign(uint8_t sig[kIdentitySignatureSize], std::span<const uint8_t> msg,
                  const uint8_t sk[kIdentitySecretKeySize]);
bool identityVerify(const uint8_t sig[kIdentitySignatureSize], std::span<const uint8_t> msg,
                    const uint8_t pk[kIdentityPublicKeySize]);

// Streaming 256-bit file digest (BLAKE2b-256 via libsodium). Used by uploads
// to verify the assembled file end to end without buffering it in memory.
class FileHasher {
public:
    FileHasher();
    ~FileHasher();
    FileHasher(FileHasher&&) noexcept;
    FileHasher& operator=(FileHasher&&) noexcept;
    FileHasher(const FileHasher&) = delete;
    FileHasher& operator=(const FileHasher&) = delete;

    void update(std::span<const uint8_t> data);
    void update(std::string_view text);
    CryptoKey finish();

private:
    struct State;
    std::unique_ptr<State> state_;
};

inline CryptoKey fileHash(std::span<const uint8_t> data) {
    FileHasher hasher;
    hasher.update(data);
    return hasher.finish();
}
inline CryptoKey fileHash(std::string_view text) {
    return fileHash({reinterpret_cast<const uint8_t*>(text.data()), text.size()});
}

// Encrypts/decrypts a whole datagram. The 12-byte packet header stays
// plaintext, is the AEAD associated data, and is also the nonce. Including
// the channel byte avoids nonce reuse across the independent per-channel
// sequence spaces. Both return the output size, or 0 on failure.
size_t encryptDatagram(std::span<uint8_t> out, std::span<const uint8_t> plain, const CryptoKey& key);
size_t decryptDatagram(std::span<uint8_t> out, std::span<const uint8_t> encrypted, const CryptoKey& key);

}  // namespace remoteflash
