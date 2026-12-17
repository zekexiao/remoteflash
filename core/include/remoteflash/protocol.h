#pragma once

#include <algorithm>
#include <array>
#include <cstddef>
#include <cstdint>
#include <cstring>
#include <optional>
#include <span>
#include <string>
#include <string_view>
#include <vector>

#include "remoteflash/crypto.h"

// Wire format v5 (managed v6 authorization records in session_grant.h).
// All integers are little-endian.
//
// UDP datagram = PacketHeader (12 bytes, plaintext; AEAD associated data and
// nonce) + channel payload (+ 16 byte AEAD tag once encrypted), total cap
// 1200 bytes: the IPv6 minimum MTU minus IP and UDP headers, which also covers
// WireGuard tunnels and every stacked encapsulation below that. On TCP the same
// records travel length-framed: u16 record size, 1..1200 (see
// record_framing.h); the session handshake and crypto rules are identical on
// both transports.
//
// The key exchange is X-Wing (ML-KEM-768 + X25519). The KEM key and
// ciphertext do not fit one datagram, so the handshake messages travel as
// HandshakePart slices; see the Hello/KeyReply constants below. The signed
// KeyReply carries the host's ed25519 identity key, so a direct connection (no
// master to vouch for the key) can pin it on first use. The version is a clean
// cut: endpoints that speak a different version must not be paired.
// Infrastructure messages use the TFR3 magic (relay_protocol.h).
namespace remoteflash {

inline constexpr uint16_t kDefaultPort = 47800;
inline constexpr uint8_t kProtocolVersion = 5;
inline constexpr size_t kMaxDatagram = 1200;
inline constexpr size_t kPacketHeaderSize = 12;
inline constexpr size_t kVideoHeaderSize = 24;
inline constexpr size_t kAeadTagSize = 16;
inline constexpr size_t kMaxVideoPayload = kMaxDatagram - kPacketHeaderSize - kVideoHeaderSize - kAeadTagSize;
inline constexpr size_t kMaxFrameSize = 64u * 1024 * 1024;

enum class Channel : uint8_t { Control = 0, Video = 1, Audio = 2, Input = 3 };
enum class FrameType : uint8_t { Delta = 0, Key = 1 };
enum class Codec : uint8_t { H264 = 0, Hevc = 1 };

// Control channel message types. v3 removes the old bulk Input channel (5):
// input now runs as the ordered reliable InputOp stream plus a realtime
// PointerMove datagram, and adds the full-load path probe (13..16).
// clang-format off
enum class ControlType : uint8_t {
    Hello = 1, Ping = 2, Pong = 3, Nack = 4, KeyReply = 6, Feedback = 7, CursorPos = 8,
    ReliableChunk = 9, ReliableAck = 10, Bye = 11, PointerMove = 12,
    ProbeRequest = 13, ProbeSent = 14, ProbeData = 15, ProbeAck = 16,
    SwitchPath = 17, SwitchAck = 18,
};

// Application payloads carried inside ReliableChunk messages: the first byte
// of the reassembled message selects the consumer.
enum class ReliableApp : uint8_t {
    SessionOpen = 1, AllowUpdate = 2, SessionConfig = 3, FileMeta = 4, FileChunk = 5,
    InputOp = 6, ClipUpdate = 7, ClipResult = 8, FileResult = 9, PasteResult = 10,
    MediaInfo = 11,  // host -> client: what the capture/encoder hardware can actually do
    FileResume = 12, // host -> client: which chunks of an upload it already holds
    HostInfo = 13,   // host -> client: runtime info (version, capture, encoder, local IP)
    ManagedOpen = 14, // controller -> managed host only
    // File browser, additive on top of the upload tags above. A peer that does
    // not know a tag drops it, and the client only offers the matching
    // permission bits to a host whose SessionOpen reply advertises them, so an
    // older endpoint never sees an unknown bit or an unknown tag.
    DirList = 15,       // client -> host: list one directory
    DirListResult = 16, // host -> client: one page of a listing, `last` ends it
    FileGet = 17,       // client -> host: start or resume a download
    FileGetMeta = 18,   // host -> client: download status, size and name
    FileData = 19,      // host -> client: one chunk of a download
    FileAck = 20,       // client -> host: a download chunk was written
    FileCtl = 21,       // client -> host: cancel, pause or resume a transfer
    FileOp = 22,        // client -> host: delete, rename, mkdir
    FileOpResult = 23,  // host -> client: result of one FileOp
    HostStatus = 24,    // host -> activated client: read-only system metadata
    VirtualDisplayRequest = 25, // client -> host: requestId(4 LE, nonzero), action(1)
    VirtualDisplayResult = 26,  // host -> client: requestId(4 LE, nonzero), status(1), active(0/1)
    MonitorListRequest = 27,    // client -> host: requestId(4 LE, nonzero)
    MonitorListResult = 28,     // host -> client: requestId(4), status(1), count(1), entries
    MonitorSwitchRequest = 29,  // client -> host: requestId(4), index(1)
    MonitorSwitchResult = 30,   // host -> client: requestId(4), status(1)
    // Short-lived credential a host issues over the encrypted channel for
    // reconnects after a temporary password rotated. A client that does not
    // advertise kCapReconnect never receives it; older endpoints ignore it.
    ReconnectCredential = 31,   // host -> client: ttlSec(4 LE), len(1), credential
    // Clipboard file copy. A peer only sends these after both sides advertise
    // kCapClipFiles and the matching directional clipboard permission holds.
    ClipFileGet = 32,           // client -> host: auth, transferId(4), clock(8), index(4)
    ClipFilePull = 33,          // host -> client: auth, fileId(4), clock(8), index(4)
    // Sent by the host after an upload whose FileMeta carried a hash has been
    // fully received and verified. Older endpoints never see it (gated by
    // kCapFileHash).
    FileVerifyResult = 34,      // host -> client: fileId(4), status(1)
};
// clang-format on

// Caps and Allow share one bit definition. Caps answer
// "what can this adapter do at all", Allow answers "what is this session
// allowed to do right now". Actual usability is
// capsIntersection & localAllow & remoteAllow, with bit 5 gated by bit 3.
inline constexpr uint32_t kCapKeyPhysical = 1u << 0;   // HID keyboard inject
inline constexpr uint32_t kCapTextEdit = 1u << 1;      // IME committed text
inline constexpr uint32_t kCapPointer = 1u << 2;       // absolute pointer, buttons, wheel
inline constexpr uint32_t kCapClipToHost = 1u << 3;    // client -> host clipboard write
inline constexpr uint32_t kCapClipFromHost = 1u << 4;  // host -> client clipboard write
inline constexpr uint32_t kCapPasteVersioned = 1u << 5; // Paste of a named clipboard version
inline constexpr uint32_t kCapFileUpload = 1u << 6;    // client -> host file transfer
inline constexpr uint32_t kCapFileBrowse = 1u << 8;    // list host directories, download files
inline constexpr uint32_t kCapFileModify = 1u << 9;    // delete, rename, create directories
// Every bit an Allow may carry: bits 0..6 and 8..9. Bit 7 is deliberately
// absent - it is the capability-only clip PNG bit below and must never be
// allowed through Allow.
inline constexpr uint32_t kCapsDefined = ((1u << 10) - 1) & ~(1u << 7);
// Capability only: never put this bit in Allow. Image transfer also requires
// the existing directional clipboard permission, including on managed hosts.
inline constexpr uint32_t kCapClipPng = 1u << 7;
// Host capability only. Both physical keyboard and pointer permissions are required.
inline constexpr uint32_t kCapVirtualDisplay = 1u << 10;
// Host capability only: the host can list and switch its existing displays.
// Never put this bit in Allow; the host gates it on keyboard + pointer control.
inline constexpr uint32_t kCapMonitorSwitch = 1u << 11;
// Capability only: the endpoint understands ReconnectCredential. Both sides
// advertise it so a new host only issues credentials to a client that can use
// them (and can present them to an old host harmlessly). Never put in Allow.
inline constexpr uint32_t kCapReconnect = 1u << 12;
// Host capability only: the host can inject a Secure Attention Sequence
// (Ctrl+Alt+Del) through InputOpKind::SecureAttention. Never put in Allow.
inline constexpr uint32_t kCapSecureAttention = 1u << 13;
// Capability only: clipboard file lists with delayed content transfer. Never
// put this bit in Allow; file transfer stays gated by the directional
// clipboard permissions (and never grants file-browser keys).
inline constexpr uint32_t kCapClipFiles = 1u << 14;
// Capability only: FileMeta carries the optional flags/hash fields and uploads
// wait for FileVerifyResult.
inline constexpr uint32_t kCapFileHash = 1u << 15;
// Capability only: clipboard HTML mode (Android rich text).
inline constexpr uint32_t kCapClipHtml = 1u << 16;

// Client endpoint capabilities by platform. Android supports clipboard PNG
// and rich text but not Windows file-drop clipboard; Windows desktop supports
// PNG, file clipboard and HTML; other desktops support PNG only. File hashing
// is shared by every client. Capability bits never enter Allow.
inline constexpr uint32_t clientPlatformCaps(bool android, bool windows) {
    uint32_t caps = kCapsDefined | kCapReconnect | kCapFileHash | kCapClipPng;
    if (android)
        caps |= kCapClipHtml;
    else if (windows)
        caps |= kCapClipFiles | kCapClipHtml;
    return caps;
}

enum class VirtualDisplayAction : uint8_t { Add = 1, Restore = 2 };
enum class VirtualDisplayStatus : uint8_t {
    Ok = 0,
    Denied = 1,
    Busy = 2,
    DriverUnavailable = 3,
    Failed = 4,
    Pending = 5,
    Conflict = 6
};
struct VirtualDisplayRequestMsg {
    uint32_t requestId;
    VirtualDisplayAction action;
};
struct VirtualDisplayResultMsg {
    uint32_t requestId;
    VirtualDisplayStatus status;
    bool active;
};

// Monitor enumeration/switch (host-only capability kCapMonitorSwitch).
// MonitorListResult payload: requestId(4) status(1) count(1) entries{...}
//   entry: index(1) flags(1) width(2) height(2) left/top/right/bottom(4 each)
//          nameLen(1) name(UTF-8)
// MonitorSwitchRequest payload: requestId(4) index(1)
// MonitorSwitchResult payload: requestId(4) status(1)
inline constexpr uint8_t kMonitorFlagPrimary = 1u << 0;
inline constexpr uint8_t kMonitorFlagCurrent = 1u << 1;
inline constexpr size_t kMonitorMaxCount = 16;
inline constexpr size_t kMonitorNameMaxBytes = 64;
inline constexpr size_t kMonitorEntryFixedSize = 1 + 1 + 2 + 2 + 4 + 4 + 4 + 4 + 1;
inline constexpr size_t kMonitorListResultMax =
    1 + 4 + 1 + 1 + kMonitorMaxCount * (kMonitorEntryFixedSize + kMonitorNameMaxBytes);

enum class MonitorListStatus : uint8_t { Ok = 0, Denied = 1, Busy = 2, Failed = 3 };
enum class MonitorSwitchStatus : uint8_t { Ok = 0, Denied = 1, Busy = 2, Failed = 3, NotFound = 4, Conflict = 5 };

struct MonitorListRequestMsg {
    uint32_t requestId = 0;
};
struct MonitorEntry {
    uint8_t index = 0;
    uint8_t flags = 0;  // kMonitorFlagPrimary | kMonitorFlagCurrent
    uint16_t width = 0;
    uint16_t height = 0;
    int32_t left = 0;
    int32_t top = 0;
    int32_t right = 0;
    int32_t bottom = 0;
    std::string name;  // legal UTF-8, 1..kMonitorNameMaxBytes, no NUL
};
struct MonitorListResultMsg {
    uint32_t requestId = 0;
    MonitorListStatus status = MonitorListStatus::Ok;
    std::vector<MonitorEntry> monitors;
};
struct MonitorSwitchRequestMsg {
    uint32_t requestId = 0;
    uint8_t index = 0;
};
struct MonitorSwitchResultMsg {
    uint32_t requestId = 0;
    MonitorSwitchStatus status = MonitorSwitchStatus::Ok;
};

// The auth prefix carried by every permission-gated reliable message: the
// sender's own allow revision and the receiver revision the sender believes
// in. Both are u64.
struct AllowAuth {
    uint64_t senderAllowRev = 0;
    uint64_t receiverAllowRev = 0;
};
inline constexpr size_t kAllowAuthSize = 16;

// ---------------------------------------------------------------------------
// SessionOpen / AllowUpdate / SessionConfig
// ---------------------------------------------------------------------------

// Bidirectional, same layout both directions; the direction distinguishes
// request from the host's reply. Implicit initial authorization revision 1.
// `nonce` is chosen by the client and echoed by the host. A standby path
// carries it in SwitchPath, which is how the host knows the path belongs to
// the same session rather than to another client that shares the password.
struct SessionOpenMsg {
    uint32_t caps = 0;
    uint32_t allow = 0;
    uint64_t nonce = 0;
};
inline constexpr size_t kSessionOpenBodySize = 16;

struct AllowUpdateMsg {
    uint64_t revision = 0;  // starts at 2 for the first update
    uint32_t allow = 0;
};
inline constexpr size_t kAllowUpdateBodySize = 12;

// Preference values. Codec values mirror Codec (H264 = 0, Hevc = 1); the
// 0xFF sentinel is "let the host pick". Chroma is explicit because gray is a
// client requirement (low-latency mode), not a host policy.
inline constexpr uint8_t kMediaCodecAuto = 0xFF;
inline constexpr uint8_t kMediaChromaAuto = 0;     // host picks 4:2:0
inline constexpr uint8_t kMediaChromaYuv420 = 1;
inline constexpr uint8_t kMediaChromaYuv444 = 2;
inline constexpr uint8_t kMediaChromaGray = 3;

// Client-driven media requirement, full overwrite, revision monotonic from 1.
// Independent of the authorization revision. Every field describes what the
// client wants, not what the host can do: the host clamps against its own
// hardware/encoder capabilities and reports them in MediaInfo. Zero means "no
// client requirement" for the numeric caps, so a later configuration that
// removes a cap really restores the host's ceiling.
struct SessionConfigMsg {
    uint64_t revision = 0;
    uint32_t bitrateCapMbps = 0;  // 0 = no client cap
    uint16_t fpsCap = 0;          // 0 = no client cap
    uint8_t codec = kMediaCodecAuto;
    uint8_t chroma = kMediaChromaAuto;
};
inline constexpr size_t kSessionConfigBodySize = 16;

// Host media capabilities (MediaInfo). Codec bits reuse kCodecCapH264/Hevc;
// chroma bits use their own mask because the encoder cap is reported as a
// single chroma capability rather than per-codec.
inline constexpr uint8_t kChromaCapYuv420 = 1 << 0;
inline constexpr uint8_t kChromaCapYuv444 = 1 << 1;
inline constexpr uint8_t kChromaCapGray = 1 << 2;

// Host -> client after SessionOpen: the encoder/capture ceilings the client
// picks its requirements within. Zero maxFps or maxVideoKbps means no fixed cap.
// maxBitrateMbps is only an integer menu hint, never the exact rate.
inline constexpr uint8_t kMediaOriginal = 1 << 0;
inline constexpr uint8_t kMediaCustomQuality = 1 << 1;
inline constexpr uint8_t kMediaCustomFps = 1 << 2;
struct MediaInfoMsg {
    uint8_t codecCaps = 0;
    uint8_t chromaCaps = 0;
    uint16_t maxFps = 0;
    uint16_t maxBitrateMbps = 0;
    uint32_t maxVideoKbps = 0;
    uint8_t policyOptions = kMediaOriginal | kMediaCustomQuality | kMediaCustomFps;
};
inline constexpr size_t kMediaInfoBodySize = 11;

// Host -> client runtime metadata shown in the HUD. Each field is a short
// UTF-8 string length-prefixed with a u8 (capped at kHostInfoMaxFieldBytes).
inline constexpr size_t kHostInfoMaxFieldBytes = 64;
struct HostInfoMsg {
    std::string version;
    std::string capture;
    std::string encoder;
    std::string hostIp;
};

// Host -> client reconnect credential. `ttlSec` is relative to receipt (the
// client's local clock), so clock skew between endpoints does not matter. The
// credential is the same kind of ASCII secret the handshake already mixes into
// the keys, only scoped to one recent session and short-lived.
inline constexpr size_t kReconnectCredentialMaxBytes = 64;
inline constexpr size_t kReconnectCredentialHeaderSize = 1 + 4 + 1;
inline constexpr uint32_t kReconnectCredentialMaxTtlSec = 24 * 60 * 60;
struct ReconnectCredentialMsg {
    uint32_t ttlSec = 0;
    std::string credential;
};

// Read-only metadata available to every authorized active session, including
// viewing sessions. No capability/Allow bit is required. Little-endian fixed
// body: valid(u8), CPU basis points(u16), used/total RAM bytes(u64 each),
// uptime seconds(u64). Unknown fields are zero with their validity bit clear.
// Receivers expire samples after five seconds using their local receive clock.
inline constexpr uint8_t kHostStatusCpu = 1, kHostStatusMemory = 2, kHostStatusUptime = 4;
inline constexpr size_t kHostStatusBodySize = 27;
struct HostStatusMsg {
    uint8_t valid = 0;
    uint16_t cpuBasisPoints = 0;
    uint64_t memoryUsedBytes = 0, memoryTotalBytes = 0, uptimeSeconds = 0;
};
inline bool validHostStatus(const HostStatusMsg& m) {
    return !(m.valid & ~7) && m.cpuBasisPoints <= 10000 && ((m.valid & kHostStatusCpu) || m.cpuBasisPoints == 0) &&
           ((m.valid & kHostStatusMemory) ? (m.memoryTotalBytes > 0 && m.memoryUsedBytes <= m.memoryTotalBytes)
                                          : (m.memoryUsedBytes == 0 && m.memoryTotalBytes == 0)) &&
           ((m.valid & kHostStatusUptime) || m.uptimeSeconds == 0);
}
inline bool hostStatusFresh(uint64_t receivedUs, uint64_t nowUs) {
    return receivedUs != 0 && nowUs >= receivedUs && nowUs - receivedUs < 5'000'000;
}

// ---------------------------------------------------------------------------
// InputOp: one ordered reliable stream carrying all discrete input actions
// ---------------------------------------------------------------------------

// clang-format off
enum class InputOpKind : uint8_t {
    Key = 1, CommitText = 2, Edit = 3, Button = 4, Wheel = 5, ReleaseAll = 6, Paste = 7,
    // Host-capability-gated (kCapSecureAttention): raise the Secure Attention
    // Sequence (Ctrl+Alt+Del). Empty body; gated on kCapKeyPhysical.
    SecureAttention = 8,
};
// clang-format on

// Edit actions (each executes once; unlike the old key-repeat semantics).
enum class EditAction : uint8_t { Backspace = 1, Enter = 2, Tab = 3 };

inline constexpr size_t kCommitTextMaxBytes = 4096;  // legal UTF-8, 1..4096

// Parsed InputOp. Body fields are populated per kind; text refers into the
// received message buffer.
struct InputOpMsg {
    AllowAuth auth;
    uint64_t seq = 0;
    InputOpKind kind = InputOpKind::Key;
    // Key: USB HID page 0x07 usage, left/right modifiers distinct.
    uint16_t page = 0;
    uint16_t usage = 0;
    uint8_t down = 0;
    // Edit
    uint8_t action = 0;
    // Button / Wheel
    uint8_t button = 0;
    uint16_t x = 0;
    uint16_t y = 0;
    uint64_t pointerSeq = 0;
    int16_t dx = 0;
    int16_t dy = 0;
    // Paste
    uint64_t clock = 0;
    // CommitText
    std::span<const uint8_t> text;
};

// Mouse buttons 0..4 keep the v2 numbering (left, right, middle, x1, x2).
inline constexpr uint8_t kInputMouseButtonMax = 4;

// ---------------------------------------------------------------------------
// Realtime pointer position (encrypted ControlType::PointerMove)
// ---------------------------------------------------------------------------

// Coordinates 0..65535 over the shared picture's first/last pixel.
// afterOp is the InputOp seq of the last Button op (0 = none): the host only
// shows a move once its button dependency executed, which keeps drag
// boundaries correct even when moves arrive before the press.
struct PointerMoveMsg {
    AllowAuth auth;
    uint64_t pointerSeq = 0;
    uint16_t x = 0;
    uint16_t y = 0;
    uint64_t afterOp = 0;
};
inline constexpr size_t kPointerMoveBodySize = kAllowAuthSize + 8 + 2 + 2 + 8;

// ---------------------------------------------------------------------------
// Clipboard
// ---------------------------------------------------------------------------

enum class ClipMode : uint8_t { Text = 1, Clear = 2, Png = 3, Files = 4, Html = 5 };
enum class ClipStatus : uint8_t { Applied = 0, Stale = 1, Denied = 2, Failed = 3 };
// Text payload cap for a single ClipUpdate (message total stays inside the
// reliable layer's 61440-byte limit).
inline constexpr size_t kClipTextMaxBytes = 57344;
inline constexpr size_t kClipPngMaxBytes = 16 * 1024 * 1024;
inline constexpr size_t kClipPngChunkBytes = 57344;

// Clipboard file list carried as a ClipUpdate(Files) payload:
//   count(u16 LE), entries{ flags(u8), size(u64 LE), nameLen(u16 LE), name(UTF-8) }
// Names are relative paths with '/' separators and no empty/."/".." component.
// Bit 0 of flags marks a directory. The receiver side validates the list and
// bounds entries and total bytes before touching the OS clipboard.
inline constexpr uint8_t kClipFileFlagDirectory = 1u;
inline constexpr size_t kClipFilesMaxEntries = 64;
inline constexpr size_t kClipFileNameMaxBytes = 512;
inline constexpr size_t kClipFileEntryHeaderSize = 1 + 8 + 2;

struct ClipFileDesc {
    uint8_t flags = 0;
    uint64_t size = 0;
    std::string name;
    bool isDirectory() const { return (flags & kClipFileFlagDirectory) != 0; }
    bool operator==(const ClipFileDesc&) const = default;
};

struct ClipUpdateMsg {
    AllowAuth auth;
    uint64_t clock = 0;
    uint8_t mode = 0;
    // PNG adds total(u32), offset(u32) before a contiguous fragment of data.
    // All fragments carry the same clock and authorization revisions.
    uint32_t total = 0;
    uint32_t offset = 0;
    std::span<const uint8_t> data;
    // Parsed clipboard file list for mode Files (empty otherwise).
    std::vector<ClipFileDesc> files;
};

struct ClipResultMsg {
    uint64_t clock = 0;
    uint8_t status = 0;  // ClipStatus
};
inline constexpr size_t kClipResultBodySize = 9;

enum class PasteStatus : uint8_t { Committed = 0, Stale = 1, Denied = 2, Failed = 3 };

struct PasteResultMsg {
    uint64_t seq = 0;  // the InputOp seq of the Paste operation
    uint8_t status = 0;
};
inline constexpr size_t kPasteResultBodySize = 9;

// ---------------------------------------------------------------------------
// File transfer over the reliable layer
// ---------------------------------------------------------------------------

// FileMeta payload: auth fileId(4) chunkCount(4) fileSize(8) nameLen(2) name(utf8)
// FileChunk payload: auth fileId(4) chunkIndex(4) data(...)
// FileResult payload: fileId(4) part(4) status(1); part 0xffffffff answers
// the meta, otherwise the chunk index. status: 0 accepted/written,
// 1 rejected, 2 failed.
inline constexpr size_t kFileChunkSize = 56 * 1024;  // data bytes per chunk, inside the 61440-byte message cap
inline constexpr size_t kFileMetaMaxName = 512;
inline constexpr uint32_t kFileResultMetaPart = 0xFFFFFFFFu;

enum class FileStatus : uint8_t { Accepted = 0, Rejected = 1, Failed = 2 };

struct FileResultMsg {
    uint32_t fileId = 0;
    uint32_t part = 0;
    uint8_t status = 0;
};
inline constexpr size_t kFileResultBodySize = 9;

// Host -> client, after an accepted FileMeta: the chunks already on disk
// (bit i of byte b = chunk b * 8 + i). Sent as ordered slices; `last` ends the
// list. A fresh file is one empty last slice.
inline constexpr size_t kFileResumeSliceBytes = 60'000;
inline constexpr size_t kFileResumeHeaderSize = 4 + 4 + 1;

inline size_t fileBitmapBytes(uint32_t chunkCount) {
    return (static_cast<size_t>(chunkCount) + 7) / 8;
}

struct FileResumeMsg {
    uint32_t fileId = 0;
    uint32_t bitmapOffset = 0;  // byte offset of this slice in the bitmap
    bool last = false;
    std::span<const uint8_t> bitmap;
};

// Shared FileMeta / FileChunk codec. FileMeta grew an OPTIONAL trailing target
// directory (dirLen(2) dir) after the name: a host that predates it ignores
// the trailing bytes and keeps receiving into its default directory, so an
// upload to an older host degrades instead of failing. An empty `dir` omits
// the field entirely.
struct FileMetaMsg {
    AllowAuth auth;
    uint32_t fileId = 0;
    uint32_t chunkCount = 0;
    uint64_t fileSize = 0;
    std::string name;
    std::string dir;
    // Optional trailing fields, only sent when the host advertises kCapFileHash
    // (or kCapClipFiles for the clipboard staging flag). Older hosts keep the
    // original layout without these bytes.
    uint8_t flags = 0;
    std::array<uint8_t, 32> hash{};
    bool hasHash = false;
};
inline constexpr size_t kFileMetaHeaderSize = kAllowAuthSize + 4 + 4 + 8 + 2;
inline constexpr size_t kFileHashSize = 32;
// Upload body belongs to a clipboard pull: the host stages it under its
// private temp directory and never exposes it through the receive folder.
inline constexpr uint8_t kFileMetaFlagClipboard = 1u;

enum class FileVerifyStatus : uint8_t { Ok = 0, Mismatch = 1, Failed = 2 };
struct FileVerifyResultMsg {
    uint32_t fileId = 0;
    uint8_t status = 0;
};
inline constexpr size_t kFileVerifyResultBodySize = 5;

struct ClipFileGetMsg {
    AllowAuth auth;
    uint32_t transferId = 0;
    uint64_t clock = 0;
    uint32_t index = 0;
};
inline constexpr size_t kClipFileRequestBodySize = kAllowAuthSize + 4 + 8 + 4;
// Same layout in the other direction; `fileId` matches the host-assigned pull
// transfer id the client uses for its clipboard staging upload.
using ClipFilePullMsg = ClipFileGetMsg;

struct FileChunkMsg {
    AllowAuth auth;
    uint32_t fileId = 0;
    uint32_t chunkIndex = 0;
    std::span<const uint8_t> data;
};
inline constexpr size_t kFileChunkHeaderSize = kAllowAuthSize + 4 + 4;

// ---------------------------------------------------------------------------
// File browser: directory listing, download, file operations
// ---------------------------------------------------------------------------
//
// Paths are UTF-8 and must be absolute host paths; an empty path asks for the
// host's root view (drive letters on Windows, "/" elsewhere). The host
// canonicalizes every path before using it, and names inside a listing or a
// rename never contain a separator.
//
// DirList payload: auth(16) requestId(4) pathLen(2) path
// DirListResult payload: requestId(4) status(1) last(1) pathLen(2) path
//                        entries{ type(1) size(8) mtimeSec(8) nameLen(2) name }
// FileGet payload: auth(16) transferId(4) startChunk(4) pathLen(2) path
// FileGetMeta payload: transferId(4) status(1) chunkCount(4) fileSize(8)
//                      mtimeSec(8) nameLen(2) name
// FileData payload: transferId(4) chunkIndex(4) data
// FileAck payload: transferId(4) chunkIndex(4) status(1)
// FileCtl payload: auth(16) transferId(4) action(1)
// FileOp payload: auth(16) requestId(4) op(1) pathLen(2) path argLen(2) arg
// FileOpResult payload: requestId(4) status(1)
inline constexpr size_t kFilePathMax = 4096;

enum class DirStatus : uint8_t { Ok = 0, Denied = 1, NotFound = 2, NotADirectory = 3, Failed = 4 };
enum class DirEntryType : uint8_t { File = 1, Directory = 2, Symlink = 3, Other = 4 };

struct DirListMsg {
    AllowAuth auth;
    uint32_t requestId = 0;
    std::string path;
};
inline constexpr size_t kDirListHeaderSize = kAllowAuthSize + 4 + 2;

// One page of a listing. A directory travels as one or more pages with the
// same requestId; `last` marks the final page (an empty directory is a single
// empty page). `path` is the canonical directory the host actually listed.
struct DirEntry {
    uint8_t type = 0;  // DirEntryType
    uint64_t size = 0;
    uint64_t mtimeSec = 0;  // seconds since the Unix epoch
    std::string name;
};
inline constexpr size_t kDirEntryHeaderSize = 1 + 8 + 8 + 2;
struct DirListResultMsg {
    uint32_t requestId = 0;
    uint8_t status = 0;  // DirStatus
    bool last = false;
    std::string path;
    std::vector<DirEntry> entries;
};
inline constexpr size_t kDirListResultHeaderSize = 4 + 1 + 1 + 2;
// Whole-message cap (tag + header + path + entries), inside the reliable
// layer's 61440-byte message limit with room for the longest path.
inline constexpr size_t kDirListResultMax = 56 * 1024;

enum class FileGetStatus : uint8_t { Ok = 0, Denied = 1, NotFound = 2, NotAFile = 3, Failed = 4 };

struct FileGetMsg {
    AllowAuth auth;
    uint32_t transferId = 0;
    uint32_t startChunk = 0;  // first chunk the client still needs (resume)
    std::string path;
};
inline constexpr size_t kFileGetHeaderSize = kAllowAuthSize + 4 + 4 + 2;

struct FileGetMetaMsg {
    uint32_t transferId = 0;
    uint8_t status = 0;  // FileGetStatus
    uint32_t chunkCount = 0;
    uint64_t fileSize = 0;
    uint64_t mtimeSec = 0;
    std::string name;
};
inline constexpr size_t kFileGetMetaHeaderSize = 4 + 1 + 4 + 8 + 8 + 2;

struct FileDataMsg {
    uint32_t transferId = 0;
    uint32_t chunkIndex = 0;
    std::span<const uint8_t> data;  // at most kFileChunkSize bytes
};
inline constexpr size_t kFileDataHeaderSize = 4 + 4;

// Client -> host download flow control: the chunk was written (status 0) or
// could not be written (status 1, the host stops the transfer).
struct FileAckMsg {
    uint32_t transferId = 0;
    uint32_t chunkIndex = 0;
    uint8_t status = 0;
};
inline constexpr size_t kFileAckBodySize = 9;

enum class FileCtlAction : uint8_t { Cancel = 1, Pause = 2, Resume = 3 };

struct FileCtlMsg {
    AllowAuth auth;
    uint32_t transferId = 0;  // upload fileId or download transferId
    uint8_t action = 0;       // FileCtlAction
};
inline constexpr size_t kFileCtlBodySize = kAllowAuthSize + 4 + 1;

enum class FileOpKind : uint8_t { Delete = 1, Rename = 2, Mkdir = 3 };
enum class FileOpStatus : uint8_t { Ok = 0, Denied = 1, NotFound = 2, NotEmpty = 3, Exists = 4, Failed = 5 };

// Delete removes a file or an EMPTY directory; a non-empty directory answers
// NotEmpty (there is no recursive delete). Rename takes a single-component new
// name in the same directory and never overwrites an existing entry.
struct FileOpMsg {
    AllowAuth auth;
    uint32_t requestId = 0;
    uint8_t op = 0;  // FileOpKind
    std::string path;
    std::string arg;  // new name for Rename; empty otherwise
};
inline constexpr size_t kFileOpHeaderSize = kAllowAuthSize + 4 + 1 + 2 + 2;

struct FileOpResultMsg {
    uint32_t requestId = 0;
    uint8_t status = 0;  // FileOpStatus
};
inline constexpr size_t kFileOpResultBodySize = 5;

// ---------------------------------------------------------------------------
// Full-load path probe (§ 首帧超时与满载 UDP 探测)
// ---------------------------------------------------------------------------

// ProbeData padding makes the encrypted datagram exactly kMaxDatagram:
// header(12) + type(1) + id(8) + padding + tag(16) = 1200.
inline constexpr size_t kProbePadding = kMaxDatagram - kPacketHeaderSize - 1 - 8 - kAeadTagSize;

struct ProbeRequestMsg {
    uint64_t id = 0;
};
struct ProbeSentMsg {
    uint64_t id = 0;
};
struct ProbeAckMsg {
    uint64_t id = 0;
};

// ---------------------------------------------------------------------------
// Core messages (unchanged layout from v2 unless noted)
// ---------------------------------------------------------------------------

struct PacketHeader {
    Channel channel = Channel::Control;
    uint8_t flags = 0;
    uint16_t session = 0;
    uint64_t seq = 0;
};

struct VideoHeader {
    uint32_t frameId = 0;
    uint16_t fragIndex = 0;
    uint16_t fragCount = 0;
    FrameType type = FrameType::Delta;
    Codec codec = Codec::Hevc;
    uint16_t reserved = 0;
    uint64_t captureTsUs = 0;
    uint32_t frameSize = 0;
};

// VideoHeader.reserved: XOR parity fragments. A parity fragment sets the high
// bit and stores the group size (data fragments covered) in the low 15 bits;
// its fragIndex is the group index and fragCount the number of parity
// fragments. Data fragments leave reserved at 0.
inline constexpr uint16_t kVideoFecParity = 1u << 15;
inline constexpr uint16_t kVideoFecGroupMask = kVideoFecParity - 1;
inline constexpr uint16_t kFecGroupMin = 2;
inline constexpr uint16_t kFecGroupMax = 32;

inline bool isFecParity(const VideoHeader& h) {
    return (h.reserved & kVideoFecParity) != 0;
}
inline uint16_t fecGroupSize(const VideoHeader& h) {
    return static_cast<uint16_t>(h.reserved & kVideoFecGroupMask);
}

inline constexpr uint8_t kHelloRequestKeyFrame = 1 << 0;
inline constexpr uint8_t kHelloHasLastFrame = 1 << 1;
// Carries the handshake key. Only set until the channel is up: once both ends
// have committed the key, repeating 1.2 KB of it every 500 ms would cost a
// mobile link far more than the metadata is worth.
inline constexpr uint8_t kHelloHasKey = 1 << 2;

// Hello: flags, lastFrameId, [key], codecCaps, natType, version. The shape with
// the key is the only message in the protocol that does not fit one datagram,
// so it travels as two HandshakePart slices (see below). Optional semantics ride in
// flags/lastFrameId.
struct Hello {
    uint8_t flags = 0;
    uint32_t lastFrameId = 0;
    HandshakePublicKey publicKey{};  // X-Wing encapsulation key, only when flags & kHelloHasKey
    uint8_t codecCaps = 0;
    uint8_t natType = 0;  // remoteflash::NatType as detected by the client; 0 = unknown
    uint8_t version = kProtocolVersion;
};

// Decode capabilities the client advertises in Hello (bitmask). A bit means
// the client can decode that codec well - hardware accelerated where the
// platform makes the distinction.
inline constexpr uint8_t kCodecCapH264 = 1 << 0;
inline constexpr uint8_t kCodecCapHevc = 1 << 1;
// Legacy 4:4:4 claim: the client can decode 4:4:4 for every codec it lists.
// Desktop GPUs have no 4:4:4 hardware decoder, so this means the client can
// fall back to software decoding. Kept for older clients/hosts; new peers
// should use the per-codec bits below so a platform that can decode only one
// codec's 4:4:4 profile is not sent the other.
inline constexpr uint8_t kCodecCapChroma444 = 1 << 2;
// Per-codec 4:4:4 decode claims. A selected codec supports 4:4:4 when its
// specific bit (or the legacy bit above) is present. kCodecCapHevcChroma444
// does not imply H.264 4:4:4 and vice versa.
inline constexpr uint8_t kCodecCapH264Chroma444 = 1 << 3;
inline constexpr uint8_t kCodecCapHevcChroma444 = 1 << 4;

// Whether a client capability mask allows 4:4:4 for the selected codec.
// Zero means the client did not advertise capabilities (historical behavior
// keeps 4:4:4 available); the legacy bit covers both codecs.
inline constexpr bool codecCapsSupport444(uint8_t caps, Codec codec) {
    if (caps == 0)
        return true;
    if (caps & kCodecCapChroma444)
        return true;
    return (caps & (codec == Codec::Hevc ? kCodecCapHevcChroma444 : kCodecCapH264Chroma444)) != 0;
}

inline constexpr size_t kHandshakeKeySize = kKemPublicKeySize;
inline constexpr size_t kHandshakeKeyHashSize = 32;
inline constexpr size_t kHandshakeCiphertextSize = kKemCiphertextSize;
inline constexpr size_t kHandshakeSignatureSize = 64;

// Both handshake messages outgrow one datagram, so they travel as slices of a
// HandshakePart record. Slices are fixed-size for a given count, so a short or
// invented length can never make a peer accept a partial buffer as a key or a
// ciphertext.
inline constexpr size_t kHandshakePartHeaderSize = 2;  // index, count
inline constexpr size_t kHandshakeChunkSize = kMaxDatagram - kPacketHeaderSize - 1 - kHandshakePartHeaderSize;

inline constexpr size_t kHelloMetaSize = 1 + 4 + 1 + 1 + 1;
inline constexpr size_t kHelloFullSize = kHelloMetaSize + kHandshakeKeySize;

// Host -> client key exchange response: the KEM ciphertext for the key in this
// Hello, a digest of that key so a stale reply is rejected without a
// decapsulation, and the host's ed25519 identity key. The signature over the
// transcript (client key || ciphertext || identity key || version) is mandatory
// in both modes: in device-id mode the client compares the key with the one the
// master supplied (or its pin), and in direct IP mode it shows the fingerprint
// and pins it on first contact. A signed reply is the two-slice shape and an
// unsigned one - only ever used to report a version mismatch - is the
// single-slice shape, so the count alone says which it is.
struct KeyReply {
    HandshakeCiphertext ciphertext{};
    std::array<uint8_t, kHandshakeKeyHashSize> clientKeyHash{};
    std::array<uint8_t, kIdentityPublicKeySize> identityKey{};
    std::array<uint8_t, kHandshakeSignatureSize> signature{};
    bool hasSignature = false;
    uint8_t version = kProtocolVersion;
};
inline constexpr size_t kKeyReplyBodySize =
    kHandshakeCiphertextSize + kHandshakeKeyHashSize + kIdentityPublicKeySize + 1;
inline constexpr size_t kKeyReplySignedBodySize = kKeyReplyBodySize + kHandshakeSignatureSize;

// Every message body, and therefore every slice, has to stay inside one
// datagram: no IP fragmentation, no transport-level reassembly. A steady-state
// Hello and an unsigned KeyReply fit one slice each; the handshake shapes need
// exactly two.
static_assert(kHelloMetaSize <= kHandshakeChunkSize);
static_assert(kHelloFullSize <= 2 * kHandshakeChunkSize);
static_assert(kKeyReplyBodySize <= kHandshakeChunkSize);
static_assert(kKeyReplySignedBodySize <= 2 * kHandshakeChunkSize);

inline constexpr size_t kHandshakeTranscriptSize =
    kHandshakeKeySize + kHandshakeCiphertextSize + kIdentityPublicKeySize + 1;

// Ping carries the client's per-path heartbeat sequence and the control-record
// counters it has sent/received on this path so far. Pong echoes the seq and
// reports the host's counters: the pair gives both endpoints a loss estimate
// per direction without any extra message.
struct Ping {
    uint64_t clientTsUs = 0;
    uint32_t seq = 0;
    uint32_t txRecords = 0;
    uint32_t rxRecords = 0;
};

struct Pong {
    uint64_t clientTsUs = 0;
    uint64_t hostTsUs = 0;
    uint32_t seq = 0;
    uint32_t hostTxRecords = 0;
    uint32_t hostRxRecords = 0;
};

// Client -> host: move the live session onto this path. `nonce` is the value
// the client put in its SessionOpen request; only that client knows it. Sent
// on the target path, authenticated with that path's own keys.
struct SwitchPathMsg {
    uint64_t nonce = 0;
};
inline constexpr size_t kSwitchPathBodySize = 8;
// 0 = the old session was released, `SessionOpen` may now claim the slot on
// this path. 1 = the nonce did not match (or there is nothing to release):
// the client falls back to sending SessionOpen and letting the slot decide.
inline constexpr uint8_t kSwitchAccepted = 0;
inline constexpr uint8_t kSwitchIgnored = 1;

struct SwitchAckMsg {
    uint64_t nonce = 0;
    uint8_t status = kSwitchAccepted;
};
inline constexpr size_t kSwitchAckBodySize = 9;

// Client -> host network quality report, sent over the encrypted control
// channel on UDP. TCP paths keep the report but its loss counters are zero.
struct Feedback {
    uint32_t windowMs = 0;
    uint32_t packetsReceived = 0;
    uint32_t packetsLost = 0;
    uint32_t framesLost = 0;
    uint32_t rttUs = 0;
    uint32_t latencyUs = 0;  // capture -> decoded, smoothed
};

// Small shape vocabulary understood by the client's locally rendered cursor.
// Unknown/custom host cursors fall back to Arrow.
enum class CursorShape : uint8_t {
    Arrow = 0,
    IBeam = 1,
    Wait = 2,
    Cross = 3,
    Hand = 4,
    No = 5,
    SizeAll = 6,
    SizeNS = 7,
    SizeWE = 8,
    SizeNWSE = 9,
    SizeNESW = 10,
    AppStarting = 11,
    Help = 12,
    UpArrow = 13
};

struct CursorPos {
    uint16_t x = 0;
    uint16_t y = 0;
    uint8_t visible = 0;
    uint8_t shape = 0;
};

// Client -> host: resend the fragments of `frameId` whose bit is set.
// UDP only; TCP sessions never NACK.
struct Nack {
    uint32_t frameId = 0;
    uint16_t fragCount = 0;
    std::span<const uint8_t> bitmap;
};

inline constexpr size_t kMaxNackBitmapBytes = 160;  // covers frames of up to 1280 fragments (~1.7 MB)

class ByteWriter {
public:
    explicit ByteWriter(std::span<uint8_t> buf) : p_(buf.data()), end_(buf.data() + buf.size()), begin_(buf.data()) {}

