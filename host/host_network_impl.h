#pragma once

// Internal contract of the host network thread. The public surface (state
// shared with the capture loop, the networkThread entry point) is
// host_network.h; this header is what the host_network, host_transport,
// host_app, host_input and host_relay translation units share.
//
// Splitting the state machine by message layer over one header keeps the
// coupling honest: every module touches the same loop-thread state, but each
// one only implements its own layer:
//
//   host_network.cpp  session lifecycle, sending, scheduling, shutdown
//   host_transport.cpp candidate table, UDP receive, handshake, control channel
//   host_app.cpp      reliable application messages: SessionOpen, files, clipboard
//   host_input.cpp    ordered input pipeline and pointer staging
//   host_relay.cpp    RelayLink, the RelayHost implementation, relay-facing glue

#include <atomic>
#include <cstdint>
#include <deque>
#include <map>
#include <memory>
#include <optional>
#include <span>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <vector>

#include "file_browser.h"
#include "ended_grants.h"
#include "file_receiver.h"
#include "host_network.h"
#include "host_path.h"
#include "host_relay.h"
#include "incoming_permissions.h"
#include "passwords.h"
#include "system_status.h"
#include "remoteflash/host_status_delivery.h"
#include "remoteflash/os.h"
#include "remoteflash/auth_limiter.h"
#include "remoteflash/clipboard_file_bridge.h"
#include "remoteflash/clipboard_transfer.h"
#include "remoteflash/packetizer.h"
#include "remoteflash/upload_verify.h"
#include "remoteflash/protocol.h"
#include "remoteflash/relay_auth.h"
#include "remoteflash/session_state.h"
#include "remoteflash/uv_socket.h"

struct ClipboardState;
struct LocalClip;

// A reliable application message that arrived before the authorization
// snapshot it was written against. Kept in order until the AllowUpdate that
// makes it executable shows up.
struct PendingApp {
    uint64_t receivedUs = 0;
    std::vector<uint8_t> msg;
};

constexpr size_t kPendingAppMax = 64;
constexpr size_t kPendingAppBytesMax = 256 * 1024;
constexpr uint64_t kPendingAppAgeUs = 5'000'000;

// Maximum number of concurrent active client sessions on one host.
constexpr size_t kMaxSessions = 8;

// A plaintext Hello carries no proof of its source, so replacing an
// authenticated client principal on a path needs both silence and a throttle.
// The interval gives a real client a full window to finish the handshake that
// just reset the path; without it, a spoofed Hello every two seconds could
// keep resetting the keys and starve the legitimate re-handshake forever.
constexpr uint64_t kPrincipalSwapSilenceUs = 2'000'000;
constexpr uint64_t kPrincipalSwapIntervalUs = 10'000'000;

// Every v3 host adapter supports all defined capabilities; local policy is
// carried by Allow, which starts fully enabled except that the controlling
// client's local switch still has to be on for its own bits.
std::filesystem::path clipboardStageDir();
constexpr uint32_t kHostAllow = remoteflash::kCapsDefined;
#ifdef RF_OS_WINDOWS
constexpr uint32_t kHostCaps = kHostAllow | remoteflash::kCapClipPng | remoteflash::kCapVirtualDisplay |
                               remoteflash::kCapMonitorSwitch | remoteflash::kCapClipFiles | remoteflash::kCapClipHtml;
#else
constexpr uint32_t kHostCaps = kHostAllow | remoteflash::kCapClipPng | remoteflash::kCapMonitorSwitch;
#endif

// Per-client session state. Multiple clients may be active concurrently; each
// owns its own authorization ledger, input sequence space, clipboard clock,
// video sequence counter, and NACK throttle while sharing the host's capture /
// encode pipeline and OS desktop.
struct HostSession {
    uint64_t id = 0;
    uint64_t nonce = 0;  // client-chosen, from the accepted SessionOpen
    std::optional<SessionGrant> grant;
    uint64_t leaseDeadlineUs = 0;
    uint64_t openedUs = nowUs(), activityUs = openedUs;
    unsigned route = 0;
    bool notifyPolicy = false;
    uint64_t batchBytes = 0;
    struct PendingUpload {
        uint32_t id;
        std::vector<uint8_t> message, ack;
    };
    std::deque<PendingUpload> uploads;
    HostPath* activePath = nullptr;

