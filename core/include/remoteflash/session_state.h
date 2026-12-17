#pragma once

#include <algorithm>
#include <cstdint>
#include <deque>
#include <span>
#include <vector>

#include "remoteflash/protocol.h"

// v3 session negotiation state, shared verbatim by both endpoints and the
// unit tests: authorization snapshots (caps/allow/revision), the ordered
// InputOp pipeline with its auth gating, the host's single-activation slot,
// and the clipboard logical clock. All of it is pure logic - no sockets, no
// UI - so "what does this peer allow right now" has exactly one answer
// everywhere.
namespace remoteflash {

// ---------------------------------------------------------------------------
// Authorization snapshots
// ---------------------------------------------------------------------------

struct AuthzSnapshot {
    uint32_t caps = 0;
    uint32_t allow = 0;
    uint64_t revision = 0;  // 0 = not installed yet; the initial snapshot is 1
};

// A SessionOpen or AllowUpdate claiming allow bits outside the declared caps
// (or outside the defined bit set) is invalid and must not be installed.
inline bool allowWithinCaps(uint32_t caps, uint32_t allow) {
    return (allow & ~caps) == 0 && (allow & ~kCapsDefined) == 0;
}

// The gate every permission-checked operation uses. Bit 5 (versioned paste)
// only survives while bit 3 (client -> host clipboard) holds; direction is
// always interpreted per endpoint role by the caller picking the bits.
inline uint32_t effectiveAllow(const AuthzSnapshot& local, const AuthzSnapshot& remote) {
    uint32_t m = local.caps & remote.caps & local.allow & remote.allow;
    if (!(m & kCapClipToHost))
        m &= ~kCapPasteVersioned;
    return m;
}

enum class NegotiationVerdict : uint8_t {
    Installed,     // fresh state, apply it
    Duplicate,     // same content retransmission: idempotent ignore
    Stale,         // older revision: ignore
    ProtocolError, // same revision different content, or allow outside caps
};

// One peer's view: the remote side's declared caps, its current allow and
// revision. Caps are fixed per session; allow moves via AllowUpdate.
class RemoteAuthz {
public:
    // SessionOpen (request or reply) from the peer.
    NegotiationVerdict installInitial(uint32_t caps, uint32_t allow) {
        if (!allowWithinCaps(caps, allow))
            return NegotiationVerdict::ProtocolError;
        if (snap_.revision != 0) {
            if (snap_.caps == caps && snap_.allow == allow)
                return NegotiationVerdict::Duplicate;
            return NegotiationVerdict::ProtocolError;
        }
        snap_ = {caps, allow, 1};
        return NegotiationVerdict::Installed;
    }

    // AllowUpdate from the peer. inputResetRequired is true whenever a
    // revision actually advances: §3 makes ANY allow-revision change reset
    // held input state, even when the bitmap is unchanged.
    NegotiationVerdict applyUpdate(uint64_t revision, uint32_t allow, bool& inputResetRequired) {
        inputResetRequired = false;
        if (snap_.revision == 0)
            return NegotiationVerdict::ProtocolError;  // updates precede the initial snapshot
        if (revision < snap_.revision)
            return NegotiationVerdict::Stale;
        if (revision == snap_.revision) {
            if (snap_.allow == allow)
                return NegotiationVerdict::Duplicate;
            return NegotiationVerdict::ProtocolError;
        }
        if (!allowWithinCaps(snap_.caps, allow))
            return NegotiationVerdict::ProtocolError;
        snap_.allow = allow;
        snap_.revision = revision;
        inputResetRequired = true;
        return NegotiationVerdict::Installed;
    }

    const AuthzSnapshot& snapshot() const { return snap_; }
    bool installed() const { return snap_.revision != 0; }
    uint64_t revision() const { return snap_.revision; }
    uint32_t caps() const { return snap_.caps; }
    uint32_t allow() const { return snap_.allow; }
    void reset() { snap_ = {}; }

private:
    AuthzSnapshot snap_;
};

// ---------------------------------------------------------------------------
// Host single-activation slot
// ---------------------------------------------------------------------------

// The host activates exactly one candidate per session: the first SessionOpen
// claiming the free slot wins; identical retries replay the stored reply; a
// different candidate cannot steal the slot while it is held.
enum class ActivationVerdict : uint8_t {
    Claimed,  // slot was free: build the reply, rotate the password if applicable
    Replay,   // same candidate, same request: re-send the stored reply only
    Ignored,  // slot held by another candidate
    Error,    // same candidate sending different SessionOpen content
};

class HostActivationSlot {
public:
    ActivationVerdict tryActivate(uint64_t candidateId, std::span<const uint8_t> request) {
        if (!free_ && candidateId == owner_) {
            if (request_.size() == request.size() && std::equal(request.begin(), request.end(), request_.begin()))
                return ActivationVerdict::Replay;
            return ActivationVerdict::Error;
        }
        if (!free_)
            return ActivationVerdict::Ignored;
        free_ = false;
        owner_ = candidateId;
        request_.assign(request.begin(), request.end());
        return ActivationVerdict::Claimed;
    }

