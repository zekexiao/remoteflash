#pragma once

// Internal contract of the client session's network thread. The public
// surface (StreamClient, the stats/queues the platform layer uses) is
// stream_client.h; this header is what the net_session, net_transport,
// net_app, net_input and net_relay translation units share.
//
// The split mirrors the host's network thread:
//
//   net_session.cpp   session lifecycle, path switching and selection, run()
//   net_transport.cpp candidate table, UDP receive, handshake, control channel
//   net_app.cpp       reliable application messages: files, clipboard, media feedback
//   net_input.cpp     ordered InputOp stream and the realtime pointer slot
//   net_relay.cpp     master lookup, pairing, hole punching, TCP plane
//
// Transport, keys and record counters live in remoteflash::PathLink, the same
// base the host's HostPath uses.

#include <array>
#include <cstdint>
#include <cstdlib>
#include <deque>
#include <fstream>
#include <functional>
#include <limits>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <unordered_map>
#include <unordered_set>
#include <utility>
#include <vector>

#include "remoteflash/clock.h"
#include "remoteflash/clipboard_transfer.h"
#include "remoteflash/handshake.h"
#include "remoteflash/known_hosts.h"
#include "remoteflash/media_info_order.h"
#include "remoteflash/nat_probe.h"
#include "remoteflash/net_path.h"
#include "remoteflash/os.h"
#include "remoteflash/path_quality.h"
#include "remoteflash/protocol.h"
#include "remoteflash/relay_protocol.h"
#include "remoteflash/session_state.h"
#include "remoteflash/uv_tcp.h"
#include "client_diag.h"
#include "stream_client.h"
#include "remoteflash/session_grant.h"

namespace remoteflash {

namespace detail {
// Per-device pin file, or empty when no state directory is configured.
std::string knownHostsPath(const std::string& stateDir);
}  // namespace detail

// The client session state machine.
//
// All session state is single-threaded on the UDP socket's libuv loop
// (receive callback, housekeeping timer and posted tasks); run() owns the
// socket lifetime from the parked net thread, and becomes the session thread
// itself when the UDP socket never came up.
//
// Path model: transport candidates race. UDP (relay-paired, optionally
// upgraded to punched-direct) starts first; 600 ms without any bidirectional
// proof fires one TCP lookup alongside it. Proof = an authenticated Pong
// answering OUR Ping. The first proved candidate owns the single SessionOpen; the host's
// reply activates exactly one session and retires the rest. A full-load UDP
// probe (no first frame within the window) can then hand the live session
// over to a fresh TCP candidate: Bye on the old path, SessionOpen on the new.
// A live path that stops answering is never re-handshaken in place: the host
// has already timed it out, and after a NAT/interface change the address
// itself is gone. The epoch ends and rendezvous restarts for a fresh token,
// PeerInfo and punch.
class StreamClient::NetSession {
public:
    NetSession(StreamClient& client, const Endpoint& hostEp, const Endpoint& master, std::string masterHost)
        : client(client), hostEp(hostEp), masterUdp(master), masterTcp(master), masterHost(std::move(masterHost)) {}

    void run();

private:
    using Xport = PathKind;