    // Session authorization mirrored from SessionOpen/AllowUpdate, plus the
    // activation slot that handles retries on this session's claiming path.
    HostActivationSlot slot;
    RemoteAuthz clientAuthz;
    uint32_t hostAllow = kHostAllow;
    uint64_t hostAllowRev = 1;
    // Host-local switches for this session only (service::kPermission* bits).
    // They restrict hostAllow and the virtual display capability, and survive
    // a path switch without affecting any other or new session.
    uint32_t localPermissions = host::kLocalPermissionsDefault;
    uint64_t localPermissionsRev = 0;  // advances for every accepted local switch command
    uint64_t lastConfigRev = 0;
#ifdef RF_OS_WINDOWS
    std::deque<VirtualDisplayResultMsg> displayReplies;
#endif
    std::deque<MonitorListResultMsg> monitorListReplies;
    std::deque<MonitorSwitchResultMsg> monitorSwitchReplies;
    ClientMediaNeed media;

    // Ordered input execution and the pointer move waiting behind it.
    InputPipeline inputPipe;
    uint64_t lastConsumedSeq = 0;
    uint64_t lastPointerSeq = 0;
    std::optional<PointerMoveMsg> pendingMove;

    // Application messages deferred until their authorization revision arrives.
    std::deque<PendingApp> pendingApps;

    // Outgoing clipboard versioning (clock, origin, last reported status).
    ClipClock clipClock{ClipOrigin::Host};
    uint64_t currentClipClock = 0;
    uint8_t currentClipOrigin = 0;
    uint8_t currentClipStatus = 0;
    bool currentClipPending = false;  // accepted, waiting for the OS clipboard worker
    std::shared_ptr<std::atomic<bool>> clipAuthToken = std::make_shared<std::atomic<bool>>(true);
    ClipPngRx clipPngRx;
    ClipPngTx clipPngTx;
    // Clipboard files copied on the host and published to this session. The
    // client pastes them through ClipFileGet; paths stay host-private.
    uint64_t clipFileClock = 0;
    std::vector<remoteflash::ClipFileDesc> clipFileDescriptors;
    std::vector<std::string> clipFilePaths;
    // Bridge for a client-sourced file clipboard applied on the host; reset
    // when a newer clipboard version replaces it or the session ends.
    std::shared_ptr<remoteflash::ClipFileBridge> clipFileBridge;

    bool cursorSent = false;
    uint64_t sentHostInfoRev = 0;
    remoteflash::HostStatusDelivery hostStatusDelivery;
    SendStore::NackHistory nackedAtUs;
    // Short-lived credential handed to this session for reconnects after the
    // temporary password rotates. Empty when the client cannot accept one.
    std::string reconnectToken;
    uint64_t nextReconnectRefreshUs = 0;
    // FileVerifyResult messages that could not enter the reliable window yet;
    // retried by housekeeping and coalesced per file id.
    remoteflash::VerifyResultQueue pendingVerifyResults;
};

class HostNetwork;

// Bridges the file browser to the reliable channel of one session's path.
// The browser only asks for bytes to be queued, so it never sees the
// transport internals.
class SessionFileTransport final : public FileBrowserTransport {
public:
    SessionFileTransport(HostSession& s, const ResourcePolicy& policy, FileBudget& usage, HostNetwork& network);
    bool allowDownload(uint64_t size) override;
    bool readyForData(size_t bytes) override;
    bool queueMessage(std::span<const uint8_t> msg) override;
    size_t inFlight() const override;

private:
    HostSession& session;
    const ResourcePolicy& policy;
    FileBudget& usage;
    HostNetwork& network;
};