    template <typename T, typename... Rest>
    void put(const T& v, const Rest&... rest) {
        putOne(v);
        (putOne(rest), ...);
    }
    void putBytes(std::span<const uint8_t> b) {
        if (static_cast<size_t>(end_ - p_) < b.size()) {
            ok_ = false;
            return;
        }
        // A caller may hand over bytes that already sit at the write position
        // (the host builds a chunk in place). Copying a range onto itself is
        // undefined behaviour, so that case only advances the cursor.
        if (!b.empty() && p_ != b.data()) {
            std::memcpy(p_, b.data(), b.size());
        }
        p_ += b.size();
    }
    bool ok() const { return ok_; }
    size_t size() const { return static_cast<size_t>(p_ - begin_); }

private:
    template <typename T>
    void putOne(T v) {
        if (static_cast<size_t>(end_ - p_) < sizeof(T)) {
            ok_ = false;
            return;
        }
        for (size_t i = 0; i < sizeof(T); ++i)
            *p_++ = static_cast<uint8_t>(static_cast<uint64_t>(v) >> (8 * i));
    }
    void putOne(std::span<const uint8_t> b) { putBytes(b); }
    template <size_t N>
    void putOne(const std::array<uint8_t, N>& b) {
        putBytes(b);
    }

    uint8_t* p_;
    uint8_t* end_;
    uint8_t* begin_;
    bool ok_ = true;
};

class ByteReader {
public:
    explicit ByteReader(std::span<const uint8_t> buf) : p_(buf.data()), end_(buf.data() + buf.size()) {}