    // One transport candidate. Transport, secure channel and record counters
    // are the shared PathLink; the rest is client-side measurement, handshake
    // and switch bookkeeping.
    struct Candidate : PathLink {
        bool tcpBound = false;  // Bind has been queued on the TCP stream
        HandshakeKeyPair kp;
        HandshakeAssembly replyAsm;
        CryptoKey grantHandshake{};
        std::optional<std::array<uint8_t, 32>> verifiedHostKey;
        std::optional<std::array<uint8_t, 32>> lookupHostKey;
        bool proofed = false;  // authenticated Pong answered our Ping
        bool active = false;
        bool quiet = false;  // session moved away: no app traffic, keep probing
        bool drop = false;
        bool relay = false;  // UDP through the forwarder
        bool direct = false; // UDP to the punched host endpoint
        uint64_t lastHelloUs = 0, lastPingUs = 0, lastBindUs = 0;
        uint64_t lastPongUs = 0;  // last authenticated Pong (bidirectional proof)
        uint64_t pingTs = 0;
        uint32_t pingSeq = 0;
        PathQuality quality;
        uint64_t betterSinceUs = 0;    // challenger has held its lead since
        uint64_t cooldownUntilUs = 0;  // no switch onto this path before then
        bool validSinceKeys = false;
        RemoteAuthz host;  // the host's caps/allow/revision as we know them
        MediaInfoOrder mediaInfoOrder;  // orders MediaInfo by reliable message id per epoch
        ClipPngRx clipPngRx;
        ClipPngTx clipPngTx;
        std::optional<AllowUpdateMsg> stagedAllow;  // updates before activation
        std::optional<MediaInfoMsg> stagedMedia;
        // Reliable business messages that arrived before activation or while
        // waiting for a newer authorization revision. Replayed in arrival order
        // once the snapshot they were written against is installed.
        std::deque<std::vector<uint8_t>> stagedApps;
        // Bind always targets the relay forwarder; c.udp then points there too
        // for a relay candidate, or at the punched endpoint for a direct one.
        std::optional<Endpoint> bindEp;
    };

    // Everything relay discovery produces: the pairing token, where the
    // forwarder is, and the host identity key the master vouched for.
    struct LookupAnswer {
        Endpoint forwarder{};
        const uint8_t* token = nullptr;     // kTokenSize bytes inside the reply
        const uint8_t* mac = nullptr;       // null unless the master has a secret
        std::array<uint8_t, 32> hostKey{};
    };

    StreamClient& client;
    Endpoint hostEp;     // IP-mode direct UDP target
    Endpoint masterUdp;  // rendezvous over UDP (also the NAT probe peer)
    Endpoint masterTcp;
    std::string masterHost;  // The proxy resolves this name when tunneling.

    // Test hook: REMOTEFLASH_DROP_PERCENT=5 drops 5% of video packets.
    const int dropPercent = [] {
        const char* v = std::getenv("REMOTEFLASH_DROP_PERCENT");
        return v ? std::atoi(v) : 0;
    }();
    const bool tcpOnly = client.relayTcpOnly_ || std::getenv("REMOTEFLASH_TCP_ONLY") != nullptr;
    unsigned dropState = 1;

    // ------------------------------------------------------------------
    // Shared receive-side state
    // ------------------------------------------------------------------
    Reassembler reassembler;
    std::vector<CompleteFrame> complete;
    std::optional<uint16_t> videoSession;
    uint64_t nextVideoSeq = 0;
    uint8_t plain[kMaxDatagram + 64];
    int64_t bestRttUs = std::numeric_limits<int64_t>::max();
    uint64_t feedbackWindowStartUs = nowUs();
    uint64_t feedbackReceived = 0, feedbackLost = 0, feedbackLossBase = 0;
    unsigned pongSamples = 0;

    // Bounded client-native network diagnostics state (net_app.cpp). Events
    // use the existing native "client" logger and are emitted on state/strategy
    // changes or as throttled summaries during an abnormal burst.
    uint64_t diagKeyRequests = 0;
    uint64_t diagLastSummaryUs = 0;
    uint64_t diagLastNacks = 0;
    uint64_t diagLastBacklogDrops = 0;
    uint64_t diagLastKeyRequests = 0;
    int diagLastQualityBand = -1;
    int diagLastLossBand = 0;
    int diagLastBacklogBand = 0;
    int diagLastLatencyBand = 0;
    bool diagHasSample = false;
    bool diagWasAbnormal = false;
    bool diagPending = false;
    unsigned diagSuppressed = 0;
    bool diagHasConfig = false;
    uint32_t diagLastConfigBitrateMbps = 0;
    int diagLastConfigFps = 0;
    uint8_t diagLastConfigCodec = kMediaCodecAuto;
    uint8_t diagLastConfigChroma = kMediaChromaAuto;

