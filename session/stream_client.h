#pragma once

#include <atomic>
#include <condition_variable>
#include <cstdint>
#include <deque>
#include <functional>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <thread>
#include <vector>

#include "remoteflash/clipboard_file_bridge.h"
#include "remoteflash/hid_keyboard.h"
#include "remoteflash/host_status_state.h"
#include "remoteflash/protocol.h"
#include "remoteflash/upload_verify.h"
#include "remoteflash/reassembler.h"
#include "remoteflash/handshake.h"
#include "remoteflash/uv_socket.h"
#include "remoteflash/uv_tcp.h"

namespace remoteflash {

using RelayProxyResolver = int (*)(const char* destination, char* proxyHost, int proxyHostSize, int* proxyPort);

enum SessionFail : int {
    kSessionFailNone = 0,
    kSessionFailHostKeyChanged = 1,
    kSessionFailVersionMismatch = 2,
    kSessionFailBadSignature = 3,
    kSessionFailSocket = 4,
    kSessionFailAuth = 5,
    // First-contact direct connection: the user refused the host fingerprint.
    kSessionFailHostKeyRejected = 6,
    kSessionFailForwardAccessKeyRejected = 7,
    kSessionFailRelayAuth = 8,
    kSessionFailDisconnectedByHost = 9
};

// Why the last file upload stopped. Cleared when the next file starts, so a
// nonzero value without an active upload is the UI's error to show.
enum FileFail : int {
    kFileFailNone = 0,
    kFileFailOpen = 1,      // the local file could not be read
    kFileFailRejected = 2,  // the host refused the meta or a chunk
    kFileFailWrite = 3,     // the host could not write a chunk
    kFileFailTimeout = 4,   // no progress for too long
    kFileFailLocalWrite = 5, // a download could not be written to the local file
};

// Where the current connection attempt is. Unlike SessionFail this is not an
// error: it lets the control center show "waiting for the relay" separately
// from "handshaking", and lets a timeout say which leg stalled.
enum ConnectStage : int {
    kConnectIdle = 0,
    kConnectResolving = 1,    // DNS for the host/relay address
    kConnectRendezvous = 2,   // device-id mode: waiting for the master lookup/pairing reply
    kConnectProbing = 3,      // candidates racing: bind, hole punch, first Hello
    kConnectHandshaking = 4,  // keys derived, waiting for an authenticated record
    kConnectActivating = 5,   // SessionOpen sent, waiting for the host to accept
    kConnectActive = 6,
    kConnectFailed = 7,
    kConnectHostUnavailable = 8,  // the master has no registration on the available transports
    kConnectNoForwarder = 9
};

// Counters are summed by the worker threads and drained by the UI once a second.
struct ClientStats {
    std::atomic<uint64_t> framesDecoded{0};
    std::atomic<uint64_t> framesRendered{0};
    std::atomic<uint64_t> bytes{0};
    std::atomic<uint64_t> decodeTimeUs{0};      // sum, packet in -> picture out
    std::atomic<uint64_t> decodedLatencyUs{0};  // sum, capture -> decoded
    std::atomic<uint64_t> currentDecodedLatencyUs{0};  // smoothed, capture -> decoded
    std::atomic<uint64_t> renderLatencyUs{0};   // sum, capture -> handed to the renderer
    std::atomic<uint64_t> nacksSent{0};
    std::atomic<uint64_t> packetsLost{0};       // total, from gaps in the packet sequence
    std::atomic<uint64_t> lossEvents{0};        // total, frames given up on
    std::atomic<uint64_t> backlogDrops{0};      // total
    std::atomic<int64_t> rttUs{-1};
    std::atomic<uint32_t> cursorX{0};
    std::atomic<uint32_t> cursorY{0};
    std::atomic<bool> cursorReceived{false};
    std::atomic<bool> cursorVisible{false};
    std::atomic<uint32_t> cursorShape{0};
    std::atomic<int> videoWidth{0};
    std::atomic<int> videoHeight{0};
    std::atomic<int> failReason{0};  // SessionFail: why the session is not up; cleared by valid traffic
    // ConnectStage: progress of the current attempt. Reset by start() and
    // advanced by the session thread; the UI polls it while not activated.
    std::atomic<int> connectStage{kConnectIdle};
    // v3: true once the session is activated (SessionOpen exchange done on the
    // winning candidate). UI "connected" follows this, not raw rtt, so a
    // handshaking candidate never looks usable.
    std::atomic<bool> activated{false};
    std::atomic<bool> overTcp{false};  // current path transport
    // Measured path state, published by the session for the UI: 0 = relay
    // UDP, 1 = direct UDP (punched), 2 = TCP. Score is 0..1000.
    std::atomic<int> pathKind{-1};
    std::atomic<int> qualityScore{0};
    std::atomic<uint32_t> pathLossPermille{0};
    std::atomic<uint64_t> jitterUs{0};
    std::atomic<bool> udpMediaStalled{false};
};

// One received clipboard version awaiting UI application. mode: ClipMode.
// Applying it (or dropping it) must be reported back via reportClipboardResult.
struct IncomingClip {
    uint64_t clock = 0;
    uint8_t mode = 0;
    std::string data;
    // Parsed clipboard file descriptors for ClipMode::Files.
    std::vector<ClipFileDesc> files;
    // Local source paths for an outgoing Files clipboard (never on the wire).
    std::vector<std::string> localPaths;
};

struct IncomingPaste {
    uint64_t seq = 0;
    PasteStatus status = static_cast<PasteStatus>(0);
};

// Pre-serialization descriptor for one InputOp: the session assigns the
// operation sequence only when the reliable layer accepts the message, so a
// full window can never leave a permanent hole in the sequence space (§4).
struct OpDesc {
    InputOpKind kind = InputOpKind::Key;
    uint16_t page = kHidPageKeyboard;
    uint16_t usage = 0;
    uint8_t down = 0;
    uint8_t action = 0;   // Edit
    uint8_t button = 0;   // Button
    uint16_t x = 0;       // Button/Wheel coordinates (0..65535 over picture)
    uint16_t y = 0;
    int16_t dx = 0;       // Wheel, 120 units per click
    int16_t dy = 0;
    uint64_t clock = 0;   // Paste
    std::string text;     // CommitText utf-8
};

// Platform-neutral remote session: receives the encrypted video stream,
// reassembles compressed frames and handles input/clipboard/file traffic in
// the other direction. Decoding is NOT part of this class - it is inherently
// platform-specific (D3D11VA on Windows, MediaCodec on Android), so the
// platform layer runs its own decode loop consuming compressed frames through
// popCompressedFrame() and publishing them however the platform renders.
//
// Network I/O runs on libuv's loop thread; this class spawns no threads of
// its own beyond the parked netLoop frame.
//
// v3: paths race as candidates (UDP direct, UDP relay, TCP relay). Exactly one
// activates per session; permission-gated business runs over the reliable
// InputOp / clipboard / file messages with authorization revisions.
class StreamClient {
public:
    enum class Deployment { DirectIp, Forward, Enterprise };

