#pragma once

#include <cstddef>
#include <cstdint>
#include <cstring>
#include <span>
#include <string_view>

// Control protocol v3 between remoteflash endpoints and the rendezvous/
// forwarding infrastructure. All integers little-endian except endpoint bytes,
// which are network order. Every control message starts with the 4-byte magic
// 'TFR3'; anything else is not ours. Deployment is v3-only: unknown magics are
// dropped, there is no TFR1/TFR2 fallback.
//
// The infrastructure splits into two independent programs:
//   remoteflash_master     - discovery only: host registrations, forwarder liveness,
//                   pairing coordination. Sees tiny control traffic, no video.
//   remoteflash_forwarder  - pure data plane: learns pairings from Bind messages and
//                   forwards opaque session records. Stateless about who is paired
//                   beyond the tokens it sees.
//
// Each program listens on UDP AND TCP at its default port (master 47810,
// forwarder 47811). The same message layouts ride both transports; the
// transport the message arrived on selects the registry the master consults,
// so a TCP query only ever pairs with TCP-registered hosts and TCP forwarders.
// TCP messages are record-framed (u16 length prefix, see record_framing.h)
// because TCP is a byte stream; UDP datagrams are one record each.
//
// Flow (UDP and TCP are structurally identical; TCP replaces the hole-punch
// machinery with the connection itself):
//   forwarder -> master: ForwarderHello{port, advertiseIp, ts, hmac[, load, region, hmac]} (every 5 s)
//   host      -> master: Register{id, identityKey}                  (every 10 s)
//   master    -> host:   RegisterAck{status[, signed RFP1 on managed success]} (resource_policy.h)
//   host      -> master: ResourcePolicyAck{device, serial, status, signature} on the same transport
//   client    -> master: LookupId{id}
//   master    -> client: LookupReply{status, token, forwarder, identityKey}
//   master    -> host:   PairOffer{token, forwarder} (UDP: pushed to the
//                        registration endpoint; TCP: on the registration connection)
//   master    -> both:   PeerInfo{peer public endpoint}  (UDP only, hole punch)
//   both      -> forwarder: Bind{token}  (UDP datagram / first TCP record)
//
// The token is a fresh 128-bit random value per lookup; presenting it is what
// authorizes an endpoint into the pairing. Passwords never reach either
// server: they are only keying material for the end-to-end handshake. In v3
// the host identity key is mandatory in Register and in a successful
// LookupReply: an unverifiable rendezvous no longer exists.
//
// Deployment credentials (all-or-nothing per rendezvous server):
//   access key     A Register/LookupId may carry an HMAC-SHA256 trailer keyed
//                  with the deployment's shared access key. This is the
//                  self-hosted gate that keeps a public rendezvous from being
//                  used as a free relay; the standalone forwarder requires it.
//   account        A Register carries a signed device certificate and a
//                  LookupId a signed session grant (session_grant.h). The
//                  account control plane issues both; the master verifies them
//                  offline with its ed25519 public key. Every remoteflash
//                  master runs in this mode and answers the untrailed open
//                  form with Unauthorized.
//
// Managed LookupReply/PairOffer carry a mandatory 32-byte credit token MAC
// (see buildCreditTokenMac in relay_auth.h). Bind must echo it unchanged.
namespace remoteflash::relay {

inline constexpr uint16_t kDefaultPort = 47810;           // remoteflash_master (UDP and TCP)
inline constexpr uint16_t kDefaultForwarderPort = 47811;  // remoteflash_forwarder (UDP and TCP)
// The master's NAT-probe UDP socket sits at master-port + 2. +1 is the
// forwarder default port, which coexists with the master in same-machine
// deployments. The probe is UDP-only by nature and keeps that offset in v3.
inline constexpr uint16_t kNatProbePortOffset = 2;
inline constexpr uint8_t kMagic[4] = {'T', 'F', 'R', '3'};
inline constexpr size_t kIdSize = 9;      // ASCII digits
inline constexpr size_t kTokenSize = 16;  // random bytes, pairing credential
inline constexpr size_t kIdentityKeySize = 32;  // ed25519 public key of a registered host

enum class Type : uint8_t {
    Register = 1,
    RegisterAck = 2,
    LookupId = 3,
    LookupReply = 4,
    PeerInfo = 6,
    Punch = 7,
    ForwarderHello = 8,
    PairOffer = 9,
    Bind = 10,
    NatProbe = 11,
    NatReply = 12,
    ResourcePolicyAck = 60,
    GrantStatus = 61, // host signed, see grant_revocation.h
    RevokeGrant = 62, // issuer signed
    FileBatchReport = 63, // host signed account-wide file transfer batch lifecycle
    FileBatchReply = 64, // issuer signed decision for a batch open (and acknowledgements)
};

enum class Status : uint8_t {
    Ok = 0,
    NotFound = 1,
    IdCollision = 2,
    NoForwarder = 3,  // host exists but no live forwarder on this transport
    Unauthorized = 4, // missing or invalid access key / account credential
    IdMismatch = 5,   // device id is bound to a different host identity key
};

// Auth trailer appended to Register/LookupId. AccessKey mode carries a random
// nonce and HMAC-SHA256 over the base message, trailer header and nonce; Account mode
// carries an account-signed device certificate (Register) or session grant
// (LookupId) whose own trailing signature covers the payload. The open form
// omits the trailer.
enum class AuthMode : uint8_t {
    None = 0,
    AccessKey = 1,
    Account = 2,
};

inline constexpr size_t kAuthModeSize = 1;
inline constexpr size_t kAuthTimestampSize = 8;
inline constexpr size_t kAuthPayloadLenSize = 2;
inline constexpr size_t kAuthHeaderSize = kAuthModeSize + kAuthTimestampSize + kAuthPayloadLenSize;
inline constexpr size_t kAccessKeyMacSize = 32;
inline constexpr size_t kAccessKeyNonceSize = 16;
inline constexpr size_t kAccountSignatureSize = 64;
inline constexpr size_t kRelayTokenMacSize = 32;

// The device certificate is the only fixed-size account payload on this wire:
// a Register is accepted only with a certificate of exactly this shape. A
// LookupId carries a session grant instead (session_grant.h).
inline constexpr uint8_t kDeviceCertType = 2;
inline constexpr size_t kDeviceCertSignedSize = 1 + kIdSize + kIdentityKeySize + 16 + 8 + 8;  // 74
inline constexpr size_t kDeviceCertSize = kDeviceCertSignedSize + kAccountSignatureSize;          // 138

inline constexpr size_t kAccessKeyAuthSize = kAuthHeaderSize + kAccessKeyNonceSize + kAccessKeyMacSize;
inline constexpr size_t kAuthTimestampSkewSec = 300;

inline constexpr size_t kHeaderSize = 5;  // magic + type
// Register is fixed-size in v3: the identity key is mandatory.
inline constexpr size_t kRegisterSize = kHeaderSize + kIdSize + kIdentityKeySize;
inline constexpr size_t kRegisterAccountSize = kRegisterSize + kAuthHeaderSize + kDeviceCertSize;
// Account Register appends a nonce and a host Ed25519 signature over all preceding bytes.
inline constexpr size_t kRegisterProofNonceSize = 16;
inline constexpr size_t kRegisterProofSize = kRegisterProofNonceSize + kAccountSignatureSize;
inline constexpr size_t kRegisterAckSize = kHeaderSize + 1;
// ResourcePolicyAck: header, device[9], revision LE64, status (0 applied / 1 failed), host signature.
inline constexpr size_t kResourcePolicyAckSize = 87;
// FileBatchReport: TFR3 | type | device[9] | batch[16] | direction | state |
// declared LE64 | bytes LE64 | unix LE64 | host signature[64].
// direction: 0 upload, 1 download. state: 0 open, 1 active, 2 completed,
// 3 cancelled, 4 failed. bytes is the cumulative settled byte count.
inline constexpr size_t kFileBatchReportSignedSize = 56;
inline constexpr size_t kFileBatchReportSize = kFileBatchReportSignedSize + 64;
// FileBatchReply: TFR3 | type | device[9] | batch[16] | direction | decision | reason |
// declared LE64 | reportTimestamp LE64 | issued LE64 | issuer signature[64].
// decision: 0 accepted, 1 rejected. The reply is written by the trusted master
// only after it has verified and recorded the host's signed report. Binding all
// request fields plus fresh issued/report timestamps prevents a captured reply
// from admitting another device, batch direction or declared size.
inline constexpr size_t kFileBatchReplySignedSize = 57;
inline constexpr size_t kFileBatchReplySize = kFileBatchReplySignedSize + 64;
enum class FileBatchDecision : uint8_t {
    Accepted = 0,
    Rejected = 1,
};
enum class FileBatchReason : uint8_t {
    None = 0,
    Quota = 1,
    Policy = 2,
    Invalid = 3,
    Unavailable = 4,
};
inline constexpr size_t kLookupIdSize = kHeaderSize + kIdSize;
inline constexpr size_t kLookupReplySize = kHeaderSize + 1;  // failure form
// Successful lookup: status + token + forwarder endpoint (IPv4 address + port,
// network order) + the host identity key. Fixed size; the key is mandatory.
// The *MacSize variants append a 32-byte token HMAC between token and endpoint.
inline constexpr size_t kLookupReplyOkSize = kHeaderSize + 1 + kTokenSize + 6 + kIdentityKeySize;
inline constexpr size_t kLookupReplyOkMacSize = kLookupReplyOkSize + kRelayTokenMacSize;
inline constexpr size_t kPairOfferSize = kHeaderSize + kTokenSize + 6;
inline constexpr size_t kPairOfferMacSize = kPairOfferSize + kRelayTokenMacSize;
inline constexpr size_t kBindSize = kHeaderSize + kTokenSize;
inline constexpr size_t kBindMacSize = kBindSize + kRelayTokenMacSize;
inline constexpr size_t kPeerInfoSize = kHeaderSize + 6;
inline constexpr size_t kPunchSize = kHeaderSize;

// Decoded account payloads. Signature verification lives in relay_auth.h;
// these only reject wrong sizes/types.
struct DeviceCertFields {
    char deviceId[kIdSize] = {};
    uint8_t hostKey[kIdentityKeySize] = {};
    uint8_t tenantId[16] = {};
    uint64_t issuedAt = 0;
    uint64_t notAfter = 0;
};

inline uint64_t readLe64(const uint8_t* p) {
    uint64_t v = 0;
    for (int i = 0; i < 8; ++i)
        v |= static_cast<uint64_t>(p[i]) << (8 * i);
    return v;
}

inline uint16_t readLe16(const uint8_t* p) {
    return static_cast<uint16_t>(p[0] | (p[1] << 8));
}

inline size_t decodeDeviceCert(const uint8_t* p, size_t n, DeviceCertFields& out) {
    if (n != kDeviceCertSize || p[0] != kDeviceCertType)
        return 0;
    std::memcpy(out.deviceId, p + 1, kIdSize);
    std::memcpy(out.hostKey, p + 1 + kIdSize, kIdentityKeySize);
    std::memcpy(out.tenantId, p + 1 + kIdSize + kIdentityKeySize, 16);
    out.issuedAt = readLe64(p + 1 + kIdSize + kIdentityKeySize + 16);
    out.notAfter = readLe64(p + 1 + kIdSize + kIdentityKeySize + 16 + 8);
    return kDeviceCertSize;
}

// Authenticated registration: port + advertise-ip + unix timestamp (8 LE) +
// HMAC-SHA256 over everything after the type byte, keyed with the shared
// forwarder secret. This prefix alone is never sufficient for registration.
inline constexpr size_t kForwarderHelloSize = kHeaderSize + 2 + 4 + 8 + 32;

inline bool isControl(const uint8_t* data, size_t size) {
    return size >= 4 && std::memcmp(data, kMagic, 4) == 0;
}

inline bool validId(const char* id) {
    for (size_t i = 0; i < kIdSize; ++i)
        if (id[i] < '0' || id[i] > '9')
            return false;
    return true;
}

struct FileBatchReplyView {
    const uint8_t* device = nullptr;   // kIdSize ASCII digits
    const uint8_t* batchId = nullptr;  // 16 bytes
    uint8_t direction = 0;             // 0 upload, 1 download
    uint8_t decision = 0;              // FileBatchDecision
    uint8_t reason = 0;                // FileBatchReason
    uint64_t declared = 0;
    uint64_t reportTimestamp = 0;
    uint64_t issued = 0;
};

inline bool readFileBatchReply(const uint8_t* data, size_t n, FileBatchReplyView& out) {
    out = {};
    if (n != kFileBatchReplySize || !isControl(data, n) || static_cast<Type>(data[4]) != Type::FileBatchReply)
        return false;
    out.device = data + 5;
    if (!validId(reinterpret_cast<const char*>(out.device)))
        return false;
    out.batchId = data + 14;
    out.direction = data[30];
    out.decision = data[31];
    out.reason = data[32];
    if (out.direction > 1 || out.decision > static_cast<uint8_t>(FileBatchDecision::Rejected) ||
        out.reason > static_cast<uint8_t>(FileBatchReason::Unavailable))
        return false;
    out.declared = readLe64(data + 33);
    out.reportTimestamp = readLe64(data + 41);
    out.issued = readLe64(data + 49);
    return true;
}

inline size_t writeRegister(uint8_t* out, const char id[kIdSize], const uint8_t hostKey[kIdentityKeySize]) {
    std::memcpy(out, kMagic, 4);
    out[4] = static_cast<uint8_t>(Type::Register);
    std::memcpy(out + 5, id, kIdSize);
    std::memcpy(out + 5 + kIdSize, hostKey, kIdentityKeySize);
    return kRegisterSize;
}

inline size_t writeLookupId(uint8_t* out, const char id[kIdSize]) {
    std::memcpy(out, kMagic, 4);
    out[4] = static_cast<uint8_t>(Type::LookupId);
    std::memcpy(out + 5, id, kIdSize);
    return kLookupIdSize;
}

inline size_t writeRegisterAck(uint8_t* out, Status status) {
    std::memcpy(out, kMagic, 4);
    out[4] = static_cast<uint8_t>(Type::RegisterAck);
    out[5] = static_cast<uint8_t>(status);
    return kRegisterAckSize;
}

// IPv4 endpoint as observed by the master: 4 address bytes (network order) +
// 2 port bytes (network order). UDP only: sent to both sides of a fresh
// pairing so they can attempt hole punching; TCP sessions never need it.
inline size_t writePeerInfo(uint8_t* out, const uint8_t ipNbo[4], const uint8_t portNbo[2]) {
    std::memcpy(out, kMagic, 4);
    out[4] = static_cast<uint8_t>(Type::PeerInfo);
    std::memcpy(out + 5, ipNbo, 4);
    std::memcpy(out + 9, portNbo, 2);
    return kPeerInfoSize;
}

inline size_t writePunch(uint8_t* out) {
    std::memcpy(out, kMagic, 4);
    out[4] = static_cast<uint8_t>(Type::Punch);
    return kPunchSize;
}

inline size_t writeLookupReply(uint8_t* out, Status status) {
    std::memcpy(out, kMagic, 4);
    out[4] = static_cast<uint8_t>(Type::LookupReply);
    out[5] = static_cast<uint8_t>(status);
    return kLookupReplySize;
}

inline size_t writeLookupReplyOk(uint8_t* out, const uint8_t token[kTokenSize], const uint8_t fwdIpNbo[4],
                                 const uint8_t fwdPortNbo[2], const uint8_t hostKey[kIdentityKeySize],
                                 const uint8_t* tokenMac = nullptr) {
    std::memcpy(out, kMagic, 4);
    out[4] = static_cast<uint8_t>(Type::LookupReply);
    out[5] = static_cast<uint8_t>(Status::Ok);
    size_t off = 6;
    std::memcpy(out + off, token, kTokenSize);
    off += kTokenSize;
    if (tokenMac) {
        std::memcpy(out + off, tokenMac, kRelayTokenMacSize);
        off += kRelayTokenMacSize;
    }
    std::memcpy(out + off, fwdIpNbo, 4);
    std::memcpy(out + off + 4, fwdPortNbo, 2);
    off += 6;
    std::memcpy(out + off, hostKey, kIdentityKeySize);
    return off + kIdentityKeySize;
}

inline size_t writePairOffer(uint8_t* out, const uint8_t token[kTokenSize], const uint8_t fwdIpNbo[4],
                             const uint8_t fwdPortNbo[2], const uint8_t* tokenMac = nullptr) {
    std::memcpy(out, kMagic, 4);
    out[4] = static_cast<uint8_t>(Type::PairOffer);
    size_t off = 5;
    std::memcpy(out + off, token, kTokenSize);
    off += kTokenSize;
    if (tokenMac) {
        std::memcpy(out + off, tokenMac, kRelayTokenMacSize);
        off += kRelayTokenMacSize;
    }
    std::memcpy(out + off, fwdIpNbo, 4);
    std::memcpy(out + off + 4, fwdPortNbo, 2);
    return off + 6;
}

inline size_t writeBind(uint8_t* out, const uint8_t token[kTokenSize], const uint8_t* tokenMac = nullptr) {
    std::memcpy(out, kMagic, 4);
    out[4] = static_cast<uint8_t>(Type::Bind);
    std::memcpy(out + 5, token, kTokenSize);
    if (tokenMac) {
        std::memcpy(out + 5 + kTokenSize, tokenMac, kRelayTokenMacSize);
        return kBindMacSize;
    }
    return kBindSize;
}

class Binding {
public:
    explicit operator bool() const { return present_; }
    bool matches(const uint8_t* token) const { return present_ && std::memcmp(token_, token, kTokenSize) == 0; }