    // ------------------------------------------------------------------
    // Candidates
    // ------------------------------------------------------------------
    std::vector<std::shared_ptr<Candidate>> cands;
    // Credential used for every handshake of this epoch: the user's password
    // until the host issues a short-lived reconnect credential, then that token.
    std::string credential;
    uint64_t nextCandId = 1;
    Candidate* pending = nullptr;  // carries our SessionOpen, awaiting reply
    Candidate* active = nullptr;   // the activated session

    // Path switch: the client asks the host to release the live session on the
    // target path, then re-opens on that path. The old path stays alive as a
    // standby during the handover and afterwards.
    enum class SwitchPhase : uint8_t { None, WaitAck, WaitOpen };
    SwitchPhase switchPhase = SwitchPhase::None;
    Candidate* switchTarget = nullptr;
    uint64_t switchStartedUs = 0;
    uint64_t lastOpenSentUs = 0;
    uint64_t openFirstSentUs = 0;  // first SessionOpen of this epoch (fast retry window)
    uint64_t lastSwitchUs = 0;
    bool udpMediaStalled = false;  // full-load probe verdict for the live UDP path
    uint64_t nextTcpStandbyUs = 0;
    // The client picks a nonce once; it is the session's identity across
    // re-activations, so a standby path can prove it belongs to this client.
    uint64_t sessionNonce = 0;
    SessionGrantBytes managedGrant{};
    bool managed() const { return client.deployment_ == Deployment::Enterprise; }
    uint8_t protocolVersion() const { return managed() ? kManagedProtocolVersion : kProtocolVersion; }
    size_t managedOpen(Candidate& c, std::span<uint8_t> out, const SessionGrantBytes& grant);
    void pumpManagedLease();
    uint64_t netChangeSeen = 0;
    uint64_t netSuspectUntilUs = 0;  // short loss windows right after a change
    // A live session dropped: the next attempt goes back through rendezvous
    // even if standbys are still alive, so stage reporting never claims a
    // handshake is in progress when the client is really re-discovering.
    bool reconnecting = false;
    // Acceptance hook: force one measured path switch after activation so the
    // SwitchPath/SessionOpen handover can be exercised on loopback. The value
    // is a delay in milliseconds (default 3000).
    const uint64_t forceSwitchAfterUs = [] {
        const char* v = std::getenv("REMOTEFLASH_FORCE_SWITCH");
        if (!v)
            return uint64_t{0};
        const long ms = std::atol(v);
        return static_cast<uint64_t>(ms > 0 ? ms : 3000) * 1000;
    }();
    bool forcedSwitchDone = false;
    // Acceptance hook: repeat path switches on a schedule. Each step is
    // "delayMs:kind" (kind = direct, relay, tcp or auto); delays are measured
    // from the previous activation.
    struct ForcedSwitchStep {
        uint64_t delayUs = 0;
        std::string kind;
    };
    const std::vector<ForcedSwitchStep> forcedSwitchSequence = [] {
        std::vector<ForcedSwitchStep> steps;
        const char* value = std::getenv("REMOTEFLASH_SWITCH_SEQUENCE");
        if (!value)
            return steps;
        std::string text(value);
        size_t pos = 0;
        while (pos < text.size()) {
            const size_t comma = text.find(',', pos);
            const std::string item = text.substr(pos, comma == std::string::npos ? std::string::npos : comma - pos);
            const size_t colon = item.find(':');
            if (colon != std::string::npos && colon != 0 && colon + 1 < item.size()) {
                const long ms = std::atol(item.substr(0, colon).c_str());
                steps.push_back({static_cast<uint64_t>(ms > 0 ? ms : 1000) * 1000, item.substr(colon + 1)});
            }
            if (comma == std::string::npos)
                break;
            pos = comma + 1;
        }
        return steps;
    }();
    size_t forcedSwitchIndex = 0;
    // Acceptance hook: drop the first SwitchAck to exercise its retry timer.
    const bool dropFirstSwitchAck = std::getenv("REMOTEFLASH_DROP_SWITCH_ACK") != nullptr;
    bool droppedSwitchAck = false;
    // Acceptance hook: end the session gracefully once after activation, so a
    // new rendezvous/SessionOpen exercises the resume path during an upload.
    const uint64_t forceReconnectAfterUs = [] {
        const char* v = std::getenv("REMOTEFLASH_FORCE_RECONNECT");
        if (!v)
            return uint64_t{0};
        const long ms = std::atol(v);
        return static_cast<uint64_t>(ms > 0 ? ms : 3000) * 1000;
    }();
    bool forcedReconnectDone = false;