    StreamClient() = default;
    ~StreamClient() { stop(); }

    // `relay` is an optional "host[:port]" discovery server (remoteflash_master): in id mode
    // the client looks the id up at the relay and keeps talking through it. Traffic stays
    // end-to-end encrypted either way; the relay only forwards opaque records.
    // `forceRelay` requires `relay` and disables the direct path entirely.
    // The device-id mode also drives the TCP fallback plane on the same
    // master/forwarder ports; IP mode stays UDP-direct only.
    bool start(const std::string& host, uint16_t port, std::string password, const std::string& relay = "",
               const std::string& id = "", bool forceRelay = false, bool relayTcpOnly = false, TcpProxy proxy = {},
               RelayProxyResolver relayProxyResolver = nullptr, Deployment deployment = Deployment::DirectIp,
               std::string deploymentId = {});
    // Optional relay credential. `relayKey` is the deployment access key used
    // by a standalone forwarder; `sessionGrant` is the control-plane signed
    // session grant an Enterprise lookup presents. Call before start; a session
    // grant takes precedence.
    void setRelayCredential(std::string relayKey, std::vector<uint8_t> sessionGrant) {
        relayKey_ = std::move(relayKey);
        setSessionGrant(std::move(sessionGrant));
    }
    // Replaces the signed session grant used by later rendezvous lookups.
    // Thread-safe: the platform renews it while the session runs so a
    // reconnect after the original lease expired still works.
    void setSessionGrant(std::vector<uint8_t> grant) {
        std::lock_guard lk(grantMutex_);
        sessionGrant_ = std::move(grant);
    }
    bool prepareManagedController(std::span<uint8_t> publicKey);
    std::vector<uint8_t> sessionGrantSnapshot() const {
        std::lock_guard lk(grantMutex_);
        return sessionGrant_;
    }
    void stop();