// The host network state machine. Everything here runs on the UvSocket loop
// thread (receive callback, housekeeping timer and posted tasks), except
// run(), which owns the socket lifetime from the network thread.
// The complete normalized metadata a managed transfer was admitted for.
// Uploads bind the total file size, chunk count, sanitized name and canonical
// target directory (empty means the default receive directory); downloads also
// bind the canonical path and start chunk.
struct FileMetaContract {
    uint8_t direction = 0;
    uint64_t fileSize = 0;
    uint32_t chunkCount = 0;
    uint32_t startChunk = 0;
    std::string name;
    std::string target;
    bool operator==(const FileMetaContract&) const = default;
};

class HostNetwork final : private RelayHost {
    friend class SessionFileTransport;

public:
    HostNetwork(UvSocket& sock, uint16_t hostPort, ClientState& state, SendStore& store, uint16_t session,
                remoteflash::media::DisplayBounds monRect, Passwords& passwords, std::optional<Endpoint> relayEp,
                std::string deviceId, bool forceRelay, ClipboardState& clip, const HostIdentity& identity,
                std::string relayKey, std::vector<uint8_t> accountCert, MediaInfoMsg mediaInfo,
                std::optional<GrantBinding> managed);

    // Binds the session socket and runs until g_shared.run goes false.
    void run();

private:
    // --- Shared helpers (host_network.cpp) ---------------------------------
    uint32_t effective(const HostSession& s) const;
    uint32_t baseHostAllow(const HostSession& s) const;
    bool localDisplayRestricted(const HostSession& s) const;
    MediaInfoMsg sessionMediaInfo(const HostSession& s) const;
    void revokeUnauthorizedResources(HostSession& s);
    void applyLocalPermission(HostSession& s, uint32_t group, bool enabled);
    HostSession* sessionForPath(const HostPath& p);
    HostSession* sessionById(uint64_t id);
    HostSession* sessionForNonce(uint64_t nonce);
    EndedGrants ended;
    uint64_t lastGrantStatusUs = 0;
    void revokeGrant(std::span<const uint8_t> record) override;
    void finishGrant(const SessionGrant& grant);
    ResourcePolicy policy;
    FileBudget fileBudget;
    uint64_t failedSerial = 0, mediaDeadline = 0;
    std::optional<bool> applyPolicy(std::span<const uint8_t> bytes) override;
    std::optional<bool> resourcePolicyResult(uint64_t serial, bool timeout) override;
    unsigned routeFor(const HostPath& p) const;
    bool configurePolicy(HostSession& s, const ResourcePolicy* previous = nullptr);
    bool policyAllows(const HostSession& s, uint64_t now) const;
    void publishPolicy(HostSession& s);
    void syncVideoTarget(const HostSession& s, bool requestKey = false);
    void removeVideoTarget(uint64_t sessionId);
    bool sendTo(HostPath& p, std::span<const uint8_t> payload, bool encrypt);
    template <typename Msg>
    bool sendMessage(HostPath& p, const Msg& msg, bool encrypt = true);
    // Sends a KeyReply as its HandshakePart slices (two when signed).
    void sendKeyReply(HostPath& p, const KeyReply& reply);

    // --- Session and path lifecycle (host_network.cpp) ---------------------
    void resetPathKeys(HostPath& p);
    void endSession(HostSession& s, const char* why, bool announce = true, bool keepFiles = false);
    void dropPath(HostPath& p, const char* why);
    void terminatePath(HostPath& p, const char* why, bool disconnectedByHost = false);
    void pumpLocalDisconnects();
    void pumpLocalPermissionRequests(uint64_t now);
    void publishIncomingSessions(uint64_t now, bool force = false);
    bool activatePath(HostSession& s, HostPath& p, const SessionOpenMsg& request);