    uint64_t firstLookupUs = 0;
    uint64_t udpLookupSentUs = 0;    // 0: first lookup goes out immediately
    uint64_t udpPairedAtUs = 0;
    bool udpLookupMiss = false;
    bool tcpLookupMiss = false;
    bool udpNoForwarder = false;
    bool tcpNoForwarder = false;
    bool tcpRaceTriggered = false;
    uint64_t tcpLookupNextUs = 0;
    bool udpPathDead = false;
    bool tcpPlaneEnabled = false;  // set after UDP open attempt: id mode + relay

    // Identity pinning (TOFU). Device-id mode gets the key from the master and
    // uses the pin only to catch a change; direct IP mode has no master, so the
    // first contact prompts for the fingerprint and the pin authenticates every
    // later connection.
    const std::string knownHosts = detail::knownHostsPath(client.stateDir_);
    std::optional<std::array<uint8_t, 32>> pinnedHostKey = loadHostKeyPin(knownHosts, client.pinKey_);
    std::optional<std::array<uint8_t, 32>> expectedHostKey = pinnedHostKey;
    std::optional<std::array<uint8_t, 32>> udpLookupHostKey;
    // Direct first contact: the candidate whose key is waiting for the user,
    // and the key itself (a prompt is per target, not per candidate).
    Candidate* hostKeyPending = nullptr;
    std::array<uint8_t, 32> hostKeyCandidate{};
    uint64_t lastVersionErrorUs = 0;

    NatProbe natProbe;
    bool natTypeLogged = false;

    // ------------------------------------------------------------------
    // Local authorization / sequencing state
    // ------------------------------------------------------------------
#ifdef RF_OS_ANDROID
    const uint32_t myCaps = clientPlatformCaps(true, false);
#elif defined(RF_OS_WINDOWS)
    const uint32_t myCaps = clientPlatformCaps(false, true);
#else
    const uint32_t myCaps = clientPlatformCaps(false, false);
#endif
    static_assert((clientPlatformCaps(true, false) & kCapClipPng) != 0, "Android clipboard PNG capability required");
    bool clipboardOn = true;
    uint64_t clipSeenGeneration = 0;
    bool watchModeApplied = false;
    bool fileOnlyApplied = false;
    bool watchModeNow() const;
    uint32_t modeMaskedAllow(uint32_t allow) const;
    uint64_t localAllowRev = 1;
    uint32_t localAllow = 0;
    ClipClock clipClock{ClipOrigin::Client};
    uint64_t appliedClock = 0;
    uint8_t appliedOrigin = 0;
    uint8_t appliedStatus = 0;
    bool appliedPending = false;  // handed to the UI; ClipResult not sent yet
    uint64_t nextInputSeq = 1;
    uint64_t nextPointerSeq = 1;
    uint64_t lastButtonOpSeq = 0;
    uint64_t configRev = 0;
    uint64_t cfgSeenGeneration = 0;
    uint64_t lastKeyReqSentUs = 0;
    uint64_t lastReliableSweepUs = 0;
    std::optional<std::vector<uint8_t>> openPending;    // SessionOpen awaiting the rtx window
    std::optional<std::vector<uint8_t>> allowPending;   // AllowUpdate awaiting the window
    std::optional<uint32_t> displayAllowTx;  // last AllowUpdate on a display-capable host
    std::vector<uint32_t> displayTx;         // display requests still awaiting transport acknowledgement
    std::optional<std::vector<uint8_t>> configPending;  // SessionConfig awaiting the window
    uint64_t configPendingGeneration = 0;               // generation encoded in configPending
    std::vector<uint8_t> sessionOpenRequest;            // exact request for this session epoch
    // ------------------------------------------------------------------
    // File transfers (uploads and downloads)
    // ------------------------------------------------------------------
    // Upload and download state survives a path switch and a session
    // reconnect. Chunks are tracked by index, never by ReliableTx message id
    // alone: the new path's message ids start over at 1, so an id from the
    // old path must never be mistaken for a fresh message.
    struct Transfer {
        uint32_t id = 0;
        bool download = false;
        std::string localPath;   // upload source / download destination
        std::string remotePath;  // upload target directory / host file
        std::string name;
        uint64_t size = 0;
        uint64_t done = 0;
        bool paused = false;
        bool started = false;    // the local file is open
        bool activeSlot = false; // holds one of the parallel slots
        bool finished = false;
        bool failed = false;
        bool cancelled = false;
        int fail = kFileFailNone;
        uint64_t lastProgressUs = 0;
        // Clipboard file transfers are internal: no UI row, and their source
        // or destination is driven by the clipboard bridge instead of the
        // file browser permissions.
        bool clipboardGet = false;     // download of a host clipboard file
        bool clipboardUpload = false;  // upload requested by a host paste
        uint64_t clipClock = 0;
        uint32_t clipIndex = 0;
        std::shared_ptr<ClipFileBridge> clipBridge;
        UploadVerifyState verify;
        std::array<uint8_t, kFileHashSize> hash{};
        uint64_t clipExpectedSize = 0;