    // The platform reports an interface/route change (Wi-Fi to cellular, a
    // cable moved, a VPN came up). The session then re-binds the relay,
    // re-probes every path and shortens its loss timeouts; a live session
    // moves to the best surviving standby instead of waiting out the normal
    // heartbeat window.
    void notifyNetworkChanged() { netChangeGeneration_.fetch_add(1, std::memory_order_relaxed); }

    // Directory for per-device state (known_hosts today). Call before start;
    // empty falls back to the platform default (%APPDATA% on Windows).
    void setStateDir(std::string dir);

    // First-contact host key confirmation for direct (IP) connections. The
    // net thread completes the handshake, verifies the reply against the key it
    // carries, then stops before SessionOpen until the platform answers. The
    // prompt is also the fingerprint to show; accept pins the key and opens the
    // session, reject ends it with kSessionFailHostKeyRejected.
    struct HostKeyPrompt {
        std::string target;       // "host:port" as typed
        std::string fingerprint;  // formatFingerprint() of the 32-byte key
    };
    std::optional<HostKeyPrompt> hostKeyPrompt() const;
    void respondHostKey(bool accept);

    // Platform decode-loop interface. popCompressedFrame blocks up to
    // timeoutMs for the next reassembled compressed frame; returns false on
    // timeout or shutdown. requestKeyFrame drops everything queued and asks
    // the host for a key frame - call it whenever the platform decoder loses
    // its reference chain (init, reset, decode error).
    bool popCompressedFrame(CompleteFrame& out, int timeoutMs);
    void requestKeyFrame() { decoderNeedsKey_ = true; }

    // ------------------------------------------------------------------
    // Input (thread-safe). Coordinates normalized to 0..1 over the video.
    // ------------------------------------------------------------------

    // Physical key: USB HID usage page 0x07 + usage id, left/right modifiers
    // distinct. Gated by kCapKeyPhysical on both sides.
    void postKey(uint16_t page, uint16_t usage, bool down);
    // IME-committed UTF-8 text, one CommitText op. Gated by kCapTextEdit.
    void postCommitText(std::string utf8);
    // Structural edit: EditAction (Backspace/Enter/Tab). Gated by kCapTextEdit.
    void postEdit(uint8_t action);
    // Absolute pointer buttons 0..4 with the position of the action.
    void postMouseButton(int button, bool down, float x, float y);
    // Wheel in 120-unit clicks with fractional remainders preserved.
    void postWheel(int dxUnits, int dyUnits, float x, float y);
    // Realtime pointer position: latest-wins slot on the encrypted control
    // channel (never a reliable op).
    void postMouseMove(float x, float y);
    // Release every held key/button of this session (focus loss, disconnect).
    void postReleaseAll();
    // Paste the clipboard version identified by `clock` (the one this client
    // last published) - requires kCapPasteVersioned both ways.
    void postPaste();
    // Host Secure Attention Sequence (Ctrl+Alt+Del). Only the Windows service
    // host advertises kCapSecureAttention; the request is an ordered InputOp
    // gated on kCapKeyPhysical so watch mode and read-only sessions cannot use it.
    bool canSendSecureAttention() const;
    bool postSecureAttention();

    // Clipboard sync, thread-safe. postClipboardText queues a ClipUpdate for
    // reliable delivery to the host; fetchClipboardUpdate drains one received
    // version awaiting UI application; reportClipboardResult answers it.
    bool postClipboardText(std::string text);
    int postClipboardPng(std::string png);
    bool postClipboardHtml(std::string payload);
    // Local clipboard files (Windows Explorer copy): descriptors are sent on
    // the wire, localPaths stay in memory and are served only to a matching
    // host ClipFilePull for the published clock.
    int postClipboardFiles(std::vector<ClipFileDesc> files, std::vector<std::string> localPaths,
                           uint64_t clipboardSequence = 0);
    std::optional<IncomingClip> fetchClipboardUpdate();
    void reportClipboardResult(uint64_t clock, ClipStatus status);
    // Incoming clipboard file list prepared for local OLE publishing. The
    // returned bridge is handed to winClipboardPublishFiles; the network
    // thread starts ClipFileGet downloads when the shell asks for a stream.
    std::shared_ptr<ClipFileBridge> prepareIncomingClipboardFiles(uint64_t clock, std::span<const uint8_t> data);
    void dropIncomingClipboardFiles();
    // Paste results (per InputOp seq) for UI feedback.
    std::optional<IncomingPaste> fetchPasteResult();
    // Execution result for a clipboard version this client published.
    std::optional<ClipResultMsg> fetchClipResult();