    template <typename T>
    T get() {
        if (static_cast<size_t>(end_ - p_) < sizeof(T)) {
            ok_ = false;
            return T{};
        }
        uint64_t v = 0;
        for (size_t i = 0; i < sizeof(T); ++i)
            v |= static_cast<uint64_t>(*p_++) << (8 * i);
        return static_cast<T>(v);
    }
    template <typename... Fields>
    bool get(Fields&... fields) {
        (getOne(fields), ...);
        return ok();
    }
    template <typename... Fields>
    bool getExact(Fields&... fields) {
        return rest().size() == (sizeof(Fields) + ...) && get(fields...);
    }
    bool getBytes(std::span<uint8_t> out) {
        const auto bytes = rest();
        if (!take(out.size()))
            return false;
        if (!out.empty())
            std::memcpy(out.data(), bytes.data(), out.size());
        return true;
    }
    bool take(size_t n) {
        if (static_cast<size_t>(end_ - p_) < n) {
            ok_ = false;
            return false;
        }
        p_ += n;
        return true;
    }
    std::span<const uint8_t> rest() const { return {p_, static_cast<size_t>(end_ - p_)}; }
    void fail() { ok_ = false; }
    bool ok() const { return ok_; }

private:
    template <typename T>
    void getOne(T& v) {
        v = get<T>();
    }
    template <size_t N>
    void getOne(std::array<uint8_t, N>& b) {
        getBytes(b);
    }

