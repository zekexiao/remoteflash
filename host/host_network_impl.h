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
#include <vector>

#include "file_browser.h"
#include "ended_grants.h"
#include "file_receiver.h"
#include "host_network.h"
#include "host_path.h"
#include "host_relay.h"
#include "passwords.h"
#include "system_status.h"
#include "remoteflash/host_status_delivery.h"
#include "remoteflash/auth_limiter.h"
#include "remoteflash/clipboard_transfer.h"
#include "remoteflash/packetizer.h"
#include "remoteflash/protocol.h"
#include "remoteflash/relay_auth.h"
#include "remoteflash/session_state.h"
#include "remoteflash/uv_socket.h"

struct ClipboardState;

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
constexpr uint32_t kHostAllow = remoteflash::kCapsDefined;
#ifdef _WIN32
constexpr uint32_t kHostCaps = kHostAllow | remoteflash::kCapClipPng | remoteflash::kCapVirtualDisplay;
#else
constexpr uint32_t kHostCaps = kHostAllow | remoteflash::kCapClipPng;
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
    uint64_t lastConfigRev = 0;
#ifdef _WIN32
    std::deque<VirtualDisplayResultMsg> displayReplies;
#endif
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
    ClipPngRx clipPngRx;
    ClipPngTx clipPngTx;

    bool cursorSent = false;
    uint64_t sentHostInfoRev = 0;
    remoteflash::HostStatusDelivery hostStatusDelivery;
    SendStore::NackHistory nackedAtUs;
};

// Bridges the file browser to the reliable channel of one session's path.
// The browser only asks for bytes to be queued, so it never sees the
// transport internals.
class SessionFileTransport final : public FileBrowserTransport {
public:
    SessionFileTransport(HostSession& s, const ResourcePolicy& policy, FileBudget& usage)
        : session(s), policy(policy), usage(usage) {}
    bool allowDownload(uint64_t size) override {
        return size <= policy.limits[ResourcePolicy::FileBytes] && usage.permits(policy, session.batchBytes, size);
    }
    bool readyForData(size_t bytes) override {
        return !session.grant ||
               (usage.ready(session.route, false, nowUs()) && usage.permits(policy, session.batchBytes, bytes));
    }
    bool queueMessage(std::span<const uint8_t> msg) override {
        if (session.activePath->ch.rtx.inFlight() >= 8)
            return false;
        if (session.grant && msg.front() == static_cast<uint8_t>(ReliableApp::FileData)) {
            const auto bytes = msg.size() - 1 - kFileDataHeaderSize;
            session.activityUs = nowUs();
            if (!usage.charge(policy, session.route, false, bytes, session.activityUs, policy.serial))
                return false;
            session.batchBytes += bytes;
        }
        return session.activePath->ch.rtx.queue(msg).has_value();
    }
    size_t inFlight() const override { return session.activePath->ch.rtx.inFlight(); }

private:
    HostSession& session;
    const ResourcePolicy& policy;
    FileBudget& usage;
};

// The host network state machine. Everything here runs on the UvSocket loop
// thread (receive callback, housekeeping timer and posted tasks), except
// run(), which owns the socket lifetime from the network thread.
class HostNetwork final : private RelayHost {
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
    void publishIncomingSessions(uint64_t now);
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
#ifdef _WIN32
    bool canSwitchDisplay(const HostSession& s) const;
    void requestDisplay(HostSession& s, VirtualDisplayRequestMsg request);
    void revokeDisplay(uint64_t sid);
    void pumpDisplay();
#endif
    void queueHostInfo(HostSession& s, HostPath& p);
    void handleAllowUpdate(HostPath& p, std::vector<uint8_t>& msg);
    void dispatchApp(HostPath& p, std::vector<uint8_t>& msg);
    void flushPendingApps(HostSession& s);
    bool stashFuture(HostSession& s, const std::vector<uint8_t>& msg, uint64_t now);
    void handleFileMessage(HostSession& s, std::vector<uint8_t>& msg, bool meta);
    void queueFileResume(HostSession& s, uint32_t fileId);
    void handleDirListMessage(HostSession& s, std::vector<uint8_t>& msg);
    void handleFileGetMessage(HostSession& s, std::vector<uint8_t>& msg);
    void handleFileAckMessage(HostSession& s, std::vector<uint8_t>& msg);
    void handleFileCtlMessage(HostSession& s, std::vector<uint8_t>& msg);
    void handleFileOpMessage(HostSession& s, std::vector<uint8_t>& msg);
    void handleClipUpdate(HostSession& s, std::vector<uint8_t>& msg);
    void queueClipResult(HostSession& s, uint64_t clock, ClipStatus status);
    void publishClipToSession(HostSession& s, uint8_t mode, const std::string& utf8);
    void pumpClipboard();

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
    Passwords& passwords;
    ClipboardState& clip;
    const HostIdentity& identity;
    const std::optional<GrantBinding> managed;
    std::map<std::array<uint8_t, 16>, uint64_t> grantReplay;

    // Transport candidates (active paths plus handshaking/standby paths).
    std::vector<std::shared_ptr<HostPath>> paths;
    uint64_t nextPathId = 1;

    // Concurrent active client sessions.
    std::vector<std::unique_ptr<HostSession>> sessions;
    uint64_t nextSessionId = nowUs() | 1;
    std::deque<uint64_t> locallyDisconnected;
    const uint64_t wallClockOffsetSec = relay::authNowSec() - nowUs() / 1'000'000;
    uint64_t lastIncomingPollUs = 0;
    std::string incomingSnapshot;
    uint64_t tempKeyGen = 0;  // incremented each time the temp password rotates
    // Maps each rotated temp password generation to the SessionOpen nonce that
    // consumed it, so only that client's standby paths may reclaim/switch.
    std::unordered_map<uint64_t, uint64_t> tempGenOwnerNonce;
    const MediaInfoMsg mediaInfo;  // advertised to every activated session

    // Incoming file uploads keyed by (sessionNonce, fileId), retained across
    // brief disconnects for resume without collisions between clients.
    IncomingFileMap files;

    // Directory listings and downloads of the file browser, one state per
    // session.
    FileBrowser browser;

    // Cursor shape/position mirror, throttled by housekeeping.
    uint64_t lastCursorPollUs = 0, lastCursorSendUs = 0;
    SystemStatusSampler systemStatus;
    uint64_t lastStatusPollUs = 0;
    uint64_t statusRevision = 0;
    remoteflash::HostStatusMsg statusSample;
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