    // File transfer, thread-safe. sendFile queues a local file for upload into
    // the host's default receive directory; files are sent one at a time in
    // queue order. The UI polls progress through the atomics below plus
    // currentFileName(). The transfer API further down is the full file
    // browser: uploads and downloads into or out of any directory, several at
    // once, with pause / resume / cancel.
    void sendFile(std::string path);
    std::string currentFileName();

    // ------------------------------------------------------------------
    // Remote file browser (thread-safe). Requests are queued for the network
    // thread; results and progress are polled. Every operation needs its
    // permission bit in effectiveAllow() (kCapFileBrowse for listing and
    // downloads, kCapFileModify for delete / rename / mkdir, kCapFileUpload
    // for uploads); without it the host answers Denied.
    // ------------------------------------------------------------------

    struct RemoteEntry {
        std::string name;
        uint8_t type = 0;  // DirEntryType
        uint64_t size = 0;
        uint64_t mtimeSec = 0;
    };
    struct DirListing {
        uint32_t requestId = 0;
        uint8_t status = 0;  // DirStatus
        std::string path;     // canonical directory the host listed; empty = root view
        std::vector<RemoteEntry> entries;
    };
    // Queues a directory listing; an empty path lists the host's root view.
    // Returns the request id. A newer request supersedes an unfinished one.
    uint32_t requestDirList(std::string path);
    // The next finished listing, or nullopt while none is ready.
    std::optional<DirListing> fetchDirListing();

    enum TransferState : int {
        kTransferQueued = 0,
        kTransferActive = 1,
        kTransferPaused = 2,
        kTransferDone = 3,
        kTransferFailed = 4,
        kTransferCancelled = 5,
    };
    struct TransferInfo {
        uint32_t id = 0;
        bool download = false;
        int state = kTransferQueued;  // TransferState
        int fail = kFileFailNone;     // FileFail
        std::string name;             // file name, for display
        std::string localPath;        // upload source / download destination
        std::string remotePath;       // host directory (upload) / host file (download)
        uint64_t size = 0;
        uint64_t done = 0;
    };
    // Uploads and downloads run at most this many at a time; the rest wait in
    // queue order.
    static constexpr size_t kMaxParallelTransfers = 4;
    // Queues an upload of `localPath` into the host directory `remoteDir`
    // (empty = the host's default receive directory). Returns the transfer id.
    uint32_t startUpload(std::string localPath, std::string remoteDir);
    // Queues a download of the host file `remotePath` to `localPath`, which is
    // overwritten when it exists. Returns the transfer id.
    uint32_t startDownload(std::string remotePath, std::string localPath);
    void pauseTransfer(uint32_t id);
    void resumeTransfer(uint32_t id);
    void cancelTransfer(uint32_t id);
    // Snapshot of every transfer in start order, finished ones included until
    // clearFinishedTransfers().
    std::vector<TransferInfo> transfers() const;
    void clearFinishedTransfers();

    // Host-side file operations: delete a file or an empty directory, rename
    // within its directory (never overwriting), create one directory. Each
    // returns a request id; the result arrives through fetchFileOpResult().
    uint32_t requestDelete(std::string path);
    uint32_t requestRename(std::string path, std::string newName);
    uint32_t requestMkdir(std::string path);
    std::optional<FileOpResultMsg> fetchFileOpResult();