    // --- Receive path: handshake and control channel (host_transport.cpp) --
    void updateHelloMeta(HostPath& p, const Hello& h);
    void processHello(HostPath& p, const Endpoint* from, const Hello& h);
    bool allowPrincipalSwap(HostPath& p, uint64_t now);
    void handleEncrypted(HostPath& p, const Endpoint* from, size_t plainLen);
    void handleSessionRecord(HostPath& p, const uint8_t* data, size_t n, const Endpoint* from);
    void handleUdp(const Endpoint& from, const uint8_t* data, size_t n);
    HostPath* pathForSource(const Endpoint& from);
    HostPath* rebindPath(const Endpoint& from, const uint8_t* data, size_t n);
    HostPath* createUdpPath(const Endpoint& from);
    void pumpReliable(HostPath& p, uint64_t now);
    void pollCursor();

    // --- Reliable application messages (host_app.cpp) ----------------------
    void handleSessionOpen(HostPath& p, std::vector<uint8_t>& msg);
    bool queueReconnectCredential(HostSession& s);
    void pumpReconnectCredentials(uint64_t now);
    bool canManageMonitors(const HostSession& s) const;
#ifdef RF_OS_WINDOWS
    bool canSwitchDisplay(const HostSession& s) const;
    void requestDisplay(HostSession& s, VirtualDisplayRequestMsg request);
    void revokeDisplay(uint64_t sid);
    void pumpDisplay();
#endif
    void handleMonitorList(HostSession& s, MonitorListRequestMsg request);
    void handleMonitorSwitch(HostSession& s, MonitorSwitchRequestMsg request);
    void revokeMonitor(uint64_t sid);
    void pumpMonitor();
    bool inputPaused() const { return displayPaused || monitorPaused; }
    void queueHostInfo(HostSession& s, HostPath& p);
    void handleAllowUpdate(HostPath& p, std::vector<uint8_t>& msg);
    void dispatchApp(HostPath& p, std::vector<uint8_t>& msg);
    void flushPendingApps(HostSession& s);
    bool stashFuture(HostSession& s, const std::vector<uint8_t>& msg, uint64_t now);
    bool stashFuture(HostSession& s, const AllowAuth& auth, const std::vector<uint8_t>& msg);
    void handleFileMessage(HostSession& s, std::vector<uint8_t>& msg, bool meta);
    void queueFileResume(HostSession& s, uint32_t fileId);
    void handleDirListMessage(HostSession& s, std::vector<uint8_t>& msg);
    void handleFileGetMessage(HostSession& s, std::vector<uint8_t>& msg);
    void handleFileAckMessage(HostSession& s, std::vector<uint8_t>& msg);
    void handleFileCtlMessage(HostSession& s, std::vector<uint8_t>& msg);
    void handleFileOpMessage(HostSession& s, std::vector<uint8_t>& msg);