    void assign(const uint8_t* token, const uint8_t* mac) {
        std::memcpy(token_, token, kTokenSize);
        if (mac)
            std::memcpy(mac_, mac, kRelayTokenMacSize);
        hasMac_ = mac != nullptr;
        present_ = true;
    }

    template <typename Send>
    decltype(auto) send(Send sendRecord) const {
        uint8_t record[kBindMacSize];
        const size_t size = writeBind(record, token_, hasMac_ ? mac_ : nullptr);
        return sendRecord(std::span<const uint8_t>{record, size});
    }

private:
    uint8_t token_[kTokenSize] = {};
    uint8_t mac_[kRelayTokenMacSize] = {};
    bool hasMac_ = false;
    bool present_ = false;
};

// ---------------------------------------------------------------------------
// Readers for the messages an endpoint consumes. The wire form is the same on
// UDP datagrams and TCP records; callers only need isControl plus the size.
// ---------------------------------------------------------------------------

struct PairOfferView {
    const uint8_t* token = nullptr;     // kTokenSize bytes
    const uint8_t* tokenMac = nullptr;  // null when the master has no secret
    uint8_t fwdIpNbo[4] = {};
    uint8_t fwdPortNbo[2] = {};
};

inline bool readPairOffer(const uint8_t* data, size_t n, PairOfferView& out) {
    if (n < kPairOfferSize || !isControl(data, n) || static_cast<Type>(data[4]) != Type::PairOffer)
        return false;
    out = {};
    size_t off = 5;
    out.token = data + off;
    off += kTokenSize;
    if (n >= kPairOfferMacSize) {
        out.tokenMac = data + off;
        off += kRelayTokenMacSize;
    }
    std::memcpy(out.fwdIpNbo, data + off, 4);
    std::memcpy(out.fwdPortNbo, data + off + 4, 2);
    return true;
}

struct LookupReplyView {
    Status status = Status::NotFound;
    const uint8_t* token = nullptr;
    const uint8_t* tokenMac = nullptr;
    uint8_t fwdIpNbo[4] = {};
    uint8_t fwdPortNbo[2] = {};
    const uint8_t* hostKey = nullptr;  // kIdentityKeySize bytes
};

inline bool readLookupReply(const uint8_t* data, size_t n, LookupReplyView& out) {
    out = {};
    if (n < kLookupReplySize || !isControl(data, n) || static_cast<Type>(data[4]) != Type::LookupReply)
        return false;
    out.status = static_cast<Status>(data[5]);
    if (out.status != Status::Ok)
        return true;  // failure form: header + status only
    if (n < kLookupReplyOkSize)
        return false;
    size_t off = 6;
    out.token = data + off;
    off += kTokenSize;
    if (n >= kLookupReplyOkMacSize) {
        out.tokenMac = data + off;
        off += kRelayTokenMacSize;
    }
    std::memcpy(out.fwdIpNbo, data + off, 4);
    std::memcpy(out.fwdPortNbo, data + off + 4, 2);
    off += 6;
    out.hostKey = data + off;
    return true;
}

struct PeerInfoView {
    uint8_t ipNbo[4] = {};
    uint8_t portNbo[2] = {};
};

inline bool readPeerInfo(const uint8_t* data, size_t n, PeerInfoView& out) {
    if (n < kPeerInfoSize || !isControl(data, n) || static_cast<Type>(data[4]) != Type::PeerInfo)
        return false;
    std::memcpy(out.ipNbo, data + 5, 4);
    std::memcpy(out.portNbo, data + 9, 2);
    return true;
}

// listenPortNbo: the forwarder's data-plane port. advertiseIpNbo: all-zero to
// mean "use the source of this message", otherwise an explicit public IPv4
// for deployments behind 1:1 NAT. The caller fills the trailing timestamp
// (8 bytes LE unix seconds at kForwarderHelloTsOffset) and HMAC-SHA256 keyed
// with the required shared secret (32 bytes at kForwarderHelloHmacOffset).
inline constexpr size_t kForwarderHelloTsOffset = kHeaderSize + 6;
inline constexpr size_t kForwarderHelloHmacOffset = kForwarderHelloTsOffset + 8;

inline size_t writeForwarderHello(uint8_t* out, const uint8_t listenPortNbo[2], const uint8_t advertiseIpNbo[4]) {
    std::memcpy(out, kMagic, 4);
    out[4] = static_cast<uint8_t>(Type::ForwarderHello);
    std::memcpy(out + 5, listenPortNbo, 2);
    std::memcpy(out + 7, advertiseIpNbo, 4);
    std::memset(out + kForwarderHelloTsOffset, 0, 8 + 32);
    return kForwarderHelloSize;
}

// Mandatory signed ForwarderHello extension. Version 2 requires credit-based
// forwarding on both transports. Base-only and v1 workers cannot be scheduled.
//   [51] u8 kForwarderHelloExtVersion
//   [52] u16 BE active relay pairings (saturating)
//   [54] u8 region length (0..kMaxRegionSize), then the region [A-Za-z0-9._-]
//   [..] HMAC-SHA256 over everything after the type byte up to this field
//        (base HMAC included), keyed like the base hello.
inline constexpr uint8_t kForwarderHelloExtVersion = 2;
inline constexpr size_t kMaxRegionSize = 32;
inline constexpr size_t kForwarderHelloExtMinSize = kForwarderHelloSize + 4 + 32;  // 87
inline constexpr size_t kForwarderHelloExtMaxSize = kForwarderHelloExtMinSize + kMaxRegionSize;  // 119

inline bool validRegion(std::string_view region) {
    if (region.size() > kMaxRegionSize)
        return false;
    for (const char c : region)
        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '.' || c == '_' ||
              c == '-'))
            return false;
    return true;
}