    // Client-driven session requirement (media only in v3; clipboard moved to
    // the authorization layer). The host clamps it against the capabilities it
    // reported in MediaInfo. 0 caps mean "no requirement"; codec/chroma use
    // kMediaCodecAuto / kMediaChromaAuto for "host picks". Thread-safe.
    void setSessionConfig(uint32_t bitrateCapMbps, int fpsCap, uint8_t codec, uint8_t chroma);
    // Host media ceilings from the last MediaInfo, or nullopt before it
    // arrives. Thread-safe.
    std::optional<MediaInfoMsg> mediaInfo() const;

    struct RuntimeInfo {
        std::string localIp;
        std::string remoteIp;
        std::string hostIp;
        std::string hostVersion;
        std::string hostCapture;
        std::string hostEncoder;
        std::string localDecoder;
        std::string localCodec;
        std::optional<HostStatusMsg> hostStatus;
        uint64_t hostStatusReceivedUs = 0;
    };
    RuntimeInfo runtimeInfo() const;
    void setDecoderInfo(std::string decoder, std::string codec);
    // Local clipboard authorization: toggling publishes an AllowUpdate.
    // Stored and interpreted locally (bits 3/4/5).
    void setClipboardSyncEnabled(bool enabled);
    // File-transfer-only mode: keeps file permissions but never advertises
    // or consumes clipboard capabilities (including clipboard files).
    void setFileTransferOnlyMode(bool enabled) { fileTransferOnly_.store(enabled); }
    // Local read-only view of the negotiated allow bits (UI hints).
    uint32_t effectiveAllow() const { return effectiveAllow_.load(); }
    bool canManageVirtualDisplay() const;
    void setVirtualDisplayWatchMode(bool watch);
    bool requestVirtualDisplay(uint32_t requestId, bool add);
    std::optional<VirtualDisplayResultMsg> fetchVirtualDisplayResult();

    // Host monitor listing and switching (host capability kCapMonitorSwitch).
    // Gated by active encrypted control permission and watch mode; list
    // results keep the newest one and switch results are bounded.
    struct RemoteMonitor {
        uint8_t index = 0;
        uint8_t flags = 0;
        uint16_t width = 0;
        uint16_t height = 0;
        int32_t left = 0;
        int32_t top = 0;
        int32_t right = 0;
        int32_t bottom = 0;
        std::string name;
    };
    struct MonitorListing {
        uint32_t requestId = 0;
        uint8_t status = 0;
        std::vector<RemoteMonitor> monitors;
    };
    bool canManageMonitors() const;
    bool requestMonitorList(uint32_t requestId);
    // Releases an unfinished list/switch request by id (timeouts, panel close,
    // or a replacement list request). Late results for it are ignored and a
    // newer request id is never touched.
    bool cancelMonitorRequest(uint32_t requestId);
    std::optional<MonitorListing> fetchMonitorList();
    bool requestMonitorSwitch(uint32_t requestId, uint8_t index);
    std::optional<MonitorSwitchResultMsg> fetchMonitorSwitchResult();
    // The clipboard clock of the version last published by this client; 0 =
    // never. UI uses it for a "send and paste" flow.
    // Ask the session to paste the version at `clock` (mobile explicit flow).
    void postPasteClock(uint64_t clock);

    // Decode capabilities advertised to the host in every hello (kCodecCap*
    // bitmask). Static per device; call once before connecting. Zero means
    // unknown - the host falls back to its own codec preference.
    void setCodecCaps(uint8_t caps);
    std::atomic<uint64_t> fileBytesDone{0};
    std::atomic<uint64_t> fileBytesTotal{0};
    std::atomic<uint32_t> fileQueueCount{0};  // files waiting behind the active one
    std::atomic<int> fileFailReason{kFileFailNone};

    // Converts a host timestamp to the local clock.
    uint64_t toLocalUs(uint64_t hostTsUs) const {
        return static_cast<uint64_t>(static_cast<int64_t>(hostTsUs) - clockOffsetUs_.load());
    }

    ClientStats stats;

private:
    // netLoop resolves the endpoints on its own thread, then runs a NetSession
    // there: the frame keeps the session state alive while libuv's loop thread
    // runs the actual networking (same pattern as the host).
    class NetSession;
    void netLoop();