    // Store the reply bytes to replay for identical retries.
    void setReply(std::span<const uint8_t> reply) { reply_.assign(reply.begin(), reply.end()); }
    const std::vector<uint8_t>& reply() const { return reply_; }
    bool active() const { return !free_; }
    uint64_t owner() const { return owner_; }
    void release() {
        free_ = true;
        owner_ = 0;
        request_.clear();
        reply_.clear();
    }

private:
    bool free_ = true;
    uint64_t owner_ = 0;
    std::vector<uint8_t> request_;
    std::vector<uint8_t> reply_;
};

// ---------------------------------------------------------------------------
// Ordered InputOp pipeline
// ---------------------------------------------------------------------------

// Host-side execution ordering for the InputOp stream (§4): ops execute in
// contiguous seq order; out-of-order or not-yet-evaluable ops are buffered
// under a hard budget - 64 entries, 256 KiB, 5 s - and exceeding either the
// entry budget or a 5 s hole/stall is fatal. Ops whose auth verdict is stale
// are consumed in order without executing, so seq never regresses and senders
// never need to retract.
class InputPipeline {
public:
    inline static constexpr size_t kMaxBuffered = 64;
    inline static constexpr size_t kMaxBufferedBytes = 256 * 1024;
    inline static constexpr uint64_t kMaxWaitUs = 5'000'000;

    // Verdict for the op whose seq equals nextSeq.
    enum class Verdict : uint8_t { Execute, ConsumeStale, Wait };

    // Feed one parsed op message (full reliable message bytes kept verbatim
    // for the executor). Returns false when the session must terminate and
    // injected input released; `executed` receives messages ready to run in
    // order. `gate` decides per-head-op: authorization re-check lives in the
    // caller (it knows the ledgers), ordering and budgets live here.
    template <typename Gate>
    bool push(uint64_t seq, std::vector<uint8_t> msg, uint64_t nowUs, Gate&& gate,
              std::vector<std::vector<uint8_t>>& executed) {
        if (seq < nextSeq_)
            return true;  // duplicate of an already consumed seq
        for (const auto& e : pending_)
            if (e.seq == seq)
                return true;  // buffered duplicate
        pending_.push_back({seq, std::move(msg)});
        std::sort(pending_.begin(), pending_.end(), [](const Entry& a, const Entry& b) { return a.seq < b.seq; });
        size_t bytes = 0;
        for (const auto& e : pending_)
            bytes += e.msg.size();
        if (pending_.size() > kMaxBuffered || bytes > kMaxBufferedBytes)
            return fail();
        drain(gate, executed, nowUs);
        if (!withinDeadline(nowUs))
            return fail();
        return true;
    }

    // Time pass from the network loop: re-tries a Wait-stalled head and
    // enforces the 5 s rules for holes and stalls. fatal becomes true when
    // the session must terminate.
    template <typename Gate>
    void tick(uint64_t nowUs, Gate&& gate, std::vector<std::vector<uint8_t>>& executed, bool& fatal) {
        drain(gate, executed, nowUs);
        fatal = !withinDeadline(nowUs);
        if (fatal)
            fail();
    }

    uint64_t nextSeq() const { return nextSeq_; }
    size_t buffered() const { return pending_.size(); }

    // New activation: sequences restart from 1.
    void reset() {
        nextSeq_ = 1;
        pending_.clear();
        gapStartUs_ = 0;
        stallStartUs_ = 0;
    }

private:
    struct Entry {
        uint64_t seq;
        std::vector<uint8_t> msg;
    };

    template <typename Gate>
    void drain(Gate&& gate, std::vector<std::vector<uint8_t>>& executed, uint64_t nowUs) {
        while (!pending_.empty() && pending_.front().seq == nextSeq_) {
            const auto v = gate(pending_.front().seq, pending_.front().msg);
            if (v == Verdict::Wait) {
                if (stallStartUs_ == 0)
                    stallStartUs_ = nowUs;
                return;
            }
            stallStartUs_ = 0;
            if (v == Verdict::Execute)
                executed.push_back(std::move(pending_.front().msg));
            pending_.pop_front();
            ++nextSeq_;
        }
    }