    const uint8_t* p_;
    const uint8_t* end_;
    bool ok_ = true;
};

namespace protocol_detail {

template <typename... Fields>
size_t writeFields(std::span<uint8_t> out, const Fields&... fields) {
    ByteWriter w(out);
    w.put(fields...);
    return w.ok() ? w.size() : 0;
}

// Callers of these fixed-body parsers dispatch on the tag before parsing.
template <size_t BodySize, typename... Fields>
bool readTaggedBody(std::span<const uint8_t> msg, Fields&... fields) {
    static_assert(BodySize == (sizeof(Fields) + ...));
    if (msg.size() != 1 + BodySize)
        return false;
    ByteReader r(msg.subspan(1));
    return r.get(fields...);
}

}  // namespace protocol_detail

inline size_t writeVirtualDisplayRequest(std::span<uint8_t> out, const VirtualDisplayRequestMsg& m) {
    if (!m.requestId || (m.action != VirtualDisplayAction::Add && m.action != VirtualDisplayAction::Restore))
        return 0;
    return protocol_detail::writeFields(out, ReliableApp::VirtualDisplayRequest, m.requestId, m.action);
}

inline bool readVirtualDisplayRequest(std::span<const uint8_t> msg, VirtualDisplayRequestMsg& out) {
    return !msg.empty() && msg[0] == static_cast<uint8_t>(ReliableApp::VirtualDisplayRequest) &&
           protocol_detail::readTaggedBody<5>(msg, out.requestId, out.action) && out.requestId &&
           (out.action == VirtualDisplayAction::Add || out.action == VirtualDisplayAction::Restore);
}

inline size_t writeVirtualDisplayResult(std::span<uint8_t> out, const VirtualDisplayResultMsg& m) {
    if (!m.requestId || m.status > VirtualDisplayStatus::Conflict)
        return 0;
    return protocol_detail::writeFields(out, ReliableApp::VirtualDisplayResult, m.requestId, m.status,
                                        static_cast<uint8_t>(m.active));
}

inline bool readVirtualDisplayResult(std::span<const uint8_t> msg, VirtualDisplayResultMsg& out) {
    uint8_t active;
    if (msg.empty() || msg[0] != static_cast<uint8_t>(ReliableApp::VirtualDisplayResult) ||
        !protocol_detail::readTaggedBody<6>(msg, out.requestId, out.status, active) || !out.requestId ||
        out.status > VirtualDisplayStatus::Conflict || active > 1)
        return false;
    out.active = active != 0;
    return true;
}

// Strict UTF-8 validation for short wire text (monitor names). Rejects NUL,
// overlong encodings, surrogates and codepoints above U+10FFFF.
inline bool validUtf8(std::string_view s) {
    size_t i = 0;
    while (i < s.size()) {
        const auto c = static_cast<unsigned char>(s[i++]);
        if (c == 0)
            return false;
        if (c < 0x80)
            continue;
        int extra = 0;
        uint32_t cp = 0;
        if ((c & 0xE0) == 0xC0) {
            if (c < 0xC2)
                return false;
            extra = 1;
            cp = c & 0x1F;
        } else if ((c & 0xF0) == 0xE0) {
            extra = 2;
            cp = c & 0x0F;
        } else if ((c & 0xF8) == 0xF0) {
            if (c > 0xF4)
                return false;
            extra = 3;
            cp = c & 0x07;
        } else {
            return false;
        }
        if (i + static_cast<size_t>(extra) > s.size())
            return false;
        for (int k = 0; k < extra; ++k) {
            const auto b = static_cast<unsigned char>(s[i++]);
            if ((b & 0xC0) != 0x80)
                return false;
            cp = (cp << 6) | (b & 0x3F);
        }
        if (extra == 2 && (cp < 0x800 || (cp >= 0xD800 && cp <= 0xDFFF)))
            return false;
        if (extra == 3 && (cp < 0x10000 || cp > 0x10FFFF))
            return false;
    }
    return true;
}

// Truncates validated UTF-8 to at most maxBytes without splitting a codepoint.
inline std::string truncateUtf8(std::string_view text, size_t maxBytes) {
    if (text.size() <= maxBytes)
        return std::string(text);
    size_t n = maxBytes;
    while (n > 0 && (static_cast<unsigned char>(text[n]) & 0xC0) == 0x80)
        --n;
    return std::string(text.substr(0, n));
}

inline size_t writeMonitorListRequest(std::span<uint8_t> out, const MonitorListRequestMsg& m) {
    if (!m.requestId)
        return 0;
    return protocol_detail::writeFields(out, ReliableApp::MonitorListRequest, m.requestId);
}

inline bool readMonitorListRequest(std::span<const uint8_t> msg, MonitorListRequestMsg& out) {
    return msg.size() == 1 + 4 && msg[0] == static_cast<uint8_t>(ReliableApp::MonitorListRequest) &&
           protocol_detail::readTaggedBody<4>(msg, out.requestId) && out.requestId != 0;
}

inline size_t writeMonitorListResult(std::span<uint8_t> out, const MonitorListResultMsg& m) {
    if (!m.requestId || m.status > MonitorListStatus::Failed || m.monitors.size() > kMonitorMaxCount)
        return 0;
    if (m.status != MonitorListStatus::Ok && !m.monitors.empty())
        return 0;
    size_t need = 1 + 4 + 1 + 1;
    uint8_t previous = 0;
    bool havePrevious = false;
    for (const auto& e : m.monitors) {
        if ((e.flags & ~(kMonitorFlagPrimary | kMonitorFlagCurrent)) != 0)
            return 0;
        if (e.name.empty() || e.name.size() > kMonitorNameMaxBytes || !validUtf8(e.name))
            return 0;
        if (e.width == 0 || e.height == 0)
            return 0;
        if (static_cast<int64_t>(e.right) - e.left != e.width || static_cast<int64_t>(e.bottom) - e.top != e.height)
            return 0;
        if (havePrevious && e.index <= previous)
            return 0;
        previous = e.index;
        havePrevious = true;
        need += kMonitorEntryFixedSize + e.name.size();
    }
    if (need > kMonitorListResultMax || need > out.size())
        return 0;
    ByteWriter w(out);
    w.put(ReliableApp::MonitorListResult, m.requestId, static_cast<uint8_t>(m.status),
          static_cast<uint8_t>(m.monitors.size()));
    for (const auto& e : m.monitors) {
        w.put(e.index, e.flags, e.width, e.height, e.left, e.top, e.right, e.bottom,
              static_cast<uint8_t>(e.name.size()));
        w.putBytes({reinterpret_cast<const uint8_t*>(e.name.data()), e.name.size()});
    }
    return w.ok() ? w.size() : 0;
}

inline bool readMonitorListResult(std::span<const uint8_t> msg, MonitorListResultMsg& out) {
    if (msg.size() < 1 + 4 + 1 + 1 || msg.size() > kMonitorListResultMax ||
        msg[0] != static_cast<uint8_t>(ReliableApp::MonitorListResult))
        return false;
    ByteReader r(msg.subspan(1));
    uint32_t requestId = 0;
    uint8_t status = 0, count = 0;
    if (!r.get(requestId, status, count) || requestId == 0 ||
        status > static_cast<uint8_t>(MonitorListStatus::Failed) || count > kMonitorMaxCount)
        return false;
    if (status != static_cast<uint8_t>(MonitorListStatus::Ok) && count != 0)
        return false;
    MonitorListResultMsg parsed;
    parsed.requestId = requestId;
    parsed.status = static_cast<MonitorListStatus>(status);
    parsed.monitors.reserve(count);
    uint8_t previous = 0;
    for (uint8_t i = 0; i < count; ++i) {
        MonitorEntry e;
        uint8_t nameLen = 0;
        if (!r.get(e.index, e.flags, e.width, e.height, e.left, e.top, e.right, e.bottom, nameLen))
            return false;
        if ((e.flags & ~(kMonitorFlagPrimary | kMonitorFlagCurrent)) != 0)
            return false;
        if (e.width == 0 || e.height == 0)
            return false;
        if (static_cast<int64_t>(e.right) - e.left != e.width || static_cast<int64_t>(e.bottom) - e.top != e.height)
            return false;
        if (i > 0 && e.index <= previous)
            return false;
        if (nameLen == 0 || nameLen > kMonitorNameMaxBytes || r.rest().size() < nameLen)
            return false;
        e.name.assign(reinterpret_cast<const char*>(r.rest().data()), nameLen);
        if (!validUtf8(e.name) || !r.take(nameLen))
            return false;
        previous = e.index;
        parsed.monitors.push_back(std::move(e));
    }
    if (!r.rest().empty())
        return false;
    out = std::move(parsed);
    return true;
}

inline size_t writeMonitorSwitchRequest(std::span<uint8_t> out, const MonitorSwitchRequestMsg& m) {
    if (!m.requestId)
        return 0;
    return protocol_detail::writeFields(out, ReliableApp::MonitorSwitchRequest, m.requestId, m.index);
}

inline bool readMonitorSwitchRequest(std::span<const uint8_t> msg, MonitorSwitchRequestMsg& out) {
    return msg.size() == 1 + 5 && msg[0] == static_cast<uint8_t>(ReliableApp::MonitorSwitchRequest) &&
           protocol_detail::readTaggedBody<5>(msg, out.requestId, out.index) && out.requestId != 0;
}

inline size_t writeMonitorSwitchResult(std::span<uint8_t> out, const MonitorSwitchResultMsg& m) {
    if (!m.requestId || m.status > MonitorSwitchStatus::Conflict)
        return 0;
    return protocol_detail::writeFields(out, ReliableApp::MonitorSwitchResult, m.requestId, m.status);
}

inline bool readMonitorSwitchResult(std::span<const uint8_t> msg, MonitorSwitchResultMsg& out) {
    uint8_t status = 0;
    if (msg.size() != 1 + 5 || msg[0] != static_cast<uint8_t>(ReliableApp::MonitorSwitchResult) ||
        !protocol_detail::readTaggedBody<5>(msg, out.requestId, status) || out.requestId == 0 ||
        status > static_cast<uint8_t>(MonitorSwitchStatus::Conflict))
        return false;
    out.status = static_cast<MonitorSwitchStatus>(status);
    return true;
}

inline void write(ByteWriter& w, const PacketHeader& h) {
    w.put(h.channel, h.flags, h.session, h.seq);
}

inline PacketHeader readPacketHeader(ByteReader& r) {
    PacketHeader h;
    r.get(h.channel, h.flags, h.session, h.seq);
    return h;
}

inline void write(ByteWriter& w, const VideoHeader& h) {
    w.put(h.frameId, h.fragIndex, h.fragCount, h.type, h.codec, h.reserved, h.captureTsUs, h.frameSize);
}

inline VideoHeader readVideoHeader(ByteReader& r) {
    VideoHeader h;
    r.get(h.frameId, h.fragIndex, h.fragCount, h.type, h.codec, h.reserved, h.captureTsUs, h.frameSize);
    return h;
}

// The Hello body, split into slices across HandshakePart records. Only the
// handshake shape carries the key: once the channel is up the client drops it,
// and the steady-state Hello shrinks back to a single small datagram.
inline size_t helloSize(const Hello& m) {
    return (m.flags & kHelloHasKey) ? kHelloFullSize : kHelloMetaSize;
}

inline size_t writeHelloBody(uint8_t* out, const Hello& m) {
    ByteWriter w({out, helloSize(m)});
    w.put(m.flags, m.lastFrameId);
    if (m.flags & kHelloHasKey)
        w.putBytes(m.publicKey);
    w.put(m.codecCaps, m.natType, m.version);
    return w.ok() ? w.size() : 0;
}

// Parses a complete body of exactly kHelloMetaSize or kHelloFullSize. The size
// decides whether a key is present; a flag that disagrees is malformed.
inline std::optional<Hello> parseHelloBody(std::span<const uint8_t> body) {
    ByteReader r(body);
    Hello m;
    r.get(m.flags, m.lastFrameId);
    const bool hasKey = (m.flags & kHelloHasKey) != 0;
    if (body.size() != (hasKey ? kHelloFullSize : kHelloMetaSize))
        return std::nullopt;
    if (hasKey)
        r.getBytes(m.publicKey);
    if (!r.getExact(m.codecCaps, m.natType, m.version))
        return std::nullopt;
    return m;
}

// A slice of either handshake message. Steady-state messages are one slice; the
// keyed Hello and the signed KeyReply are two.
struct HandshakePart {
    ControlType type = ControlType::Hello;
    uint8_t index = 0;
    uint8_t count = 1;
    std::span<const uint8_t> body{};
};

inline void write(ByteWriter& w, const HandshakePart& m) {
    w.put(m.type, m.index, m.count, m.body);
}

inline constexpr size_t kHandshakePartDatagramSize =
    kPacketHeaderSize + 1 + kHandshakePartHeaderSize + kHandshakeChunkSize;
static_assert(kHandshakePartDatagramSize <= kMaxDatagram);

// Exact body bytes carried by slice `index` of a message whose full body is
// `total`. Returns 0 when the index is out of range. Both the sender (which
// must not pad or truncate) and the receiver (which must reject any other
// length) derive the slice size from this one function.
inline size_t handshakeSliceLength(uint8_t index, size_t total) {
    const size_t off = static_cast<size_t>(index) * kHandshakeChunkSize;
    return off >= total ? 0 : std::min(kHandshakeChunkSize, total - off);
}

// Reassembles HandshakePart slices into one message body. `total` is fixed by
// the slice count (1 or 2), so a short or invented length is rejected instead
// of being trusted as the front of a key. A duplicate index 0 starts a new
// round and drops the stale half; a reordered pair still completes.
template <size_t Capacity>
struct SliceAssembly {
    std::array<uint8_t, Capacity> buf{};
    uint8_t mask = 0;  // bit i set: slice i of the current round is in

