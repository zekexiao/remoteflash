#include "remoteflash/crypto.h"

#include <sodium.h>

#include <cstring>

#include "remoteflash/protocol.h"
#include "remoteflash/session_grant.h"

namespace remoteflash {

namespace {

static_assert(kKemPublicKeySize == crypto_kem_xwing_PUBLICKEYBYTES, "Hello key size must match libsodium");
static_assert(kKemSecretKeySize == crypto_kem_xwing_SECRETKEYBYTES, "X-Wing secret key size must match libsodium");
static_assert(kKemCiphertextSize == crypto_kem_xwing_CIPHERTEXTBYTES, "KeyReply ciphertext size must match libsodium");
static_assert(kKemSharedSecretSize == crypto_kem_xwing_SHAREDSECRETBYTES, "KEM secret size must match libsodium");

// Each direction gets its own key off the one KEM secret. The peer derives the
// mirror image: the client's rx is the host's tx.
constexpr std::string_view kServerToClient = "remoteflash v6 s2c";
constexpr std::string_view kClientToServer = "remoteflash v6 c2s";
constexpr std::string_view kManagedServerToClient = "remoteflash v7 managed s2c";
constexpr std::string_view kManagedClientToServer = "remoteflash v7 managed c2s";

bool deriveDirectional(CryptoKey& out, const CryptoKey& shared, std::string_view label) {
    return crypto_generichash(out.data(), out.size(), reinterpret_cast<const unsigned char*>(label.data()),
                              label.size(), shared.data(), shared.size()) == 0;
}

bool mixPassword(CryptoKey& key, std::string_view password) {
    if (password.empty() || password.size() > crypto_generichash_KEYBYTES_MAX)
        return false;
    CryptoKey mixed{};
    if (crypto_generichash(mixed.data(), mixed.size(), key.data(), key.size(),
                           reinterpret_cast<const unsigned char*>(password.data()), password.size()) != 0)
        return false;
    key = mixed;
    sodium_memzero(mixed.data(), mixed.size());
    return true;
}

bool mixPassword(SessionKeys& keys, std::string_view password) {
    return mixPassword(keys.rx, password) && mixPassword(keys.tx, password);
}

auto grantProofMessage(const SessionGrantBytes& bytes, const SessionOpenMsg& open, const CryptoKey& handshakeHash) {
    constexpr std::string_view domain = "remoteflash v7 controller proof";
    std::array<uint8_t, domain.size() + 2 * kCryptoKeySize + kSessionOpenBodySize> message{};
    ByteWriter w(message);
    w.put(std::span(reinterpret_cast<const uint8_t*>(domain.data()), domain.size()), grantHash(bytes), handshakeHash,
          open.caps, open.allow, open.nonce);
    return message;
}

}  // namespace

bool cryptoInit() {
    static const bool ok = sodium_init() >= 0;
    return ok;
}

bool generateHandshakeKeyPair(HandshakeKeyPair& out) {
    if (!cryptoInit())
        return false;
    return crypto_kem_xwing_keypair(out.publicKey.data(), out.secretKey.data()) == 0;
}

uint32_t cryptoRandomUniform(uint32_t upperBound) {
    if (!cryptoInit() || upperBound == 0)
        return 0;
    return randombytes_uniform(upperBound);
}

bool handshakeEncapsulate(HandshakeCiphertext& ciphertext, CryptoKey& shared, const HandshakePublicKey& clientKey) {
    if (!cryptoInit())
        return false;
    return crypto_kem_xwing_enc(ciphertext.data(), shared.data(), clientKey.data()) == 0;
}

bool handshakeDecapsulate(CryptoKey& shared, const HandshakeKeyPair& keys, const HandshakeCiphertext& ciphertext) {
    if (!cryptoInit())
        return false;
    return crypto_kem_xwing_dec(shared.data(), ciphertext.data(), keys.secretKey.data()) == 0;
}

CryptoKey handshakeKeyHash(const HandshakePublicKey& key) {
    CryptoKey out{};
    if (!cryptoInit())
        return out;
    crypto_generichash(out.data(), out.size(), key.data(), key.size(), nullptr, 0);
    return out;
}

bool deriveClientSessionKeys(SessionKeys& out, const CryptoKey& shared, std::string_view password) {
    if (!cryptoInit())
        return false;
    if (!deriveDirectional(out.rx, shared, kServerToClient) || !deriveDirectional(out.tx, shared, kClientToServer))
        return false;
    return mixPassword(out, password);
}

bool deriveServerSessionKeys(SessionKeys& out, const CryptoKey& shared, std::string_view password) {
    if (!cryptoInit())
        return false;
    if (!deriveDirectional(out.rx, shared, kClientToServer) || !deriveDirectional(out.tx, shared, kServerToClient))
        return false;
    return mixPassword(out, password);
}

bool deriveManagedSessionKeys(SessionKeys& out, const CryptoKey& shared, bool host) {
    return cryptoInit() && deriveDirectional(out.rx, shared, host ? kManagedClientToServer : kManagedServerToClient) &&
           deriveDirectional(out.tx, shared, host ? kManagedServerToClient : kManagedClientToServer);
}

CryptoKey grantHash(std::span<const uint8_t> value) {
    CryptoKey out{};
    crypto_hash_sha256(out.data(), value.data(), value.size());
    return out;
}

CryptoKey grantHandshakeHash(const HandshakePublicKey& clientKey, const KeyReply& reply) {
    uint8_t transcript[kHandshakeTranscriptSize];
    buildHandshakeTranscript(transcript, clientKey, reply);
    return grantHash(transcript);
}

bool validateSessionGrant(const SessionGrantBytes& bytes, const GrantBinding& binding, uint64_t now,
                          SessionGrant& grant) {
    return parseSessionGrant(bytes, grant) && grant.issued <= now && now < grant.expires &&
           grant.issuer == grantHash(binding.issuerKey) && grant.deployment == binding.deployment &&
           grant.organization == binding.organization && grant.device == binding.device && grant.host == binding.host &&
           identityVerify(grant.signature.data(), std::span(bytes).first(kGrantSignedSize), binding.issuerKey.data());
}

bool signGrantProof(GrantProof& proof, const SessionGrantBytes& bytes, const SessionOpenMsg& open,
                    const CryptoKey& handshakeHash, const uint8_t secret[kIdentitySecretKeySize]) {
    return identitySign(proof.data(), grantProofMessage(bytes, open, handshakeHash), secret);
}

bool verifyGrantProof(const GrantProof& proof, const SessionGrantBytes& bytes, const SessionOpenMsg& open,
                      const CryptoKey& handshakeHash, const uint8_t controller[kIdentityPublicKeySize]) {
    return identityVerify(proof.data(), grantProofMessage(bytes, open, handshakeHash), controller);
}

size_t encryptDatagram(std::span<uint8_t> out, std::span<const uint8_t> plain, const CryptoKey& key) {
    if (!cryptoInit() || plain.size() < kPacketHeaderSize || plain.size() + kAeadTagSize > out.size())
        return 0;
    std::array<uint8_t, crypto_aead_chacha20poly1305_ietf_NPUBBYTES> nonce{};
    std::memcpy(nonce.data(), plain.data(), kPacketHeaderSize);
    unsigned long long cipherLen = 0;
    if (crypto_aead_chacha20poly1305_ietf_encrypt(
            out.data() + kPacketHeaderSize, &cipherLen, plain.data() + kPacketHeaderSize,
            static_cast<unsigned long long>(plain.size() - kPacketHeaderSize), plain.data(), kPacketHeaderSize, nullptr,
            nonce.data(), key.data()) != 0)
        return 0;
    std::memcpy(out.data(), plain.data(), kPacketHeaderSize);
    return kPacketHeaderSize + static_cast<size_t>(cipherLen);
}

size_t decryptDatagram(std::span<uint8_t> out, std::span<const uint8_t> encrypted, const CryptoKey& key) {
    if (!cryptoInit() || encrypted.size() < kPacketHeaderSize + kAeadTagSize || encrypted.size() < kAeadTagSize ||
        encrypted.size() - kAeadTagSize > out.size())
        return 0;
    std::array<uint8_t, crypto_aead_chacha20poly1305_ietf_NPUBBYTES> nonce{};
    std::memcpy(nonce.data(), encrypted.data(), kPacketHeaderSize);
    unsigned long long plainLen = 0;
    if (crypto_aead_chacha20poly1305_ietf_decrypt(out.data() + kPacketHeaderSize, &plainLen, nullptr,
                                                  encrypted.data() + kPacketHeaderSize,
                                                  static_cast<unsigned long long>(encrypted.size() - kPacketHeaderSize),
                                                  encrypted.data(), kPacketHeaderSize, nonce.data(), key.data()) != 0)
        return 0;
    std::memcpy(out.data(), encrypted.data(), kPacketHeaderSize);
    return kPacketHeaderSize + static_cast<size_t>(plainLen);
}

struct FileHasher::State {
    crypto_generichash_state hash{};
};

FileHasher::FileHasher() : state_(std::make_unique<State>()) {
    if (cryptoInit())
        crypto_generichash_init(&state_->hash, nullptr, 0, kCryptoKeySize);
}

FileHasher::~FileHasher() = default;
FileHasher::FileHasher(FileHasher&&) noexcept = default;
FileHasher& FileHasher::operator=(FileHasher&&) noexcept = default;

void FileHasher::update(std::span<const uint8_t> data) {
    if (!state_ || data.empty())
        return;
    crypto_generichash_update(&state_->hash, data.data(), static_cast<unsigned long long>(data.size()));
}

void FileHasher::update(std::string_view text) {
    update({reinterpret_cast<const uint8_t*>(text.data()), text.size()});
}

CryptoKey FileHasher::finish() {
    CryptoKey out{};
    if (state_)
        crypto_generichash_final(&state_->hash, out.data(), out.size());
    return out;
}

bool generateIdentityKeyPair(uint8_t pk[kIdentityPublicKeySize], uint8_t sk[kIdentitySecretKeySize]) {
    if (!cryptoInit())
        return false;
    crypto_sign_keypair(pk, sk);
    return true;
}

bool identitySign(uint8_t sig[kIdentitySignatureSize], std::span<const uint8_t> msg,
                  const uint8_t sk[kIdentitySecretKeySize]) {
    if (!cryptoInit())
        return false;
    unsigned long long sigLen = 0;
    return crypto_sign_detached(sig, &sigLen, msg.data(), static_cast<unsigned long long>(msg.size()), sk) == 0 &&
           sigLen == kIdentitySignatureSize;
}

bool identityVerify(const uint8_t sig[kIdentitySignatureSize], std::span<const uint8_t> msg,
                    const uint8_t pk[kIdentityPublicKeySize]) {
    if (!cryptoInit())
        return false;
    return crypto_sign_verify_detached(sig, msg.data(), static_cast<unsigned long long>(msg.size()), pk) == 0;
}

}  // namespace remoteflash