    bool withinDeadline(uint64_t nowUs) {
        if (pending_.empty()) {
            gapStartUs_ = 0;
            stallStartUs_ = 0;
            return true;
        }
        const bool hasGap = pending_.front().seq != nextSeq_;
        if (hasGap) {
            if (gapStartUs_ == 0)
                gapStartUs_ = nowUs;
            return nowUs - gapStartUs_ < kMaxWaitUs;
        }
        gapStartUs_ = 0;
        if (stallStartUs_ != 0)
            return nowUs - stallStartUs_ < kMaxWaitUs;
        return true;
    }

    bool fail() {
        reset();
        return false;
    }

    uint64_t nextSeq_ = 1;
    std::deque<Entry> pending_;
    uint64_t gapStartUs_ = 0;
    uint64_t stallStartUs_ = 0;
};

// ---------------------------------------------------------------------------
// Clipboard logical clock
// ---------------------------------------------------------------------------

// Per-session Lamport clock for ClipUpdate versioning (§5). Comparison is on
// (clock, origin) with origin client=0, host=1, so concurrent publishes
// converge to the same total order on both ends.
struct ClipOrigin {
    static constexpr uint8_t Client = 0;
    static constexpr uint8_t Host = 1;
};

class ClipClock {
public:
    explicit ClipClock(uint8_t selfOrigin) : self_(selfOrigin) {}

    // A valid remote update moves the clock to the max of both sides.
    void observeRemote(uint64_t remoteClock) {
        if (remoteClock > clock_)
            clock_ = remoteClock;
    }

    // Publishing local content: strictly higher than anything seen.
    uint64_t publish() { return ++clock_; }

    uint64_t current() const { return clock_; }
    uint8_t selfOrigin() const { return self_; }
    uint8_t peerOrigin() const { return self_ == ClipOrigin::Client ? ClipOrigin::Host : ClipOrigin::Client; }

    // (clock, origin) total order: higher clock wins, equal clock favors the
    // host (origin 1).
    static bool newer(uint64_t aClock, uint8_t aOrigin, uint64_t bClock, uint8_t bOrigin) {
        return aClock > bClock || (aClock == bClock && aOrigin > bOrigin);
    }