    UvSocket sock_;
    bool idMode_ = false;
    bool forceRelay_ = false;
    bool relayTcpOnly_ = false;
    TcpProxy relayProxy_;
    RelayProxyResolver relayProxyResolver_ = nullptr;
    bool relayEnabled_ = false;
    std::string deviceId_;
    std::string hostName_;
    uint16_t hostPort_ = 0;
    std::string relaySpec_;
    Deployment deployment_ = Deployment::DirectIp;
    std::string password_;
    // Short-lived host-issued reconnect credential. Kept across stop/start on
    // this handle so a full session restart (console session switch backoff)
    // still authenticates after the temporary password rotated. The UI never
    // supplies or sees it; a different password or target drops it.
    mutable std::mutex credentialMutex_;
    std::string sessionCredential_;
    std::string reconnectCredential_;
    std::string reconnectBasePassword_;
    std::string reconnectPinKey_;
    uint64_t reconnectExpiresUs_ = 0;
    uint64_t sessionNonce_ = 0;  // stable across restarts of the same target/profile handle
    std::string sessionNonceKey_;
    std::string currentSessionCredential() const;
    void noteReconnectCredential(std::string token, uint32_t ttlSec);
    IdentityKey managedController_;
    std::string relayKey_;
    mutable std::mutex grantMutex_;
    std::vector<uint8_t> sessionGrant_;
    std::string stateDir_;
    std::string pinKey_;
    std::thread net_;
    std::atomic<bool> run_{false};

    // First-contact host key prompt, written by the net thread and read by the
    // platform. hostKeyDecision_ is the platform's answer: 0 pending, 1 accept,
    // -1 reject. The net thread polls it on the housekeeping tick.
    mutable std::mutex hostKeyMutex_;
    std::optional<HostKeyPrompt> hostKeyPrompt_;
    std::atomic<int> hostKeyDecision_{0};
    void setHostKeyPrompt(HostKeyPrompt prompt);
    void clearHostKeyPrompt();

    std::mutex queueMutex_;
    std::condition_variable queueCv_;
    std::deque<CompleteFrame> queue_;

    std::atomic<bool> decoderNeedsKey_{false};
    std::atomic<uint64_t> clipPublishClock_{0};  // clock of the version last published by us
    std::mutex clipMutex_;
    std::deque<IncomingClip> clipIn_;  // written by the net thread
    std::deque<IncomingClip> clipOut_;  // written by the UI thread, clock assigned on publish
    std::atomic<bool> clipPngSupported_{false};
    std::atomic<bool> clipFilesSupported_{false};
    std::atomic<bool> clipHtmlSupported_{false};
    std::atomic<bool> fileTransferOnly_{false};
    mutable std::mutex clipFilesMutex_;
    std::shared_ptr<ClipFileBridge> activeClipFileBridge_;  // incoming Files being served locally
    std::shared_ptr<std::atomic<bool>> clipInGate_ = std::make_shared<std::atomic<bool>>(true);
    uint64_t lastIncomingFilesClock_ = 0;
    std::vector<ClipFileDesc> lastIncomingFiles_;
    std::string lastLocalClipFilesData_;  // guarded by clipMutex_
    uint64_t lastLocalFileSequence_ = 0;  // guarded by clipMutex_
    std::mutex resultMutex_;
    std::deque<IncomingPaste> pasteIn_;  // written by the net thread
    std::deque<ClipResultMsg> clipResults_;  // results for versions we published

    std::mutex cfgMutex_;
    uint32_t cfgBitrateMbps_ = 0;
    int cfgFps_ = 0;
    uint8_t cfgCodec_ = kMediaCodecAuto;
    uint8_t cfgChroma_ = kMediaChromaAuto;
    bool cfgClipboard_ = false;
    uint64_t cfgClipGeneration_ = 0;
    uint64_t cfgGeneration_ = 1;  // bumped on every change; net thread re-sends

    mutable std::mutex mediaMutex_;
    std::optional<MediaInfoMsg> mediaInfo_;
    mutable std::mutex runtimeMutex_;
    RuntimeInfo runtimeInfo_;
    uint64_t lastPublishedPathId_ = 0;
    Endpoint lastPublishedPeer_{};