        // --- upload ---
        std::ifstream in;
        uint32_t chunkCount = 0;
        std::vector<uint8_t> metaMsg;  // kept for re-sends after a path/session change
        bool metaQueued = false;       // queued on the current path
        bool metaAccepted = false;     // accepted in the current session
        uint64_t resumeDeadlineUs = 0;
        bool resumeReceived = false;
        std::vector<uint64_t> hostHave;  // host resume bitmap
        std::deque<uint32_t> retryChunks;
        std::unordered_map<uint32_t, uint32_t> chunkQueued;  // msg id -> chunk index (this path)
        std::unordered_set<uint32_t> chunkAcked;             // reassembled, no FileResult yet
        std::vector<uint64_t> written;                       // FileResult/remote bitmap confirmed
        uint32_t writtenCount = 0;
        std::vector<uint32_t> chunkOrder;  // chunks still to send this session
        size_t chunkPos = 0;

        // --- download ---
        std::fstream out;
        std::string partPath;     // the download writes here and moves it into place when complete
        bool localOpen = false;
        bool getSent = false;      // FileGet is on the wire
        bool metaReceived = false; // FileGetMeta arrived
        uint64_t fileSize = 0;
        uint32_t receivedCount = 0;
        uint32_t contiguous = 0;   // chunks [0, contiguous) are on disk
        std::vector<uint64_t> received;

