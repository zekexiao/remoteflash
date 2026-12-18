#pragma once

#include <algorithm>
#include <array>
#include <atomic>
#include <bit>
#include <cstdint>
#include <functional>
#include <memory>
#include <mutex>
#include <optional>
#include <span>
#include <string>
#include <vector>

#include "remoteflash/clock.h"
#include "remoteflash/crypto.h"
#include "remoteflash/handshake.h"
#include "remoteflash/os.h"
#include "remoteflash/resource_policy.h"
#include "remoteflash/packetizer.h"
#include "remoteflash/protocol.h"
#include "remoteflash/session_state.h"
#include "remoteflash/uv_socket.h"
#include "remoteflash/uv_tcp.h"
#include "media/media.h"

struct ClipboardState;
class Passwords;

using namespace remoteflash;

// Where encrypted video datagrams go for the active session. UDP sessions
// send through the host socket; a TCP session sends framed records over its
// forwarder connection. The network thread publishes it atomically with the
// session state; the capture loop only copies it while holding state.m.
struct VideoSink {
    Endpoint udp{};
    std::shared_ptr<TcpConn> tcp;
    bool valid() const { return udp.ip != 0 || tcp != nullptr; }
};

inline bool sendVideoDatagram(const VideoSink& sink, UvSocket& sock, std::span<const uint8_t> datagram) {
    if (sink.tcp)
        return sink.tcp->sendRecord(datagram) == TcpConn::SendResult::Accepted;
    if (sink.udp.ip) {
        sock.sendVideo(sink.udp, datagram);
        return true;
    }
    return false;
}

using SharedEncodedFrame = std::shared_ptr<const std::vector<uint8_t>>;

// Shared by the sender and network loop. Reservation never sleeps. A denied
// retransmission is retried by a subsequent NACK, so no unbounded queue forms.
struct VideoBudget {
    std::mutex m;
    uint64_t next = 0, rate = UINT64_MAX;
    bool reserve(size_t bytes, uint64_t now) {
        std::lock_guard lk(m);
        if (!rate || now < next)
            return false;
        if (rate != UINT64_MAX)
            next = now + (bytes * 8'000'000ull + rate - 1) / rate;
        return true;
    }
};

// The last few encoded frames, kept so NACKed fragments can be retransmitted.
struct SendStore {
    std::atomic<uint64_t> retransmits{0};
    std::atomic<uint64_t> nacksUnknownFrame{0};
    static constexpr size_t kHistory = 64;
    struct Frame {
        FrameInfo info;
        uint32_t frameSize = 0;
        uint16_t fragCount = 0;
        SharedEncodedFrame data;
    };

    // Per-session, owned by the network loop. Reuse the frame store's
    // physical slots, since dropped frames can leave gaps in the ids.
    struct NackEntry {
        uint32_t frameId = 0;
        std::vector<uint64_t> lastUs;

        bool allow(uint16_t index, uint64_t now) {
            auto& last = lastUs[index];
            if (last != 0 && now - last < 5'000)
                return false;
            last = now;
            return true;
        }
    };
    using NackHistory = std::array<NackEntry, kHistory>;

    std::mutex m;
    std::array<Frame, kHistory> frames;
    size_t next = 0;

    SharedEncodedFrame push(const FrameInfo& info, std::span<const uint8_t> data) {
        auto owned = std::make_shared<std::vector<uint8_t>>(data.begin(), data.end());
        pushOwned(info, owned);
        return owned;
    }

    // Stores an already-owned payload without copying it again.
    void pushOwned(const FrameInfo& info, const SharedEncodedFrame& data) {
        std::lock_guard lk(m);
        auto& f = frames[next];
        next = (next + 1) % kHistory;
        f.info = info;
        f.frameSize = data ? static_cast<uint32_t>(data->size()) : 0;
        f.fragCount = data ? static_cast<uint16_t>((data->size() + kMaxVideoPayload - 1) / kMaxVideoPayload) : 0;
        f.data = data;
    }