    // Account-wide file batch lifecycle reporting to the master.
    struct FileBatchState {
        std::array<uint8_t, 16> id{};
        uint8_t direction = 0;
        int state = 0;
        uint64_t declared = 0;
        uint64_t bytes = 0;
        uint32_t chunkCount = 0;
        FileMetaContract contract;
        bool preAdmitted = false;
        std::unordered_set<uint32_t> seen;
        std::unordered_set<uint32_t> acked;
    };
    // Managed transfers wait for a signed master decision bound to the random
    // batch id, direction, declared size and host device before touching the
    // file system or emitting data. The admission also captures the complete
    // normalized metadata contract the decision was requested for.
    struct FileAdmission {
        std::array<uint8_t, 16> id{};
        uint8_t direction = 0;
        uint64_t declared = 0;
        uint32_t chunkCount = 0;
        uint64_t deadlineUs = 0;
        uint64_t nextRetryUs = 0;
        uint64_t sessionId = 0;
        UploadOwner owner{};
        uint32_t transferId = 0;
        FileMetaContract contract;
        std::vector<uint8_t> request;
    };
    std::map<std::array<uint8_t, 16>, FileAdmission> fileAdmissions;
    std::unordered_map<FileKey, FileBatchState, FileKeyHash> uploadBatches;
    std::unordered_map<std::string, FileBatchState> downloadBatches;
    static std::string downloadBatchKey(uint64_t sessionId, uint32_t transferId);
    void adoptFileBatch(FileBatchState& batch, const FileAdmission& admission);
    void reportFileBatch(FileBatchState& batch, int state, uint64_t bytes);
    void progressUploadBatch(const FileKey& key, size_t bytes, bool complete);
    void closeUploadBatch(const FileKey& key, int state);
    void closeUploadBatches(UploadOwner owner, int state);
    void onFileBufferQueued(uint64_t sessionId, std::span<const uint8_t> msg);
    void onDownloadAck(uint64_t sessionId, uint32_t transferId, uint32_t chunkIndex, uint8_t status);
    void closeDownloadBatch(uint64_t sessionId, uint32_t transferId, int state);
    void closeDownloadBatches(uint64_t sessionId, int state);
    void requestFileAdmission(HostSession& s, uint8_t direction, uint32_t transferId, UploadOwner owner,
                              uint64_t declared, uint32_t chunkCount, std::vector<uint8_t> request,
                              FileMetaContract contract);
    FileAdmission* findFileAdmission(uint8_t direction, uint64_t sessionId, UploadOwner owner, uint32_t transferId);
    bool cancelFileAdmission(uint8_t direction, uint64_t sessionId, UploadOwner owner, uint32_t transferId);
    void cancelFileAdmissions(uint64_t sessionId, uint8_t direction, std::optional<UploadOwner> owner = std::nullopt);
    void pumpFileAdmissions(uint64_t now);
    void fileBatchReply(std::span<const uint8_t> record) override;
    void commitFileAdmission(const FileAdmission& admission);
    void rejectFileAdmission(const FileAdmission& admission, uint8_t reason, bool timeout);
    void reportAdmissionClosed(const FileAdmission& admission, int state);
    void sendUploadFeedback(HostSession& s, uint32_t fileId, FileStatus status);
    void sendDownloadFeedback(HostSession& s, uint32_t transferId);
    void handleClipUpdate(HostSession& s, std::vector<uint8_t>& msg);
    void invalidateClipAuth(HostSession& s);
    void queueClipResult(HostSession& s, uint64_t clock, ClipStatus status);
    void publishClipToSession(HostSession& s, uint8_t mode, const std::string& utf8,
                              const std::vector<std::string>* paths = nullptr, const std::string& html = {});
    void pumpClipboard();
    void publishClipFiles(const LocalClip& item);
    void handleClipFileGet(HostSession& s, std::vector<uint8_t>& msg);
    void pumpClipboardFiles(uint64_t now);
    void pumpFileVerifications(uint64_t now);
    void pumpFileVerifyResults();
    void sendFileVerifyResult(HostSession& s, uint32_t fileId, FileVerifyStatus status);
    void completeClipPull(const FileKey& key, const IncomingFile& file);
    void failClipPull(const FileKey& key);
    void cleanupClipboardStaging();
    std::shared_ptr<remoteflash::ClipFileBridge> lastPumpedClipBridge;
    void revokeClipboardFilesForSession(uint64_t sessionId, bool revokeAuth);
    bool validClipFilePermission(const HostSession& s, uint8_t mode) const;
    std::string uploadStatePath;
    uint64_t nextUploadSaveUs = 0;
    bool uploadStateDirty = false;
    uint32_t nextClipPullId = 0x80000001u;

    struct ClipPull {
        uint64_t sessionId = 0;
        uint64_t clock = 0;
        uint32_t index = 0;
        std::shared_ptr<remoteflash::ClipFileBridge> bridge;
        std::string displayName;
        uint64_t fileSize = 0;
        uint64_t startedUs = 0;
    };
    std::unordered_map<FileKey, ClipPull, FileKeyHash> clipPulls;