        static size_t words(uint32_t chunks) { return (static_cast<size_t>(chunks) + 63) / 64; }
        static uint64_t bit(uint32_t idx) { return 1ull << (idx % 64); }
        bool isWritten(uint32_t idx) const { return idx / 64 < written.size() && (written[idx / 64] & bit(idx)) != 0; }
        size_t chunkLen(uint32_t idx) const {
            return idx + 1 == chunkCount ? static_cast<size_t>(size - static_cast<uint64_t>(idx) * kFileChunkSize)
                                         : kFileChunkSize;
        }
        bool markWritten(uint32_t idx) {
            if (idx >= chunkCount || isWritten(idx))
                return false;
            written[idx / 64] |= bit(idx);
            ++writtenCount;
            done += chunkLen(idx);
            chunkAcked.erase(idx);
            return true;
        }
        void buildOrderFromHostHave() {
            written.assign(words(chunkCount), 0);
            writtenCount = 0;
            done = 0;
            chunkOrder.clear();
            chunkPos = 0;
            retryChunks.clear();
            chunkQueued.clear();
            chunkAcked.clear();
            for (uint32_t i = 0; i < chunkCount; ++i) {
                if (i / 64 < hostHave.size() && (hostHave[i / 64] & bit(i)))
                    markWritten(i);
                else
                    chunkOrder.push_back(i);
            }
            resumeReceived = true;
        }
        void startWithoutResume() {
            hostHave.assign(words(chunkCount), 0);
            buildOrderFromHostHave();
        }
        void onChunkAcked(uint32_t messageId, uint64_t now) {
            const auto it = chunkQueued.find(messageId);
            if (it == chunkQueued.end())
                return;
            const uint32_t idx = it->second;
            chunkQueued.erase(it);
            if (!isWritten(idx)) {
                chunkAcked.insert(idx);
                lastProgressUs = now;
            }
        }
        void onPathSwitch(uint64_t now) {
            if (!download) {
                // Everything sent on the old path but not confirmed written is
                // re-queued on the new one. Duplicates are harmless: the host
                // answers an already-written chunk with Accepted.
                for (const auto& [msgId, idx] : chunkQueued) {
                    (void)msgId;
                    if (!isWritten(idx))
                        retryChunks.push_back(idx);
                }
                for (const uint32_t idx : chunkAcked) {
                    if (!isWritten(idx))
                        retryChunks.push_back(idx);
                }
                chunkQueued.clear();
                chunkAcked.clear();
                if (!metaAccepted) {
                    metaQueued = false;
                    metaMsg.clear();  // rebuilt with the new epoch's authorization revisions
                }
            } else {
                getSent = false;  // the new path needs its own FileGet
            }
            lastProgressUs = now;
        }
        void onSessionLost(uint64_t now) {
            if (!download) {
                verify.resetResult();
                // The host may have kept the partial file, but only its resume
                // bitmap is authoritative after a reconnect.
                metaQueued = false;
                metaAccepted = false;
                resumeReceived = false;
                resumeDeadlineUs = 0;
                hostHave.clear();
                retryChunks.clear();
                chunkQueued.clear();
                chunkAcked.clear();
                written.clear();
                writtenCount = 0;
                done = 0;
                chunkOrder.clear();
                chunkPos = 0;
                metaMsg.clear();  // rebuilt with the new session's authorization revisions
            } else {
                // The written prefix stays on disk; only the request is lost.
                getSent = false;
                metaReceived = false;
            }
            lastProgressUs = now;
        }
        void onSessionActive(uint64_t now) {
            lastProgressUs = now;
            if (download)
                getSent = false;  // ask for the file again on the new session
        }
        bool uploadFinished() const {
            if (!metaAccepted)
                return false;
            if (chunkCount == 0)
                return true;
            return resumeReceived && chunkPos == chunkOrder.size() && retryChunks.empty() && chunkQueued.empty() &&
                   chunkAcked.empty() && writtenCount == chunkCount;
        }
        // The state the shared table shows. The finished flags win over the
        // slot: a done transfer keeps its row until the UI clears it.
        int rowState() const {
            if (cancelled)
                return StreamClient::kTransferCancelled;
            if (failed)
                return StreamClient::kTransferFailed;
            if (finished)
                return StreamClient::kTransferDone;
            if (paused)
                return StreamClient::kTransferPaused;
            if (activeSlot)
                return StreamClient::kTransferActive;
            return StreamClient::kTransferQueued;
        }
        bool applyResume(const FileResumeMsg& resume, uint64_t now);
    };
    std::vector<std::unique_ptr<Transfer>> transfers_;
    // Latest clipboard file list this client published to the host, served on
    // host ClipFilePull only while the clock and local files still match.
    uint64_t publishedClipFilesClock = 0;
    std::vector<ClipFileDesc> publishedClipFiles;
    std::vector<std::string> publishedClipPaths;
    bool publishedClipFilesValid = false;
    size_t transferCursor_ = 0;  // round-robin position over the active transfers
    std::vector<uint8_t> chunkBuf_;  // reusable read buffer for one chunk
    // The directory listing in flight: one request, its pages accumulate here.
    struct DirAccum {
        uint32_t requestId = 0;
        uint8_t status = 0;
        std::string path;
        std::vector<StreamClient::RemoteEntry> entries;
        bool sent = false;
        uint64_t startedUs = 0;
    };
    std::optional<DirAccum> dirRequest_;
    // Host-side file operations waiting for their answer.
    std::unordered_map<uint32_t, uint64_t> pendingOps_;
    // Download acknowledgements waiting for a free slot in the reliable
    // window: the host repeats a chunk until it is acknowledged.
    struct FileAckPending {
        uint32_t transferId = 0;
        uint32_t chunkIndex = 0;
        uint8_t status = 0;
    };
    std::deque<FileAckPending> pendingAcks_;
    struct PathProbe {
        bool running = false;
        int fullFailRounds = 0;
        uint64_t id = 0;  // 0 = round not started yet
        uint64_t sentAtUs = 0;
        uint64_t waitUs = 0;
        bool sawSent = false;
        bool sawData = false;
    } pathProbe;
    uint64_t probeCooldownUs = 0;
    bool firstFrameSeen = false;
    uint64_t activatedAtUs = 0;
    // Consecutive handshakes that completed the key exchange but never carried
    // one authenticated record: the host is rejecting this credential.
    int unauthenticatedHandshakes = 0;
    // ------------------------------------------------------------------
    // Marshalling: TCP callbacks hop onto the single session thread.
    // ------------------------------------------------------------------
    std::mutex taskMutex;
    std::deque<std::function<void()>> fallbackTasks;
    bool udpAlive = false;
    // ------------------------------------------------------------------
    // TCP plane: transient master lookup jobs + forwarder candidates
    // ------------------------------------------------------------------
    struct MasterJob {
        std::shared_ptr<TcpConn> conn;
        uint64_t startedUs = 0;
    };
    std::vector<std::shared_ptr<MasterJob>> masterJobs;