    // Frames evicted from the send queue were never put on the wire (or were
    // abandoned as a stale chain), so they must not come back through NACK
    // retransmission.
    void discardFrame(uint32_t frameId) {
        std::lock_guard lk(m);
        for (auto& f : frames) {
            if (f.data && f.info.frameId == frameId) {
                f = {};
                return;
            }
        }
    }

    void discardFrames(std::span<const uint32_t> frameIds) {
        if (frameIds.empty())
            return;
        std::lock_guard lk(m);
        for (auto& f : frames) {
            if (!f.data)
                continue;
            if (std::find(frameIds.begin(), frameIds.end(), f.info.frameId) != frameIds.end())
                f = {};
        }
    }

    // Retransmits every missing fragment once for one client. `nackedAtUs` is
    // per-session so two clients losing the same fragment do not suppress each
    // other's retransmit. Returns how many were sent.
    int retransmit(uint32_t frameId, uint16_t fragCount, std::span<const uint8_t> bitmap, const VideoSink& sink,
                   UvSocket& sock, uint16_t session, std::atomic<uint64_t>& seq, const CryptoKey& key,
                   NackHistory& nackedAtUs, std::shared_ptr<VideoBudget> budget = {}) {
        Frame f;
        size_t index = 0;
        {
            // Pin just the requested frame. Encryption and socket writes must
            // never hold up the capture thread publishing the next frame.
            std::lock_guard lk(m);
            for (size_t age = 1; age <= kHistory; ++age) {
                index = (next + kHistory - age) % kHistory;
                if (frames[index].data && frames[index].info.frameId == frameId) {
                    f = frames[index];
                    break;
                }
            }
        }
        if (!f.data) {
            ++nacksUnknownFrame;
            return 0;
        }
        if (fragCount != f.fragCount || bitmap.size() != (size_t{fragCount} + 7) / 8 ||
            bitmap.size() > kMaxNackBitmapBytes)
            return 0;

        auto& entry = nackedAtUs[index];
        if (entry.frameId != frameId || entry.lastUs.size() != fragCount) {
            entry.frameId = frameId;
            entry.lastUs.assign(fragCount, 0);
        }

        int sent = 0;
        uint8_t buf[kMaxDatagram];
        const uint64_t now = nowUs();
        for (size_t byte = 0; byte < bitmap.size(); ++byte) {
            for (unsigned bits = bitmap[byte]; bits; bits &= bits - 1) {
                const auto i = static_cast<uint16_t>(byte * 8 + std::countr_zero(bits));
                if (i >= fragCount)
                    break;
                if (budget && !budget->reserve(kMaxDatagram, now))
                    continue;
                if (!entry.allow(i, now))
                    continue;
                const size_t n = buildFragment(buf, f.info, f.frameSize, i, f.fragCount, session, seq++, *f.data);
                uint8_t encrypted[kMaxDatagram];
                const size_t encryptedLen = n ? encryptDatagram(encrypted, {buf, n}, key) : 0;
                if (encryptedLen) {
                    sendVideoDatagram(sink, sock, {encrypted, encryptedLen});
                    ++sent;
                }
            }
        }
        retransmits += static_cast<uint64_t>(sent);
        return sent;
    }
};

// One active client's video fan-out destination and media metadata.
struct VideoTarget {
    std::shared_ptr<VideoBudget> budget = std::make_shared<VideoBudget>();
    ResourcePolicy::Path ceiling;
    uint32_t policyFlags = UINT32_MAX;
    uint64_t sessionId = 0;
    bool encrypted = false;
    VideoSink sink;
    CryptoKey txKey{};
    std::shared_ptr<std::atomic<uint64_t>> videoSeq;
    uint64_t lastHelloUs = 0;
    std::optional<uint32_t> lastFrameId;
    Feedback feedback{};
    uint64_t feedbackSeq = 0;
    ClientMediaNeed media{};
    uint8_t clientNatType = 0;
};

struct ClientState {
    std::atomic<uint64_t> policyGeneration{0};
    std::atomic<uint64_t> mediaAppliedGeneration{0};
    std::atomic<uint64_t> mediaFailedGeneration{0};
    std::atomic<uint64_t> captureRecoveryUntilUs{0};
    // Producer writes only the generation it actually encoded. Stale completions
    // cannot acknowledge a newer set of targets.
    std::optional<bool> mediaResult(bool active, bool timedOut) const {
        if (!active)
            return true;
        const auto current = policyGeneration.load();
        if (mediaFailedGeneration.load() == current)
            return false;
        if (mediaAppliedGeneration.load() == current)
            return true;
        if (timedOut)
            return false;
        return std::nullopt;
    }
    void captureLost(uint64_t now) {
        if (!captureRecoveryUntilUs.load())
            captureRecoveryUntilUs.store(now + 10'000'000);
    }
    void encodedKey(uint64_t generation) {
        if (generation != policyGeneration.load())
            return;
        captureRecoveryUntilUs.store(0);
        mediaFailedGeneration.store(0);
        mediaAppliedGeneration.store(generation);
    }
    std::optional<bool> mediaResultAt(bool active, bool timedOut, uint64_t now) const {
        const auto until = captureRecoveryUntilUs.load();
        if (until && now < until)
            return std::nullopt;
        if (until)
            return false;
        return mediaResult(active, timedOut);
    }
    std::mutex m;
#ifdef RF_OS_WINDOWS
    // Single slot protected by m. The network loop reserves the global source
    // until the capture thread has restored it and discarded its frame history.
    struct DisplaySwitch {
        uint64_t owner = 0;
        bool revoked = false;
        bool active = false;
        bool switched = false;
        bool recovering = false;
        bool ready = true;
        std::optional<VirtualDisplayRequestMsg> request;
        std::optional<VirtualDisplayResultMsg> result;
        remoteflash::media::DisplayBounds bounds{};
        uint64_t retryUs = 0;
    } display;
#endif
    // Single monitor-switch slot, same reservation pattern as DisplaySwitch
    // but platform independent. Bumped for every display/monitor transition so
    // frames from the previous picture are discarded by sender and capture.
    struct MonitorSwitch {
        uint64_t owner = 0;
        bool revoked = false;
        int targetIndex = -1;
        std::string targetName;  // Linux expected XRandR monitor name
        std::string targetId;    // Windows expected monitor device ID (UTF-8)
        std::optional<MonitorSwitchRequestMsg> request;
        std::optional<MonitorSwitchResultMsg> result;
        remoteflash::media::DisplayBounds bounds{};
    } monitor;
    struct CurrentMonitor {
        int index = 0;
        std::string name;
#ifdef RF_OS_WINDOWS
        std::wstring monitorId;
#endif
        bool known = false;
    } currentMonitor;
    std::atomic<uint64_t> displayGeneration{0};
    std::optional<remoteflash::media::DisplayBounds> updatedBounds;
    std::vector<VideoTarget> targets;
    bool keyRequested = false;
    HostInfoMsg hostInfo;
    uint64_t hostInfoRev = 0;
};

constexpr uint64_t kClientTimeoutUs = 3'000'000;

// Long-term ed25519 identity: signs the handshake KeyReply and is registered
// at the master with the device id. Invalid only if key generation failed.
// The type and its signing helpers are shared with the client's verifier.
using HostIdentity = IdentityKey;

void networkThread(UvSocket& sock, uint16_t hostPort, ClientState& state, SendStore& store, uint16_t session,
                   remoteflash::media::DisplayBounds monRect, Passwords& passwords, std::optional<Endpoint> relayEp,
                   std::string deviceId, bool forceRelay, ClipboardState& clip, const HostIdentity& identity,
                   std::string relayKey = {}, std::vector<uint8_t> accountCert = {}, MediaInfoMsg mediaInfo = {},
                   std::optional<GrantBinding> managed = {});