    // --- Ordered input pipeline (host_input.cpp) ---------------------------
    void onInputAuthorizationChanged(HostSession& s);
    void applyPendingMove(HostSession& s);
    void executeOp(HostSession& s, const std::vector<uint8_t>& msg);
    InputPipeline::Verdict gate(const HostSession& s, uint64_t seq, const std::vector<uint8_t>& msg) const;
    void runInputPipeline(HostSession& s, uint64_t now);
    void handlePointerMove(HostPath& p, const PointerMoveMsg& move);
    void queuePasteResult(HostSession& s, uint64_t seq, PasteStatus status);
    PasteStatus doPaste(const HostSession& s, uint64_t clock);

    // --- RelayHost: what RelayLink may ask of the session (host_relay.cpp) -
    void forwarderPaired(const uint8_t* token, const uint8_t* mac, const Endpoint& forwarder, bool tcp) override;
    bool udpPathAlive(const Endpoint& forwarder) override;
    bool udpForwarderBusy(const Endpoint& forwarder) override;
    bool shuttingDown() const override;

    // --- Scheduling (host_network.cpp) -------------------------------------
    void housekeeping();

    UvSocket& sock;
    const uint16_t hostPort;
    ClientState& state;
    SendStore& store;
    const uint16_t session;
    remoteflash::media::DisplayBounds monRect;
    bool displayPaused = false;
    bool monitorPaused = false;
    Passwords& passwords;
    ClipboardState& clip;
    const HostIdentity& identity;
    const std::string hostDeviceId;
    const std::optional<GrantBinding> managed;
    std::map<std::array<uint8_t, 16>, uint64_t> grantReplay;

    // Transport candidates (active paths plus handshaking/standby paths).
    std::vector<std::shared_ptr<HostPath>> paths;
    uint64_t nextPathId = 1;

    // Concurrent active client sessions.
    std::vector<std::unique_ptr<HostSession>> sessions;
    uint64_t nextSessionId = nowUs() | 1;
    std::deque<uint64_t> locallyDisconnected;
    struct SavedLocalPermissions {
        uint32_t permissions = host::kLocalPermissionsDefault;
        uint64_t revision = 0;
        uint64_t savedUs = 0;
    };
    std::unordered_map<uint64_t, SavedLocalPermissions> savedLocalPermissions;
    const uint64_t wallClockOffsetSec = relay::authNowSec() - nowUs() / 1'000'000;
    uint64_t lastIncomingPollUs = 0;
    std::string incomingSnapshot;
    uint64_t tempKeyGen = 0;  // incremented each time the temp password rotates
    // Maps each rotated temp password generation to the SessionOpen nonce that
    // consumed it, so only that client's standby paths may reclaim/switch.
    std::unordered_map<uint64_t, uint64_t> tempGenOwnerNonce;
    const MediaInfoMsg mediaInfo;  // advertised to every activated session
    // Host-only capabilities for this process: kHostCaps plus runtime-gated
    // bits such as kCapSecureAttention when the service can relay a SAS.
    uint32_t hostCaps = kHostCaps;

    // Incoming file uploads keyed by (sessionNonce, fileId), retained across
    // brief disconnects for resume without collisions between clients.
    IncomingFileMap files;

    // Directory listings and downloads of the file browser, one state per
    // session.
    FileBrowser browser;

    // Cursor shape/position mirror, throttled by housekeeping.
    uint64_t lastCursorPollUs = 0, lastCursorSendUs = 0;
    SystemStatusSampler systemStatus;
    remoteflash::HostStatusPoller statusPoller;
    uint16_t lastCursorX = 0, lastCursorY = 0;
    uint8_t lastCursorVisible = 0xff, lastCursorShape = 0xff;

    // Master/forwarder connectivity.
    RelayLink relay;

    // Handshake throttling and periodic sweeps.
    AuthLimiter authLimiter;
    uint64_t lastVersionWarnUs = 0;
    uint64_t lastClipSweepUs = 0;
    std::atomic<bool> shutdownRequested{false};

    uint8_t plain[kMaxDatagram + 64];
};

template <typename Msg>
bool HostNetwork::sendMessage(HostPath& p, const Msg& msg, bool encrypt) {
    return sendControlMessage(p, sock, msg, encrypt);
}