    // --- Session lifecycle and scheduling (net_session.cpp) ----------------
    uint32_t computeAllow();
    void updateEffective();
    void runOnLoop(std::function<void()> fn);
    void deactivateSession(const char* why);
    void activateSession(Candidate& c);
    void resetSessionEpoch();
    void noteUnauthenticatedHandshake();
    void openOnPending();
    // First-contact direct handshake: publish the fingerprint, then wait for
    // the platform's answer before any SessionOpen goes out.
    void requestHostKeyConfirmation(Candidate& c, const std::array<uint8_t, 32>& key);
    void pollHostKeyDecision(uint64_t now);
    void clearHostKeyPending(const char* why);
    void beginSwitch(Candidate& target, const char* why);
    void cancelSwitch(const char* why);
    Candidate* bestStandby(uint64_t now);
    void publishPathStats();
    void publishConnectStage();
    void requestTcpFailover(const char* why);
    void pumpSwitchTimers(uint64_t now);
    void pumpPendingOpen(uint64_t now);
    void housekeeping();

    // --- Candidate table, receive path, handshake (net_transport.cpp) ------
    auto makeCandidate(Xport xp) -> std::shared_ptr<Candidate>;
    void resetCandidateKeys(Candidate& c);
    void closeCandidateTcp(Candidate& c);
    void killCandidate(Candidate& c);
    void reportVersionMismatch(Candidate& c, uint8_t hostVersion);
    void purgeCandidates();
    bool tcpCandidateLive();
    bool anyUdpProofed();
    void sendHello(Candidate& c, const Hello& h);
    bool sendRecord(Candidate& c, std::span<const uint8_t> payload);
    template <typename Msg>
    bool sendMessage(Candidate& c, const Msg& msg);
    void handleNetworkChange(uint64_t now);
    void pumpCandidates(uint64_t now);
    void pumpReliable(Candidate& c, uint64_t now);
    void handleUdp(const Endpoint& from, const uint8_t* buf, size_t n);
    void handleSessionRecord(Candidate& c, const uint8_t* buf, size_t n);
    void handleVideoRecord(Candidate& c, const uint8_t* buf, size_t n);
    void dispatchControlRecord(Candidate& c, const uint8_t* buf, size_t n);