    void reset() { clock_ = 0; }

private:
    uint8_t self_;
    uint64_t clock_ = 0;
};

// ---------------------------------------------------------------------------
// Multi-client media constraint aggregation
// ---------------------------------------------------------------------------

// One connected client's codec capabilities (Hello) and media ceilings
// (SessionConfig). Zero numeric caps mean "no client ceiling"; codecCaps 0
// means "unknown / unrestricted".
struct ClientMediaNeed {
    uint8_t codecCaps = 0;
    uint32_t capBitrateMbps = 0;
    int capFps = 0;
    uint8_t codecPref = kMediaCodecAuto;
    uint8_t chromaPref = kMediaChromaAuto;
    bool codecCapsConflict = false;  // set by aggregateMediaNeeds when clients have disjoint codec bits
};

// Combines media constraints across all active clients sharing one host encode
// pipeline:
// - codecCaps: intersection of non-zero client capability masks (0 if none);
//   when two clients advertise disjoint codec bits, keeps the earlier mask
//   instead of collapsing to 0 ("unrestricted") and sets codecCapsConflict.
// - capBitrateMbps / capFps: smallest non-zero ceiling (0 if none)
// - codecPref: H.264 wins over HEVC when clients disagree, so every client can
//   decode; auto when no client specifies a preference
// - chromaPref: YUV 4:2:0 wins over 4:4:4/gray when explicitly requested; gray
//   is honored when no client explicitly requires color; 4:4:4 only when
//   requested and no client restricts to 4:2:0/gray (codecCaps intersection
//   still gates whether 4:4:4 is usable)
inline ClientMediaNeed aggregateMediaNeeds(std::span<const ClientMediaNeed> needs) {
    ClientMediaNeed out;
    if (needs.empty())
        return out;
    if (needs.size() == 1)
        return needs[0];

    constexpr uint8_t kCodecBits = kCodecCapH264 | kCodecCapHevc | kCodecCapAv1 | kCodecCapVp9;
    constexpr uint8_t kPerCodec444Bits = kCodecCapH264Chroma444 | kCodecCapHevcChroma444;
    bool hasCaps = false;
    uint8_t capsIntersect = 0xff;
    bool everyoneH264_444 = true;
    bool everyoneHevc_444 = true;
    // AV1/VP9 need an explicit bit from every client: a legacy caps==0 client
    // (or one that omitted the bit) cannot decode them, so it clears the bit
    // instead of being treated as unrestricted.
    bool allExplicitAv1 = true;
    bool allExplicitVp9 = true;
    bool wantH264 = false;
    bool wantHevc = false;
    bool wantAv1 = false;
    bool wantVp9 = false;
    bool wantYuv420 = false;
    bool wantGray = false;
    bool wantYuv444 = false;

    for (const auto& c : needs) {
        if (c.codecCaps != 0) {
            if (!hasCaps) {
                capsIntersect = c.codecCaps;
                hasCaps = true;
            } else {
                const uint8_t next = static_cast<uint8_t>(capsIntersect & c.codecCaps);
                if ((next & kCodecBits) == 0 && (capsIntersect & kCodecBits) != 0 && (c.codecCaps & kCodecBits) != 0)
                    out.codecCapsConflict = true;
                else
                    capsIntersect = next;
            }
            if ((c.codecCaps & kCodecCapAv1) == 0)
                allExplicitAv1 = false;
            if ((c.codecCaps & kCodecCapVp9) == 0)
                allExplicitVp9 = false;
            // Intersect the effective 4:4:4 support per codec so a raw
            // bitwise AND cannot lose a codec's claim to an unrelated bit.
            everyoneH264_444 = everyoneH264_444 && codecCapsSupport444(c.codecCaps, Codec::H264);
            everyoneHevc_444 = everyoneHevc_444 && codecCapsSupport444(c.codecCaps, Codec::Hevc);
        } else {
            allExplicitAv1 = allExplicitVp9 = false;
        }
        if (c.capBitrateMbps > 0 && (out.capBitrateMbps == 0 || c.capBitrateMbps < out.capBitrateMbps))
            out.capBitrateMbps = c.capBitrateMbps;
        if (c.capFps > 0 && (out.capFps == 0 || c.capFps < out.capFps))
            out.capFps = c.capFps;

        if (c.codecPref == static_cast<uint8_t>(Codec::H264))
            wantH264 = true;
        else if (c.codecPref == static_cast<uint8_t>(Codec::Hevc))
            wantHevc = true;
        else if (c.codecPref == static_cast<uint8_t>(Codec::Av1))
            wantAv1 = true;
        else if (c.codecPref == static_cast<uint8_t>(Codec::Vp9))
            wantVp9 = true;

        if (c.chromaPref == kMediaChromaYuv420)
            wantYuv420 = true;
        else if (c.chromaPref == kMediaChromaGray)
            wantGray = true;
        else if (c.chromaPref == kMediaChromaYuv444)
            wantYuv444 = true;
    }

    if (hasCaps) {
        uint8_t caps = static_cast<uint8_t>(capsIntersect & ~kPerCodec444Bits & ~kCodecCapNewCodecs);
        if (allExplicitAv1)
            caps |= kCodecCapAv1;
        if (allExplicitVp9)
            caps |= kCodecCapVp9;
        if (everyoneH264_444)
            caps |= kCodecCapH264Chroma444;
        if (everyoneHevc_444)
            caps |= kCodecCapHevcChroma444;
        // If no codec is common now (for example an AV1-only client shares a
        // host with an undeclared legacy client), keep the earlier non-zero
        // mask and flag the conflict instead of collapsing to 0, which means
        // "unrestricted" in the resolver.
        if ((caps & kCodecBits) == 0 && (capsIntersect & kCodecBits) != 0) {
            out.codecCapsConflict = true;
            caps = static_cast<uint8_t>((caps & ~(kCodecCapNewCodecs)) | (capsIntersect & kCodecBits));
        }
        out.codecCaps = caps;
    }
    if (wantH264)
        out.codecPref = static_cast<uint8_t>(Codec::H264);
    else if (wantHevc)
        out.codecPref = static_cast<uint8_t>(Codec::Hevc);
    else if (wantAv1)
        out.codecPref = static_cast<uint8_t>(Codec::Av1);
    else if (wantVp9)
        out.codecPref = static_cast<uint8_t>(Codec::Vp9);

    if (wantYuv420)
        out.chromaPref = kMediaChromaYuv420;
    else if (wantGray && !wantYuv444)
        out.chromaPref = kMediaChromaGray;
    else if (wantYuv444 && !wantGray)
        out.chromaPref = kMediaChromaYuv444;
    else if (wantGray && wantYuv444)
        out.chromaPref = kMediaChromaYuv420;
    return out;
}

}  // namespace remoteflash