// Writes the extension after a base hello in `out` (which must hold
// kForwarderHelloExtMaxSize bytes) and returns the total size. The caller signs
// the base hello first, then fills the trailing 32-byte HMAC.
inline size_t writeForwarderHelloExt(uint8_t* out, uint16_t activePairs, std::string_view region) {
    if (!validRegion(region))
        region = {};
    uint8_t* p = out + kForwarderHelloSize;
    p[0] = kForwarderHelloExtVersion;
    p[1] = static_cast<uint8_t>(activePairs >> 8);
    p[2] = static_cast<uint8_t>(activePairs & 0xff);
    p[3] = static_cast<uint8_t>(region.size());
    if (!region.empty())
        std::memcpy(p + 4, region.data(), region.size());
    std::memset(p + 4 + region.size(), 0, 32);
    return kForwarderHelloExtMinSize + region.size();
}

// NAT behavior probing (STUN-lite, UDP only). The master listens on a second
// UDP socket at port+2 purely for this. A probe carries a random 4-byte
// cookie; the reply echoes it plus the source endpoint the master observed
// (network order).
// - Probe sent to the main port is answered from the main port, and a copy is
//   also sent from the secondary socket: receiving that copy proves the NAT
//   passes unsolicited inbound traffic (endpoint-independent filtering).
// - Probing both ports from one local socket and comparing the observed
//   endpoints detects endpoint-dependent mapping (symmetric NAT), where hole
//   punching cannot work.
inline constexpr size_t kNatProbeSize = kHeaderSize + 4;
inline constexpr size_t kNatReplySize = kHeaderSize + 4 + 6;

inline size_t writeNatProbe(uint8_t* out, const uint8_t cookie[4]) {
    std::memcpy(out, kMagic, 4);
    out[4] = static_cast<uint8_t>(Type::NatProbe);
    std::memcpy(out + 5, cookie, 4);
    return kNatProbeSize;
}

inline size_t writeNatReply(uint8_t* out, const uint8_t cookie[4], const uint8_t ipNbo[4], const uint8_t portNbo[2]) {
    std::memcpy(out, kMagic, 4);
    out[4] = static_cast<uint8_t>(Type::NatReply);
    std::memcpy(out + 5, cookie, 4);
    std::memcpy(out + 9, ipNbo, 4);
    std::memcpy(out + 13, portNbo, 2);
    return kNatReplySize;
}

}  // namespace remoteflash::relay