    // --- Reliable application messages (net_app.cpp) -----------------------
    void dispatchReliable(Candidate& c, std::vector<uint8_t>& msg, uint32_t messageId = 0);
    bool stageApp(Candidate& c, std::vector<uint8_t>& msg);
    void replayStaged(Candidate& c);
    void pumpActiveSession(uint64_t now);
    void resetNetworkDiagnostics(uint64_t now);
    void logNetworkDiagnostics(uint64_t now, const Feedback& feedback);
    // File transfers, directory listings and host-side file operations.
    void pumpTransfers(uint64_t now);
    void collectTransferCommands(uint64_t now);
    void collectNewTransfers(uint64_t now);
    void promoteTransfers(Candidate& c, uint64_t now, uint32_t perms);
    void pumpUpload(Candidate& c, Transfer& t, uint64_t now);
    void pumpDownload(Candidate& c, Transfer& t, uint64_t now);
    void finishUploadIfDone(Transfer& t);
    bool openUploadFile(Transfer& t);
    bool openDownloadFile(Transfer& t);
    void finishTransfer(Transfer& t);
    void failTransfer(Transfer& t, const char* why, int fail);
    void cancelTransferNow(Transfer& t);
    void sweepFinishedTransfers();
    void publishTransferState(Transfer& t);
    void publishUploadProgress();
    Transfer* findTransfer(uint32_t id);
    void sendFileCtl(Candidate& c, uint32_t id, FileCtlAction action);
    void queueFileAck(uint32_t transferId, uint32_t chunkIndex, uint8_t status);
    void flushFileAcks();
    void onReliableAck(uint32_t messageId, uint64_t now);
    void pumpDirList(Candidate& c, uint64_t now);
    void pumpFileOps(Candidate& c, uint64_t now);
    void publishDirListing(uint8_t status);
    void publishFileOpResult(uint32_t requestId, FileOpStatus status);
    void handleDirListResult(std::vector<uint8_t>& msg);
    void handleFileGetMeta(std::vector<uint8_t>& msg);
    void handleFileData(std::vector<uint8_t>& msg);
    void handleFileOpResult(std::vector<uint8_t>& msg);
    void handleClipFilePull(Candidate& c, std::vector<uint8_t>& msg);
    void handleFileVerifyResult(std::vector<uint8_t>& msg);
    void pumpClipboardFileGets(Candidate& c, uint64_t now);
    bool markDownloadChunk(Transfer& t, uint32_t idx, size_t len);

    // --- Ordered input and the pointer slot (net_input.cpp) ----------------
    void pumpInput(Candidate& c);
    void pumpPointerMove(Candidate& c);

    // --- Relay discovery, pairing, punching, TCP plane (net_relay.cpp) -----
    bool decodeLookup(const uint8_t* buf, size_t n, LookupAnswer& out, bool& lookupMiss, bool& noForwarder);
    bool handleRelayDatagram(const Endpoint& from, const uint8_t* buf, size_t n);
    void handleUdpLookupReply(const LookupAnswer& answer);
    Candidate* latestUdpCandidate(bool Candidate::* role);
    void handleMasterTcpRecord(const uint8_t* rec, size_t n);
    std::optional<TcpProxy> resolveRelayProxy(const std::string& destination);
    void startTcpCandidate(const LookupAnswer& answer);
    bool forwardTofu() const { return client.deployment_ == Deployment::Forward; }
    void startTcpLookup();
    void pumpNatProbe(uint64_t now);
    void pumpRendezvous(uint64_t now);
};

template <typename Msg>
bool StreamClient::NetSession::sendMessage(Candidate& c, const Msg& msg) {
    return !c.drop && sendControlMessage(c, client.sock_, msg, c.ch.encrypted, !udpPathDead);
}

}  // namespace remoteflash