    void reset() { mask = 0; }

    std::optional<std::span<const uint8_t>> push(uint8_t index, uint8_t count, size_t total,
                                                 std::span<const uint8_t> body) {
        if (count == 0 || count > 2 || index >= count || total > Capacity) {
            reset();
            return std::nullopt;
        }
        const size_t off = static_cast<size_t>(index) * kHandshakeChunkSize;
        if (off >= total) {
            reset();
            return std::nullopt;
        }
        const size_t len = handshakeSliceLength(index, total);
        if (body.size() != len) {
            reset();
            return std::nullopt;
        }
        if (index == 0 && (mask & 1u))
            mask = 0;
        std::memcpy(buf.data() + off, body.data(), len);
        mask = static_cast<uint8_t>(mask | (1u << index));
        if (mask != (1u << count) - 1u)
            return std::nullopt;
        reset();
        return std::span<const uint8_t>{buf.data(), total};
    }
};

// Number of slices a message body needs.
inline uint8_t handshakePartCount(size_t bodySize) {
    return static_cast<uint8_t>((bodySize + kHandshakeChunkSize - 1) / kHandshakeChunkSize);
}

template <typename Send>
void sendHandshakeParts(ControlType type, std::span<const uint8_t> body, Send send) {
    const uint8_t count = handshakePartCount(body.size());
    for (uint8_t i = 0; i < count; ++i)
        send(HandshakePart{
            type, i, count,
            body.subspan(static_cast<size_t>(i) * kHandshakeChunkSize, handshakeSliceLength(i, body.size()))});
}

// The whole body size implied by a message's slice count. Both handshake
// messages use exactly two shapes, one slice or two.
inline size_t helloBodySizeForCount(uint8_t count) {
    return count == 1 ? kHelloMetaSize : kHelloFullSize;
}
inline size_t keyReplyBodySizeForCount(uint8_t count) {
    return count == 1 ? kKeyReplyBodySize : kKeyReplySignedBodySize;
}

// Reassembles the two handshake messages. The buffer must cover the larger
// shape: the signed KeyReply, not the keyed Hello (v5's reply carries the host
// identity key on top of the ciphertext).
inline constexpr size_t kHandshakeAssemblyCapacity =
    kHelloFullSize > kKeyReplySignedBodySize ? kHelloFullSize : kKeyReplySignedBodySize;
static_assert(kHandshakeAssemblyCapacity <= 2 * kHandshakeChunkSize);
using HandshakeAssembly = SliceAssembly<kHandshakeAssemblyCapacity>;

// Shape of a reply is decided by its slice count: one slice is the unsigned
// body, two are the signed one.
inline size_t keyReplyBodySize(const KeyReply& m) {
    return m.hasSignature ? kKeyReplySignedBodySize : kKeyReplyBodySize;
}

inline size_t writeKeyReplyBody(uint8_t* out, const KeyReply& m) {
    ByteWriter w({out, keyReplyBodySize(m)});
    w.put(m.ciphertext, m.clientKeyHash, m.identityKey, m.version);
    if (m.hasSignature)
        w.putBytes(m.signature);
    return w.ok() ? w.size() : 0;
}

inline std::optional<KeyReply> parseKeyReplyBody(std::span<const uint8_t> body) {
    KeyReply m;
    const bool signedForm = body.size() == kKeyReplySignedBodySize;
    if (!signedForm && body.size() != kKeyReplyBodySize)
        return std::nullopt;
    ByteReader r(body);
    r.get(m.ciphertext, m.clientKeyHash, m.identityKey, m.version);
    if (signedForm)
        r.getBytes(m.signature);
    m.hasSignature = signedForm;
    if (!r.ok() || !r.rest().empty())
        return std::nullopt;
    return m;
}

inline void buildHandshakeTranscript(uint8_t out[kHandshakeTranscriptSize], const HandshakePublicKey& clientKey,
                                     const KeyReply& r) {
    ByteWriter w({out, kHandshakeTranscriptSize});
    w.put(clientKey, r.ciphertext, r.identityKey, r.version);
}

// Graceful disconnect. A host-requested disconnect ends the client session
// instead of letting it automatically reconnect. Legacy Bye has no payload.
struct Bye {
    bool disconnectedByHost = false;
};

inline void write(ByteWriter& w, const Bye& m) {
    w.put(ControlType::Bye);
    if (m.disconnectedByHost)
        w.put(uint8_t{1});
}

inline Bye readBye(ByteReader& r) {
    const auto payload = r.rest();
    return Bye{payload.size() == 1 && payload[0] == 1};
}

inline void write(ByteWriter& w, const Ping& m) {
    w.put(ControlType::Ping, m.clientTsUs, m.seq, m.txRecords, m.rxRecords);
}

inline void write(ByteWriter& w, const Pong& m) {
    w.put(ControlType::Pong, m.clientTsUs, m.hostTsUs, m.seq, m.hostTxRecords, m.hostRxRecords);
}

inline Ping readPing(ByteReader& r) {
    Ping m;
    r.get(m.clientTsUs, m.seq, m.txRecords, m.rxRecords);
    return m;
}

inline Pong readPong(ByteReader& r) {
    Pong m;
    r.get(m.clientTsUs, m.hostTsUs, m.seq, m.hostTxRecords, m.hostRxRecords);
    return m;
}

inline void write(ByteWriter& w, const SwitchPathMsg& m) {
    w.put(ControlType::SwitchPath, m.nonce);
}

inline SwitchPathMsg readSwitchPath(ByteReader& r) {
    return {r.get<uint64_t>()};
}

inline void write(ByteWriter& w, const SwitchAckMsg& m) {
    w.put(ControlType::SwitchAck, m.nonce, m.status);
}

inline SwitchAckMsg readSwitchAck(ByteReader& r) {
    SwitchAckMsg m;
    r.get(m.nonce, m.status);
    return m;
}

inline void write(ByteWriter& w, const Feedback& m) {
    w.put(ControlType::Feedback, m.windowMs, m.packetsReceived, m.packetsLost, m.framesLost, m.rttUs, m.latencyUs);
}

inline Feedback readFeedback(ByteReader& r) {
    Feedback m;
    r.get(m.windowMs, m.packetsReceived, m.packetsLost, m.framesLost, m.rttUs, m.latencyUs);
    return m;
}

inline void write(ByteWriter& w, const CursorPos& m) {
    w.put(ControlType::CursorPos, m.x, m.y, m.visible, m.shape);
}

inline CursorPos readCursorPos(ByteReader& r) {
    CursorPos m;
    r.get(m.x, m.y, m.visible, m.shape);
    return m;
}

inline void write(ByteWriter& w, const Nack& m) {
    w.put(ControlType::Nack, m.frameId, m.fragCount, m.bitmap);
}

// The returned bitmap span refers into the reader's buffer. Malformed lengths
// fail the reader like every other fixed-record parser instead of yielding an
// empty Nack that the caller silently ignores.
inline Nack readNack(ByteReader& r) {
    Nack m;
    r.get(m.frameId, m.fragCount);
    const size_t bytes = (static_cast<size_t>(m.fragCount) + 7) / 8;
    const auto rest = r.rest();
    if (bytes == 0 || bytes > kMaxNackBitmapBytes || rest.size() != bytes) {
        r.fail();
        return {};
    }
    m.bitmap = rest.first(bytes);
    return m;
}

inline void write(ByteWriter& w, const PointerMoveMsg& m) {
    w.put(ControlType::PointerMove, m.auth.senderAllowRev, m.auth.receiverAllowRev, m.pointerSeq, m.x, m.y, m.afterOp);
}

// Exact length enforced: kPointerMoveBodySize + 1 after the type byte.
inline PointerMoveMsg readPointerMove(ByteReader& r) {
    PointerMoveMsg m;
    if (r.rest().size() != kPointerMoveBodySize) {
        r.fail();
        return m;
    }
    r.get(m.auth.senderAllowRev, m.auth.receiverAllowRev, m.pointerSeq, m.x, m.y, m.afterOp);
    return m;
}

inline void write(ByteWriter& w, const ProbeRequestMsg& m) {
    w.put(ControlType::ProbeRequest, m.id);
}
inline ProbeRequestMsg readProbeRequest(ByteReader& r) {
    return {r.get<uint64_t>()};
}

inline void write(ByteWriter& w, const ProbeSentMsg& m) {
    w.put(ControlType::ProbeSent, m.id);
}
inline ProbeSentMsg readProbeSent(ByteReader& r) {
    return {r.get<uint64_t>()};
}

inline void write(ByteWriter& w, const ProbeAckMsg& m) {
    w.put(ControlType::ProbeAck, m.id);
}
inline ProbeAckMsg readProbeAck(ByteReader& r) {
    return {r.get<uint64_t>()};
}

// Full-load probe answer: id plus opaque padding so the encrypted datagram
// is exactly kMaxDatagram. Padding bytes are unspecified; readers must not
// inspect them.
inline size_t writeProbeData(std::span<uint8_t> out, uint64_t id) {
    if (out.size() < 1 + 8 + kProbePadding)
        return 0;
    ByteWriter w(out);
    w.put(ControlType::ProbeData, id);
    const size_t header = w.size();
    std::memset(out.data() + header, 0, kProbePadding);
    return header + kProbePadding;
}

inline uint64_t readProbeData(ByteReader& r) {
    if (r.rest().size() != 8 + kProbePadding) {
        r.fail();
        return 0;
    }
    return r.get<uint64_t>();
}

// ---------------------------------------------------------------------------
// Reliable-layer message builders (tag + body, ready for ReliableTx::queue)
// ---------------------------------------------------------------------------

inline void write(ByteWriter& w, const AllowAuth& a) {
    w.put(a.senderAllowRev, a.receiverAllowRev);
}

inline bool read(ByteReader& r, AllowAuth& a) {
    return r.get(a.senderAllowRev, a.receiverAllowRev);
}

inline size_t buildSessionOpen(std::span<uint8_t> out, uint32_t caps, uint32_t allow, uint64_t nonce) {
    return protocol_detail::writeFields(out, ReliableApp::SessionOpen, caps, allow, nonce);
}

inline size_t buildAllowUpdate(std::span<uint8_t> out, uint64_t revision, uint32_t allow) {
    return protocol_detail::writeFields(out, ReliableApp::AllowUpdate, revision, allow);
}

inline bool parseAllowUpdate(std::span<const uint8_t> msg, AllowUpdateMsg& out) {
    return protocol_detail::readTaggedBody<kAllowUpdateBodySize>(msg, out.revision, out.allow);
}

inline bool parseSessionOpen(std::span<const uint8_t> msg, SessionOpenMsg& out) {
    return protocol_detail::readTaggedBody<kSessionOpenBodySize>(msg, out.caps, out.allow, out.nonce) && out.nonce != 0;
}

inline size_t buildSessionConfig(std::span<uint8_t> out, const SessionConfigMsg& m) {
    return protocol_detail::writeFields(out, ReliableApp::SessionConfig, m.revision, m.bitrateCapMbps, m.fpsCap,
                                        m.codec, m.chroma);
}

inline bool parseSessionConfig(std::span<const uint8_t> msg, SessionConfigMsg& out) {
    return protocol_detail::readTaggedBody<kSessionConfigBodySize>(msg, out.revision, out.bitrateCapMbps, out.fpsCap,
                                                                   out.codec, out.chroma);
}

inline size_t buildMediaInfo(std::span<uint8_t> out, const MediaInfoMsg& m) {
    return protocol_detail::writeFields(out, ReliableApp::MediaInfo, m.codecCaps, m.chromaCaps, m.maxFps,
                                        m.maxBitrateMbps, m.maxVideoKbps, m.policyOptions);
}

inline bool parseMediaInfo(std::span<const uint8_t> msg, MediaInfoMsg& out) {
    return protocol_detail::readTaggedBody<kMediaInfoBodySize>(msg, out.codecCaps, out.chromaCaps, out.maxFps,
                                                               out.maxBitrateMbps, out.maxVideoKbps, out.policyOptions);
}

inline size_t buildHostInfo(std::span<uint8_t> out, const HostInfoMsg& m) {
    auto writeField = [](ByteWriter& w, const std::string& field) {
        const size_t n = std::min(field.size(), kHostInfoMaxFieldBytes);
        w.put(static_cast<uint8_t>(n));
        if (n > 0)
            w.putBytes({reinterpret_cast<const uint8_t*>(field.data()), n});
    };
    ByteWriter w(out);
    w.put(static_cast<uint8_t>(ReliableApp::HostInfo));
    writeField(w, m.version);
    writeField(w, m.capture);
    writeField(w, m.encoder);
    writeField(w, m.hostIp);
    return w.ok() ? w.size() : 0;
}

inline size_t buildHostStatus(std::span<uint8_t> out, const HostStatusMsg& m) {
    if (!validHostStatus(m))
        return 0;
    return protocol_detail::writeFields(out, ReliableApp::HostStatus, m.valid, m.cpuBasisPoints, m.memoryUsedBytes,
                                        m.memoryTotalBytes, m.uptimeSeconds);
}
inline bool parseHostStatus(std::span<const uint8_t> msg, HostStatusMsg& out) {
    HostStatusMsg parsed;
    if (msg.size() != kHostStatusBodySize + 1 || msg[0] != static_cast<uint8_t>(ReliableApp::HostStatus) ||
        !protocol_detail::readTaggedBody<kHostStatusBodySize>(msg, parsed.valid, parsed.cpuBasisPoints,
                                                              parsed.memoryUsedBytes, parsed.memoryTotalBytes,
                                                              parsed.uptimeSeconds) ||
        !validHostStatus(parsed))
        return false;
    out = parsed;
    return true;
}

inline bool parseHostInfo(std::span<const uint8_t> msg, HostInfoMsg& out) {
    if (msg.size() < 5 || msg[0] != static_cast<uint8_t>(ReliableApp::HostInfo))
        return false;
    ByteReader r(msg.subspan(1));
    auto readField = [&](std::string& field) {
        const uint8_t n = r.get<uint8_t>();
        const auto bytes = r.rest();
        if (!r.ok() || n > kHostInfoMaxFieldBytes || !r.take(n))
            return false;
        field.assign(reinterpret_cast<const char*>(bytes.data()), n);
        return true;
    };
    HostInfoMsg parsed;
    if (!readField(parsed.version) || !readField(parsed.capture) || !readField(parsed.encoder) ||
        !readField(parsed.hostIp) || !r.rest().empty())
        return false;
    out = std::move(parsed);
    return true;
}

inline bool validReconnectCredential(std::string_view value) {
    if (value.size() < 16 || value.size() > kReconnectCredentialMaxBytes)
        return false;
    for (const char c : value)
        if (!((c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '_'))
            return false;
    return true;
}

inline size_t buildReconnectCredential(std::span<uint8_t> out, const ReconnectCredentialMsg& m) {
    if (m.ttlSec == 0 || m.ttlSec > kReconnectCredentialMaxTtlSec || !validReconnectCredential(m.credential))
        return 0;
    ByteWriter w(out);
    w.put(ReliableApp::ReconnectCredential, m.ttlSec, static_cast<uint8_t>(m.credential.size()));
    w.putBytes({reinterpret_cast<const uint8_t*>(m.credential.data()), m.credential.size()});
    return w.ok() ? w.size() : 0;
}

inline bool parseReconnectCredential(std::span<const uint8_t> msg, ReconnectCredentialMsg& out) {
    if (msg.size() < kReconnectCredentialHeaderSize || msg[0] != static_cast<uint8_t>(ReliableApp::ReconnectCredential))
        return false;
    ByteReader r(msg.subspan(1));
    uint32_t ttl = 0;
    uint8_t len = 0;
    if (!r.get(ttl, len))
        return false;
    if (ttl == 0 || ttl > kReconnectCredentialMaxTtlSec || len < 16 || len > kReconnectCredentialMaxBytes ||
        r.rest().size() != len)
        return false;
    ReconnectCredentialMsg parsed;
    parsed.ttlSec = ttl;
    parsed.credential.assign(reinterpret_cast<const char*>(r.rest().data()), len);
    if (!validReconnectCredential(parsed.credential))
        return false;
    out = std::move(parsed);
    return true;
}

namespace protocol_detail {

template <typename... Fields>
size_t buildInputOp(std::span<uint8_t> out, const AllowAuth& auth, uint64_t seq, InputOpKind kind,
                    const Fields&... fields) {
    return writeFields(out, ReliableApp::InputOp, auth.senderAllowRev, auth.receiverAllowRev, seq, kind, fields...);
}

}  // namespace protocol_detail

inline size_t buildInputOpKey(std::span<uint8_t> out, const AllowAuth& auth, uint64_t seq, uint16_t page,
                              uint16_t usage, uint8_t down) {
    return protocol_detail::buildInputOp(out, auth, seq, InputOpKind::Key, page, usage, down);
}

inline size_t buildInputOpCommitText(std::span<uint8_t> out, const AllowAuth& auth, uint64_t seq,
                                     std::span<const uint8_t> utf8) {
    return protocol_detail::buildInputOp(out, auth, seq, InputOpKind::CommitText, utf8);
}

inline size_t buildInputOpEdit(std::span<uint8_t> out, const AllowAuth& auth, uint64_t seq, uint8_t action) {
    return protocol_detail::buildInputOp(out, auth, seq, InputOpKind::Edit, action);
}

inline size_t buildInputOpButton(std::span<uint8_t> out, const AllowAuth& auth, uint64_t seq, uint8_t button,
                                 uint8_t down, uint16_t x, uint16_t y, uint64_t pointerSeq) {
    return protocol_detail::buildInputOp(out, auth, seq, InputOpKind::Button, button, down, x, y, pointerSeq);
}

inline size_t buildInputOpWheel(std::span<uint8_t> out, const AllowAuth& auth, uint64_t seq, int16_t dx, int16_t dy,
                                uint16_t x, uint16_t y, uint64_t pointerSeq) {
    return protocol_detail::buildInputOp(out, auth, seq, InputOpKind::Wheel, dx, dy, x, y, pointerSeq);
}

inline size_t buildInputOpReleaseAll(std::span<uint8_t> out, const AllowAuth& auth, uint64_t seq) {
    return protocol_detail::buildInputOp(out, auth, seq, InputOpKind::ReleaseAll);
}

inline size_t buildInputOpPaste(std::span<uint8_t> out, const AllowAuth& auth, uint64_t seq, uint64_t clock) {
    return protocol_detail::buildInputOp(out, auth, seq, InputOpKind::Paste, clock);
}

inline size_t buildInputOpSecureAttention(std::span<uint8_t> out, const AllowAuth& auth, uint64_t seq) {
    return protocol_detail::buildInputOp(out, auth, seq, InputOpKind::SecureAttention);
}

// Parses an InputOp message body after the ReliableApp tag. Validates the
// exact body size per kind (CommitText: 1..kCommitTextMaxBytes).
inline bool parseInputOp(std::span<const uint8_t> msg, InputOpMsg& out) {
    if (msg.size() < 1 + kAllowAuthSize + 8 + 1)
        return false;
    ByteReader r(msg);
    if (r.get<ReliableApp>() != ReliableApp::InputOp || !read(r, out.auth) || !r.get(out.seq, out.kind))
        return false;
    const size_t body = r.rest().size();
    switch (out.kind) {
    case InputOpKind::Key: return r.getExact(out.page, out.usage, out.down);
    case InputOpKind::CommitText: {
        if (body < 1 || body > kCommitTextMaxBytes)
            return false;
        out.text = r.rest();
        return true;
    }
    case InputOpKind::Edit: return r.getExact(out.action) && out.action >= 1 && out.action <= 3;
    case InputOpKind::Button:
        return r.getExact(out.button, out.down, out.x, out.y, out.pointerSeq) && out.button <= kInputMouseButtonMax;
    case InputOpKind::Wheel: return r.getExact(out.dx, out.dy, out.x, out.y, out.pointerSeq);
    case InputOpKind::ReleaseAll: return body == 0;
    case InputOpKind::Paste: return r.getExact(out.clock);
    case InputOpKind::SecureAttention: return body == 0;
    }
    return false;
}

inline bool validClipFileName(std::string_view name) {
    if (name.empty() || name.size() > kClipFileNameMaxBytes || !validUtf8(name))
        return false;
    if (name.front() == '/' || name.back() == '/')
        return false;
    size_t start = 0;
    while (start <= name.size()) {
        const size_t slash = name.find('/', start);
        const auto part = slash == std::string_view::npos ? name.substr(start) : name.substr(start, slash - start);
        if (part.empty() || part == "." || part == "..")
            return false;
        for (char c : part) {
            const auto byte = static_cast<unsigned char>(c);
            if (byte < 0x20 || c == '\\' || c == ':' || c == '\0')
                return false;
        }
        if (slash == std::string_view::npos)
            break;
        start = slash + 1;
    }
    return true;
}

inline size_t buildClipFileList(std::span<uint8_t> out, std::span<const ClipFileDesc> files) {
    if (files.empty() || files.size() > kClipFilesMaxEntries)
        return 0;
    size_t need = 2;
    for (size_t i = 0; i < files.size(); ++i) {
        const auto& f = files[i];
        if ((f.flags & ~kClipFileFlagDirectory) != 0 || !validClipFileName(f.name))
            return 0;
        if (f.isDirectory() && f.size != 0)
            return 0;
        for (size_t j = 0; j < i; ++j)
            if (files[j].name == f.name)
                return 0;
        need += kClipFileEntryHeaderSize + f.name.size();
        if (need > kClipTextMaxBytes)
            return 0;
    }
    if (need > out.size())
        return 0;
    ByteWriter w(out);
    w.put(static_cast<uint16_t>(files.size()));
    for (const auto& f : files) {
        w.put(f.flags, f.size, static_cast<uint16_t>(f.name.size()));
        w.putBytes({reinterpret_cast<const uint8_t*>(f.name.data()), f.name.size()});
    }
    return w.ok() ? w.size() : 0;
}

inline bool parseClipFileList(std::span<const uint8_t> data, std::vector<ClipFileDesc>& out) {
    if (data.size() < 2 || data.size() > kClipTextMaxBytes)
        return false;
    ByteReader r(data);
    const uint16_t count = r.get<uint16_t>();
    if (!r.ok() || count == 0 || count > kClipFilesMaxEntries)
        return false;
    std::vector<ClipFileDesc> parsed;
    parsed.reserve(count);
    for (uint16_t i = 0; i < count; ++i) {
        ClipFileDesc f;
        uint16_t nameLen = 0;
        if (!r.get(f.flags, f.size, nameLen))
            return false;
        if ((f.flags & ~kClipFileFlagDirectory) != 0 || nameLen == 0 || nameLen > kClipFileNameMaxBytes ||
            r.rest().size() < nameLen)
            return false;
        f.name.assign(reinterpret_cast<const char*>(r.rest().data()), nameLen);
        if (!r.take(nameLen) || !validClipFileName(f.name))
            return false;
        if (f.isDirectory() && f.size != 0)
            return false;
        for (const auto& prev : parsed)
            if (prev.name == f.name)
                return false;
        parsed.push_back(std::move(f));
    }
    if (!r.rest().empty())
        return false;
    out = std::move(parsed);
    return true;
}

// Clipboard HTML payload: plainLen(u16 LE), plain UTF-8, html UTF-8. Both
// parts are bounded by kClipTextMaxBytes; html must be non-empty. Rich text
// targets paste the HTML, plain targets keep the UTF-8 fallback.
inline size_t buildClipHtmlPayload(std::span<uint8_t> out, std::string_view plain, std::string_view html) {
    if (html.empty() || plain.size() > kClipTextMaxBytes || html.size() > kClipTextMaxBytes ||
        plain.size() + html.size() + 2 > kClipTextMaxBytes)
        return 0;
    ByteWriter w(out);
    w.put(static_cast<uint16_t>(plain.size()));
    w.putBytes({reinterpret_cast<const uint8_t*>(plain.data()), plain.size()});
    w.putBytes({reinterpret_cast<const uint8_t*>(html.data()), html.size()});
    return w.ok() ? w.size() : 0;
}

inline bool parseClipHtmlPayload(std::span<const uint8_t> data, std::string& plain, std::string& html) {
    if (data.size() < 3 || data.size() > kClipTextMaxBytes)
        return false;
    ByteReader r(data);
    const uint16_t plainLen = r.get<uint16_t>();
    if (!r.ok() || plainLen > r.rest().size() || r.rest().size() == plainLen)
        return false;
    const auto rest = r.rest();
    plain.assign(reinterpret_cast<const char*>(rest.data()), plainLen);
    html.assign(reinterpret_cast<const char*>(rest.data() + plainLen), rest.size() - plainLen);
    return !html.empty();
}

inline size_t buildClipUpdate(std::span<uint8_t> out, const AllowAuth& auth, uint64_t clock, ClipMode mode,
                              std::span<const uint8_t> text) {
    if (mode != ClipMode::Text && mode != ClipMode::Clear && mode != ClipMode::Files && mode != ClipMode::Html)
        return 0;
    if ((mode == ClipMode::Text || mode == ClipMode::Html) && text.size() > kClipTextMaxBytes)
        return 0;
    if (mode == ClipMode::Clear && !text.empty())
        return 0;
    if (mode == ClipMode::Files) {
        std::vector<ClipFileDesc> files;
        if (!parseClipFileList(text, files))
            return 0;
    }
    if (mode == ClipMode::Html) {
        std::string plain;
        std::string html;
        if (!parseClipHtmlPayload(text, plain, html))
            return 0;
    }
    ByteWriter w(out);
    w.put(ReliableApp::ClipUpdate);
    write(w, auth);
    w.put(clock, mode, text);
    return w.ok() ? w.size() : 0;
}

inline size_t buildClipFilesUpdate(std::span<uint8_t> out, const AllowAuth& auth, uint64_t clock,
                                   std::span<const ClipFileDesc> files) {
    std::vector<uint8_t> encoded(kClipTextMaxBytes);
    const size_t n = buildClipFileList(encoded, files);
    if (!n)
        return 0;
    return buildClipUpdate(out, auth, clock, ClipMode::Files, {encoded.data(), n});
}

inline bool validClipPngChunk(uint32_t total, uint32_t offset, size_t size) {
    return total != 0 && total <= kClipPngMaxBytes && offset < total && offset % kClipPngChunkBytes == 0 &&
           size == std::min<size_t>(kClipPngChunkBytes, total - offset);
}

inline size_t buildClipPngChunk(std::span<uint8_t> out, const AllowAuth& auth, uint64_t clock, uint32_t total,
                                uint32_t offset, std::span<const uint8_t> data) {
    if (!validClipPngChunk(total, offset, data.size()))
        return 0;
    ByteWriter w(out);
    w.put(ReliableApp::ClipUpdate);
    write(w, auth);
    w.put(clock, ClipMode::Png, total, offset, data);
    return w.ok() ? w.size() : 0;
}

inline bool parseClipUpdate(std::span<const uint8_t> msg, ClipUpdateMsg& out) {
    if (msg.size() < 1 + kAllowAuthSize + 8 + 1)
        return false;
    ByteReader r(msg);
    if (static_cast<ReliableApp>(r.get<uint8_t>()) != ReliableApp::ClipUpdate)
        return false;
    if (!read(r, out.auth))
        return false;
    r.get(out.clock, out.mode);
    if (!r.ok())
        return false;
    out.total = out.offset = 0;
    if (out.mode == static_cast<uint8_t>(ClipMode::Png)) {
        r.get(out.total, out.offset);
        out.data = r.rest();
        return r.ok() && validClipPngChunk(out.total, out.offset, out.data.size());
    }
    out.data = r.rest();
    out.files.clear();
    if (!r.ok())
        return false;
    const bool text = out.mode == static_cast<uint8_t>(ClipMode::Text) ||
                      out.mode == static_cast<uint8_t>(ClipMode::Html);
    if (!text && out.mode != static_cast<uint8_t>(ClipMode::Clear) &&
        out.mode != static_cast<uint8_t>(ClipMode::Files))
        return false;
    if (out.mode == static_cast<uint8_t>(ClipMode::Clear) && !out.data.empty())
        return false;
    if (out.data.size() > kClipTextMaxBytes)
        return false;
    if (out.mode == static_cast<uint8_t>(ClipMode::Files)) {
        std::vector<ClipFileDesc> files;
        if (!parseClipFileList(out.data, files))
            return false;
        out.files = std::move(files);
    }
    if (out.mode == static_cast<uint8_t>(ClipMode::Html)) {
        std::string plain;
        std::string html;
        if (!parseClipHtmlPayload(out.data, plain, html))
            return false;
    }
    return true;
}

inline bool clipUpdateSupportedByCaps(const ClipUpdateMsg& msg, uint32_t peerCaps) {
    if (msg.mode == static_cast<uint8_t>(ClipMode::Png))
        return (peerCaps & kCapClipPng) != 0;
    if (msg.mode == static_cast<uint8_t>(ClipMode::Files))
        return (peerCaps & kCapClipFiles) != 0;
    if (msg.mode == static_cast<uint8_t>(ClipMode::Html))
        return (peerCaps & kCapClipHtml) != 0;
    return true;
}

inline size_t buildClipFileGet(std::span<uint8_t> out, const ClipFileGetMsg& m) {
    if (m.transferId == 0)
        return 0;
    return protocol_detail::writeFields(out, ReliableApp::ClipFileGet, m.auth.senderAllowRev,
                                        m.auth.receiverAllowRev, m.transferId, m.clock, m.index);
}

inline bool parseClipFileGet(std::span<const uint8_t> msg, ClipFileGetMsg& out) {
    return msg.size() == 1 + kClipFileRequestBodySize && msg[0] == static_cast<uint8_t>(ReliableApp::ClipFileGet) &&
           protocol_detail::readTaggedBody<kClipFileRequestBodySize>(
               msg, out.auth.senderAllowRev, out.auth.receiverAllowRev, out.transferId, out.clock, out.index) &&
           out.transferId != 0;
}

inline size_t buildClipFilePull(std::span<uint8_t> out, const ClipFilePullMsg& m) {
    if (m.transferId == 0)
        return 0;
    return protocol_detail::writeFields(out, ReliableApp::ClipFilePull, m.auth.senderAllowRev,
                                        m.auth.receiverAllowRev, m.transferId, m.clock, m.index);
}

inline bool parseClipFilePull(std::span<const uint8_t> msg, ClipFilePullMsg& out) {
    return msg.size() == 1 + kClipFileRequestBodySize && msg[0] == static_cast<uint8_t>(ReliableApp::ClipFilePull) &&
           protocol_detail::readTaggedBody<kClipFileRequestBodySize>(
               msg, out.auth.senderAllowRev, out.auth.receiverAllowRev, out.transferId, out.clock, out.index) &&
           out.transferId != 0;
}

inline size_t buildFileVerifyResult(std::span<uint8_t> out, uint32_t fileId, FileVerifyStatus status) {
    return protocol_detail::writeFields(out, ReliableApp::FileVerifyResult, fileId, static_cast<uint8_t>(status));
}

inline bool parseFileVerifyResult(std::span<const uint8_t> msg, FileVerifyResultMsg& out) {
    return protocol_detail::readTaggedBody<kFileVerifyResultBodySize>(msg, out.fileId, out.status) &&
           out.status <= static_cast<uint8_t>(FileVerifyStatus::Failed);
}

inline size_t buildClipResult(std::span<uint8_t> out, uint64_t clock, ClipStatus status) {
    return protocol_detail::writeFields(out, ReliableApp::ClipResult, clock, status);
}

inline bool parseClipResult(std::span<const uint8_t> msg, ClipResultMsg& out) {
    return protocol_detail::readTaggedBody<kClipResultBodySize>(msg, out.clock, out.status) && out.status <= 3;
}

inline size_t buildPasteResult(std::span<uint8_t> out, uint64_t seq, PasteStatus status) {
    return protocol_detail::writeFields(out, ReliableApp::PasteResult, seq, status);
}

inline bool parsePasteResult(std::span<const uint8_t> msg, PasteResultMsg& out) {
    return protocol_detail::readTaggedBody<kPasteResultBodySize>(msg, out.seq, out.status) && out.status <= 3;
}

inline size_t buildFileResult(std::span<uint8_t> out, uint32_t fileId, uint32_t part, FileStatus status) {
    return protocol_detail::writeFields(out, ReliableApp::FileResult, fileId, part, status);
}

inline bool parseFileResult(std::span<const uint8_t> msg, FileResultMsg& out) {
    return protocol_detail::readTaggedBody<kFileResultBodySize>(msg, out.fileId, out.part, out.status) &&
           out.status <= 2;
}

inline size_t buildFileResume(std::span<uint8_t> out, uint32_t fileId, uint32_t bitmapOffset, bool last,
                              std::span<const uint8_t> bitmap) {
    return protocol_detail::writeFields(out, ReliableApp::FileResume, fileId, bitmapOffset, static_cast<uint8_t>(last),
                                        bitmap);
}

inline bool parseFileResume(std::span<const uint8_t> msg, FileResumeMsg& out) {
    if (msg.size() < 1 + kFileResumeHeaderSize || msg.size() > 1 + kFileResumeHeaderSize + kFileResumeSliceBytes)
        return false;
    ByteReader r(msg.subspan(1));
    r.get(out.fileId, out.bitmapOffset);
    const uint8_t last = r.get<uint8_t>();
    out.last = last == 1;
    out.bitmap = r.rest();
    return r.ok() && last <= 1;
}

// ---------------------------------------------------------------------------
// File browser builders and parsers
// ---------------------------------------------------------------------------

namespace protocol_detail {

inline std::span<const uint8_t> textBytes(std::string_view text) {
    return {reinterpret_cast<const uint8_t*>(text.data()), text.size()};
}

}  // namespace protocol_detail

inline size_t buildFileMeta(std::span<uint8_t> out, const FileMetaMsg& m) {
    if (m.name.empty() || m.name.size() > kFileMetaMaxName || m.dir.size() > kFilePathMax ||
        (m.flags & ~kFileMetaFlagClipboard) != 0)
        return 0;
    const bool extended = m.flags != 0 || m.hasHash;
    ByteWriter w(out);
    w.put(static_cast<uint8_t>(ReliableApp::FileMeta));
    write(w, m.auth);
    w.put(m.fileId, m.chunkCount, m.fileSize, static_cast<uint16_t>(m.name.size()));
    w.putBytes(protocol_detail::textBytes(m.name));
    if (!m.dir.empty() || extended) {
        w.put(static_cast<uint16_t>(m.dir.size()));
        w.putBytes(protocol_detail::textBytes(m.dir));
    }
    if (extended) {
        w.put(m.flags);
        if (m.hasHash)
            w.putBytes(m.hash);
    }
    return w.ok() ? w.size() : 0;
}

// The trailing directory is optional: a message that ends after the name
// keeps the original layout, which is what an older host expects. A newer
// host also accepts the optional flags byte followed by an optional 32-byte
// file hash.
inline bool parseFileMeta(std::span<const uint8_t> msg, FileMetaMsg& out) {
    if (msg.size() < 1 + kFileMetaHeaderSize || msg[0] != static_cast<uint8_t>(ReliableApp::FileMeta))
        return false;
    ByteReader r(msg.subspan(1));
    FileMetaMsg parsed;
    if (!read(r, parsed.auth) || !r.get(parsed.fileId, parsed.chunkCount, parsed.fileSize))
        return false;
    const uint16_t nameLen = r.get<uint16_t>();
    if (!r.ok() || nameLen == 0 || nameLen > kFileMetaMaxName || r.rest().size() < nameLen)
        return false;
    parsed.name.assign(reinterpret_cast<const char*>(r.rest().data()), nameLen);
    if (!r.take(nameLen))
        return false;
    if (r.rest().empty()) {
        out = std::move(parsed);
        return true;
    }
    const uint16_t dirLen = r.get<uint16_t>();
    if (!r.ok() || dirLen > kFilePathMax || r.rest().size() < dirLen)
        return false;
    const auto dirBytes = r.rest().first(dirLen);
    if (dirLen > 0)
        parsed.dir.assign(reinterpret_cast<const char*>(dirBytes.data()), dirLen);
    if (!r.take(dirLen))
        return false;
    if (r.rest().empty()) {
        if (dirLen == 0)
            return false;
        out = std::move(parsed);
        return true;
    }
    const uint8_t flags = r.get<uint8_t>();
    if (!r.ok() || (flags & ~kFileMetaFlagClipboard) != 0)
        return false;
    parsed.flags = flags;
    if (!r.rest().empty()) {
        if (r.rest().size() != kFileHashSize)
            return false;
        r.getBytes(parsed.hash);
        parsed.hasHash = r.ok();
    }
    if (!parsed.hasHash && parsed.flags == 0)
        return false;
    out = std::move(parsed);
    return true;
}

inline size_t buildFileChunk(std::span<uint8_t> out, const FileChunkMsg& m) {
    if (m.data.empty() || m.data.size() > kFileChunkSize)
        return 0;
    ByteWriter w(out);
    w.put(static_cast<uint8_t>(ReliableApp::FileChunk));
    write(w, m.auth);
    w.put(m.fileId, m.chunkIndex, m.data);
    return w.ok() ? w.size() : 0;
}

inline bool parseFileChunk(std::span<const uint8_t> msg, FileChunkMsg& out) {
    if (msg.size() < 1 + kFileChunkHeaderSize || msg[0] != static_cast<uint8_t>(ReliableApp::FileChunk))
        return false;
    ByteReader r(msg.subspan(1));
    FileChunkMsg parsed;
    if (!read(r, parsed.auth) || !r.get(parsed.fileId, parsed.chunkIndex))
        return false;
    parsed.data = r.rest();
    if (parsed.data.empty() || parsed.data.size() > kFileChunkSize)
        return false;
    out = parsed;
    return true;
}

inline size_t buildDirList(std::span<uint8_t> out, const DirListMsg& m) {
    if (m.path.size() > kFilePathMax)
        return 0;
    ByteWriter w(out);
    w.put(static_cast<uint8_t>(ReliableApp::DirList));
    write(w, m.auth);
    w.put(m.requestId, static_cast<uint16_t>(m.path.size()));
    w.putBytes(protocol_detail::textBytes(m.path));
    return w.ok() ? w.size() : 0;
}

inline bool parseDirList(std::span<const uint8_t> msg, DirListMsg& out) {
    if (msg.size() < 1 + kDirListHeaderSize || msg[0] != static_cast<uint8_t>(ReliableApp::DirList))
        return false;
    ByteReader r(msg.subspan(1));
    DirListMsg parsed;
    if (!read(r, parsed.auth) || !r.get(parsed.requestId))
        return false;
    const uint16_t pathLen = r.get<uint16_t>();
    if (!r.ok() || pathLen > kFilePathMax || r.rest().size() != pathLen)
        return false;
    parsed.path.assign(reinterpret_cast<const char*>(r.rest().data()), pathLen);
    out = std::move(parsed);
    return true;
}

inline size_t buildDirListResult(std::span<uint8_t> out, const DirListResultMsg& m) {
    if (m.path.size() > kFilePathMax || m.status > static_cast<uint8_t>(DirStatus::Failed))
        return 0;
    size_t need = 1 + kDirListResultHeaderSize + m.path.size();
    for (const auto& e : m.entries) {
        if (e.type < static_cast<uint8_t>(DirEntryType::File) || e.type > static_cast<uint8_t>(DirEntryType::Other) ||
            e.name.empty() || e.name.size() > kFileMetaMaxName)
            return 0;
        need += kDirEntryHeaderSize + e.name.size();
    }
    if (need > kDirListResultMax || need > out.size())
        return 0;
    ByteWriter w(out);
    w.put(static_cast<uint8_t>(ReliableApp::DirListResult), m.requestId, m.status, static_cast<uint8_t>(m.last ? 1 : 0),
          static_cast<uint16_t>(m.path.size()));
    w.putBytes(protocol_detail::textBytes(m.path));
    for (const auto& e : m.entries) {
        w.put(e.type, e.size, e.mtimeSec, static_cast<uint16_t>(e.name.size()));
        w.putBytes(protocol_detail::textBytes(e.name));
    }
    return w.ok() ? w.size() : 0;
}

inline bool parseDirListResult(std::span<const uint8_t> msg, DirListResultMsg& out) {
    if (msg.size() < 1 + kDirListResultHeaderSize || msg.size() > kDirListResultMax ||
        msg[0] != static_cast<uint8_t>(ReliableApp::DirListResult))
        return false;
    ByteReader r(msg.subspan(1));
    DirListResultMsg parsed;
    uint8_t last = 0;
    if (!r.get(parsed.requestId, parsed.status, last))
        return false;
    if (last > 1 || parsed.status > static_cast<uint8_t>(DirStatus::Failed))
        return false;
    parsed.last = last == 1;
    const uint16_t pathLen = r.get<uint16_t>();
    if (!r.ok() || pathLen > kFilePathMax || r.rest().size() < pathLen)
        return false;
    parsed.path.assign(reinterpret_cast<const char*>(r.rest().data()), pathLen);
    if (!r.take(pathLen))
        return false;
    while (!r.rest().empty()) {
        DirEntry e;
        uint16_t nameLen = 0;
        if (!r.get(e.type, e.size, e.mtimeSec, nameLen))
            return false;
        if (e.type < static_cast<uint8_t>(DirEntryType::File) || e.type > static_cast<uint8_t>(DirEntryType::Other) ||
            nameLen == 0 || nameLen > kFileMetaMaxName || r.rest().size() < nameLen)
            return false;
        e.name.assign(reinterpret_cast<const char*>(r.rest().data()), nameLen);
        if (!r.take(nameLen))
            return false;
        parsed.entries.push_back(std::move(e));
    }
    out = std::move(parsed);
    return true;
}

inline size_t buildFileGet(std::span<uint8_t> out, const FileGetMsg& m) {
    if (m.path.empty() || m.path.size() > kFilePathMax)
        return 0;
    ByteWriter w(out);
    w.put(static_cast<uint8_t>(ReliableApp::FileGet));
    write(w, m.auth);
    w.put(m.transferId, m.startChunk, static_cast<uint16_t>(m.path.size()));
    w.putBytes(protocol_detail::textBytes(m.path));
    return w.ok() ? w.size() : 0;
}

inline bool parseFileGet(std::span<const uint8_t> msg, FileGetMsg& out) {
    if (msg.size() < 1 + kFileGetHeaderSize || msg[0] != static_cast<uint8_t>(ReliableApp::FileGet))
        return false;
    ByteReader r(msg.subspan(1));
    FileGetMsg parsed;
    if (!read(r, parsed.auth) || !r.get(parsed.transferId, parsed.startChunk))
        return false;
    const uint16_t pathLen = r.get<uint16_t>();
    if (!r.ok() || pathLen == 0 || pathLen > kFilePathMax || r.rest().size() != pathLen)
        return false;
    parsed.path.assign(reinterpret_cast<const char*>(r.rest().data()), pathLen);
    out = std::move(parsed);
    return true;
}

inline size_t buildFileGetMeta(std::span<uint8_t> out, const FileGetMetaMsg& m) {
    if (m.name.size() > kFileMetaMaxName || m.status > static_cast<uint8_t>(FileGetStatus::Failed))
        return 0;
    ByteWriter w(out);
    w.put(static_cast<uint8_t>(ReliableApp::FileGetMeta), m.transferId, m.status, m.chunkCount, m.fileSize, m.mtimeSec,
          static_cast<uint16_t>(m.name.size()));
    w.putBytes(protocol_detail::textBytes(m.name));
    return w.ok() ? w.size() : 0;
}

inline bool parseFileGetMeta(std::span<const uint8_t> msg, FileGetMetaMsg& out) {
    if (msg.size() < 1 + kFileGetMetaHeaderSize || msg[0] != static_cast<uint8_t>(ReliableApp::FileGetMeta))
        return false;
    ByteReader r(msg.subspan(1));
    FileGetMetaMsg parsed;
    if (!r.get(parsed.transferId, parsed.status, parsed.chunkCount, parsed.fileSize, parsed.mtimeSec))
        return false;
    if (parsed.status > static_cast<uint8_t>(FileGetStatus::Failed))
        return false;
    const uint16_t nameLen = r.get<uint16_t>();
    if (!r.ok() || nameLen > kFileMetaMaxName || r.rest().size() != nameLen)
        return false;
    parsed.name.assign(reinterpret_cast<const char*>(r.rest().data()), nameLen);
    out = std::move(parsed);
    return true;
}

inline size_t buildFileData(std::span<uint8_t> out, const FileDataMsg& m) {
    if (m.data.empty() || m.data.size() > kFileChunkSize)
        return 0;
    ByteWriter w(out);
    w.put(static_cast<uint8_t>(ReliableApp::FileData), m.transferId, m.chunkIndex, m.data);
    return w.ok() ? w.size() : 0;
}

inline bool parseFileData(std::span<const uint8_t> msg, FileDataMsg& out) {
    if (msg.size() <= 1 + kFileDataHeaderSize || msg.size() > 1 + kFileDataHeaderSize + kFileChunkSize ||
        msg[0] != static_cast<uint8_t>(ReliableApp::FileData))
        return false;
    ByteReader r(msg.subspan(1));
    FileDataMsg parsed;
    if (!r.get(parsed.transferId, parsed.chunkIndex))
        return false;
    parsed.data = r.rest();
    out = parsed;
    return true;
}

inline size_t buildFileAck(std::span<uint8_t> out, uint32_t transferId, uint32_t chunkIndex, uint8_t status) {
    return protocol_detail::writeFields(out, ReliableApp::FileAck, transferId, chunkIndex, status);
}

inline bool parseFileAck(std::span<const uint8_t> msg, FileAckMsg& out) {
    return !msg.empty() && msg[0] == static_cast<uint8_t>(ReliableApp::FileAck) &&
           protocol_detail::readTaggedBody<kFileAckBodySize>(msg, out.transferId, out.chunkIndex, out.status) &&
           out.status <= 1;
}

inline size_t buildFileCtl(std::span<uint8_t> out, const FileCtlMsg& m) {
    if (m.action < static_cast<uint8_t>(FileCtlAction::Cancel) ||
        m.action > static_cast<uint8_t>(FileCtlAction::Resume))
        return 0;
    return protocol_detail::writeFields(out, ReliableApp::FileCtl, m.auth.senderAllowRev, m.auth.receiverAllowRev,
                                        m.transferId, m.action);
}

inline bool parseFileCtl(std::span<const uint8_t> msg, FileCtlMsg& out) {
    return !msg.empty() && msg[0] == static_cast<uint8_t>(ReliableApp::FileCtl) &&
           protocol_detail::readTaggedBody<kFileCtlBodySize>(msg, out.auth.senderAllowRev, out.auth.receiverAllowRev,
                                                             out.transferId, out.action) &&
           out.action >= static_cast<uint8_t>(FileCtlAction::Cancel) &&
           out.action <= static_cast<uint8_t>(FileCtlAction::Resume);
}

inline size_t buildFileOp(std::span<uint8_t> out, const FileOpMsg& m) {
    if (m.op < static_cast<uint8_t>(FileOpKind::Delete) || m.op > static_cast<uint8_t>(FileOpKind::Mkdir) ||
        m.path.empty() || m.path.size() > kFilePathMax || m.arg.size() > kFileMetaMaxName)
        return 0;
    ByteWriter w(out);
    w.put(static_cast<uint8_t>(ReliableApp::FileOp));
    write(w, m.auth);
    w.put(m.requestId, m.op, static_cast<uint16_t>(m.path.size()));
    w.putBytes(protocol_detail::textBytes(m.path));
    w.put(static_cast<uint16_t>(m.arg.size()));
    w.putBytes(protocol_detail::textBytes(m.arg));
    return w.ok() ? w.size() : 0;
}

inline bool parseFileOp(std::span<const uint8_t> msg, FileOpMsg& out) {
    if (msg.size() < 1 + kFileOpHeaderSize || msg[0] != static_cast<uint8_t>(ReliableApp::FileOp))
        return false;
    ByteReader r(msg.subspan(1));
    FileOpMsg parsed;
    if (!read(r, parsed.auth) || !r.get(parsed.requestId, parsed.op))
        return false;
    if (parsed.op < static_cast<uint8_t>(FileOpKind::Delete) || parsed.op > static_cast<uint8_t>(FileOpKind::Mkdir))
        return false;
    const uint16_t pathLen = r.get<uint16_t>();
    if (!r.ok() || pathLen == 0 || pathLen > kFilePathMax || r.rest().size() < pathLen)
        return false;
    parsed.path.assign(reinterpret_cast<const char*>(r.rest().data()), pathLen);
    if (!r.take(pathLen))
        return false;
    const uint16_t argLen = r.get<uint16_t>();
    if (!r.ok() || argLen > kFileMetaMaxName || r.rest().size() != argLen)
        return false;
    parsed.arg.assign(reinterpret_cast<const char*>(r.rest().data()), argLen);
    out = std::move(parsed);
    return true;
}

inline size_t buildFileOpResult(std::span<uint8_t> out, uint32_t requestId, FileOpStatus status) {
    return protocol_detail::writeFields(out, ReliableApp::FileOpResult, requestId, status);
}

inline bool parseFileOpResult(std::span<const uint8_t> msg, FileOpResultMsg& out) {
    return !msg.empty() && msg[0] == static_cast<uint8_t>(ReliableApp::FileOpResult) &&
           protocol_detail::readTaggedBody<kFileOpResultBodySize>(msg, out.requestId, out.status) && out.status <= 5;
}

// ---------------------------------------------------------------------------
// Reliable chunk framing (unchanged from v2)
// ---------------------------------------------------------------------------

struct ReliableChunk {
    uint32_t messageId = 0;
    uint16_t fragIndex = 0;
    uint16_t fragCount = 0;
    std::span<const uint8_t> payload;
};

inline size_t writeReliableChunk(std::span<uint8_t> out, uint32_t messageId, uint16_t fragIndex, uint16_t fragCount,
                                 std::span<const uint8_t> payload) {
    return protocol_detail::writeFields(out, ControlType::ReliableChunk, messageId, fragIndex, fragCount, payload);
}

inline ReliableChunk readReliableChunk(ByteReader& r) {
    ReliableChunk m;
    r.get(m.messageId, m.fragIndex, m.fragCount);
    m.payload = r.rest();
    if (m.payload.empty())
        r.fail();
    return m;
}

inline size_t writeReliableAck(std::span<uint8_t> out, uint32_t messageId, uint64_t bitmap) {
    return protocol_detail::writeFields(out, ControlType::ReliableAck, messageId, bitmap);
}

// Builds a control datagram into buf, returns its size (0 on overflow).
template <typename Msg>
size_t buildControl(std::span<uint8_t> buf, uint64_t seq, const Msg& msg) {
    ByteWriter w(buf);
    write(w, PacketHeader{Channel::Control, 0, 0, seq});
    write(w, msg);
    return w.ok() ? w.size() : 0;
}

}  // namespace remoteflash