    std::atomic<uint8_t> codecCaps_{0};  // kCodecCap* bitmask, written once at startup
    std::atomic<uint32_t> effectiveAllow_{0};
    std::atomic<uint32_t> hostCaps_{0};  // active host's advertised capabilities
    mutable std::mutex displayMutex_;
    bool displayAllowed_ = false;
    bool displayWatch_ = false;
    bool displayRevoke_ = false;  // latched even if watch is switched off before the next network tick
    std::deque<VirtualDisplayRequestMsg> displayRequests_;
    std::deque<uint32_t> displayOutstanding_;
    std::deque<VirtualDisplayResultMsg> displayResults_;
    bool monitorAllowed_ = false;
    std::deque<MonitorListRequestMsg> monitorListRequests_;
    std::deque<uint32_t> monitorListOutstanding_;
    std::optional<MonitorListing> monitorListResult_;
    std::deque<MonitorSwitchRequestMsg> monitorSwitchRequests_;
    std::deque<uint32_t> monitorSwitchOutstanding_;
    std::deque<MonitorSwitchResultMsg> monitorSwitchResults_;
    void setDisplayAllowed(bool allowed);
    void clearDisplayQueuesLocked();
    void setMonitorAllowed(bool allowed);
    void clearMonitorQueuesLocked();
    std::atomic<uint64_t> netChangeGeneration_{0};  // bumped by notifyNetworkChanged()

    std::mutex fileMutex_;
    // Legacy upload paths (the startup test hook). The network thread turns
    // them into transfers of the shared table.
    std::deque<std::string> fileQueue_;
    std::string fileActiveName_;  // written by the net thread

    // ------------------------------------------------------------------
    // Remote file browser: the queues between the UI thread and the network
    // thread, plus the shared transfer table.
    // ------------------------------------------------------------------
    // One queued directory listing. The network thread keeps only the newest
    // request: a listing supersedes the unfinished one before it.
    struct DirRequest {
        uint32_t requestId = 0;
        std::string path;
    };
    // One queued host-side file operation (delete / rename / mkdir).
    struct FileOpRequest {
        uint32_t requestId = 0;
        uint8_t op = 0;  // FileOpKind
        std::string path;
        std::string arg;
    };
    // A pause / resume / cancel request for one transfer.
    struct TransferCommand {
        uint8_t action = 0;  // FileCtlAction
        uint32_t id = 0;
    };
    // The shared view of one transfer. The network thread owns the file
    // handles and the chunk bookkeeping; this row is what the UI polls.
    struct TransferRow {
        uint32_t id = 0;
        bool download = false;
        int state = kTransferQueued;  // TransferState
        int fail = kFileFailNone;     // FileFail
        std::string name;
        std::string localPath;
        std::string remotePath;
        uint64_t size = 0;
        uint64_t done = 0;
    };
    mutable std::mutex fileBrowserMutex_;
    std::deque<DirRequest> dirRequests_;
    std::deque<DirListing> dirResults_;
    std::deque<FileOpRequest> fileOpRequests_;
    std::deque<FileOpResultMsg> fileOpResults_;
    std::deque<TransferCommand> transferCommands_;
    std::vector<TransferRow> transferRows_;
    std::atomic<uint32_t> nextTransferId_{1};
    uint32_t nextRequestId_ = 1;
    // Mirrors one transfer's state into the shared table (network thread).
    void setTransferState(uint32_t id, int state, int fail);
    void setTransferProgress(uint32_t id, uint64_t done, uint64_t size);
    // A fresh transfer id. 0 is reserved so an id is never "no transfer".
    uint32_t allocTransferId();
    // Drops the oldest finished rows when the table grew past its cap, so a
    // long session that never clears them cannot grow it without bound.
    void trimTransferRows();
    // Queues one host-side file operation and returns its request id.
    uint32_t queueFileOp(uint8_t op, std::string path, std::string arg);

    std::mutex inputMutex_;
    // v3 ordered business queue: op descriptors awaiting seq assignment and
    // the reliable window. Clipboard and file traffic keep their own queues;
    // input runs ahead of both (§2 control priority).
    std::deque<OpDesc> opIn_;
    std::deque<std::vector<uint8_t>> clipResultOut_;  // UI-confirmed ClipResult messages (guarded by resultMutex_)
    // realtime pointer slot (latest-wins), coalesced outside the reliable layer.
    std::mutex moveMutex_;
    uint16_t moveX_ = 0;
    uint16_t moveY_ = 0;
    bool moveDirty_ = false;

    std::atomic<int64_t> clockOffsetUs_{0};  // host clock - local clock
};

}  // namespace remoteflash
