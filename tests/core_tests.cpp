#include <algorithm>
#include <cstdio>
#include <cstring>
#include <numeric>
#include <atomic>
#include <filesystem>
#include <fstream>
#include <thread>
#include <vector>

#include <uv.h>

#include "../session/decode_backlog.h"
#include "remoteflash/adaptive.h"
#include "remoteflash/auth_limiter.h"
#include "remoteflash/clock.h"
#include "remoteflash/clipboard_transfer.h"
#include "remoteflash/crypto.h"
#include "remoteflash/encoder_overload.h"
#include "remoteflash/handshake.h"
#include "remoteflash/hid_keyboard.h"
#include "remoteflash/known_hosts.h"
#include "remoteflash/mailbox.h"
#include "remoteflash/media_info_order.h"
#include "remoteflash/nat_probe.h"
#include "remoteflash/packetizer.h"
#include "remoteflash/path_quality.h"
#include "remoteflash/protocol.h"
#include "remoteflash/reassembler.h"
#include "remoteflash/record_framing.h"
#include "remoteflash/relay_protocol.h"
#include "remoteflash/relay_auth.h"
#include "remoteflash/reliable.h"
#include "remoteflash/replay_window.h"
#include "remoteflash/secure_channel.h"
#include "remoteflash/resource_policy.h"
#include "remoteflash/grant_revocation.h"
#include "remoteflash/session_state.h"
#include "remoteflash/system_cpu_counter.h"
#include "remoteflash/host_status_delivery.h"
#include "remoteflash/host_status_state.h"
#include "remoteflash/upload_verify.h"
#include "remoteflash/udp_socket.h"
#include "remoteflash/utf8_path.h"
#include "remoteflash/uv_socket.h"
#include "remoteflash/uv_tcp.h"

using namespace remoteflash;

static int g_failures = 0;

#define CHECK(cond)                                                     \
    do {                                                                \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++g_failures;                                               \
        }                                                               \
    } while (0)

using Datagram = std::vector<uint8_t>;

static std::vector<uint8_t> makeData(size_t n, uint8_t seed) {
    std::vector<uint8_t> d(n);
    for (size_t i = 0; i < n; ++i)
        d[i] = static_cast<uint8_t>(seed + i * 7);
    return d;
}

static std::vector<Datagram> packetize(uint32_t id, FrameType type, const std::vector<uint8_t>& data,
                                       std::atomic<uint64_t>& seq) {
    std::vector<Datagram> out;
    const bool ok = packetizeFrame({id, type, Codec::Hevc, 1000 + id}, data, 7, seq,
                                   [&](std::span<const uint8_t> d) { out.emplace_back(d.begin(), d.end()); });
    CHECK(ok);
    return out;
}

static uint64_t g_now = 1'000'000;

static void feed(Reassembler& r, const Datagram& d, std::vector<CompleteFrame>& out) {
    ByteReader rd(d);
    const PacketHeader ph = readPacketHeader(rd);
    CHECK(ph.channel == Channel::Video);
    const VideoHeader vh = readVideoHeader(rd);
    CHECK(rd.ok());
    r.push(vh, rd.rest(), g_now, out);
}

static void testHeaderRoundTrip() {
    uint8_t buf[64];
    ByteWriter w(buf);
    write(w, PacketHeader{Channel::Video, 3, 0x1234, 0x0102030405060708ull});
    VideoHeader vh{42, 3, 9, FrameType::Key, Codec::H264, 0, 0xAABBCCDDEEFF0011ull, 12345};
    write(w, vh);
    CHECK(w.ok());
    CHECK(w.size() == kPacketHeaderSize + kVideoHeaderSize);
    CHECK(buf[2] == 0x34 && buf[3] == 0x12);  // little-endian
    const uint8_t expected[] = {
        0x01, 0x03, 0x34, 0x12, 0x08, 0x07, 0x06, 0x05, 0x04, 0x03, 0x02, 0x01, 0x2a, 0x00, 0x00, 0x00, 0x03, 0x00,
        0x09, 0x00, 0x01, 0x00, 0x00, 0x00, 0x11, 0x00, 0xff, 0xee, 0xdd, 0xcc, 0xbb, 0xaa, 0x39, 0x30, 0x00, 0x00,
    };
    CHECK(w.size() == sizeof(expected) && std::memcmp(buf, expected, sizeof(expected)) == 0);

    ByteReader r({buf, w.size()});
    const PacketHeader ph = readPacketHeader(r);
    const VideoHeader v2 = readVideoHeader(r);
    CHECK(r.ok());
    CHECK(ph.channel == Channel::Video && ph.flags == 3 && ph.session == 0x1234 && ph.seq == 0x0102030405060708ull);
    CHECK(v2.frameId == 42 && v2.fragIndex == 3 && v2.fragCount == 9 && v2.type == FrameType::Key);
    CHECK(v2.codec == Codec::H264 && v2.captureTsUs == 0xAABBCCDDEEFF0011ull && v2.frameSize == 12345);

    ByteReader shortR({buf, 5});
    readPacketHeader(shortR);
    CHECK(!shortR.ok());
}

static void testPacketizeSizes() {
    std::atomic<uint64_t> seq{0};
    const auto one = packetize(1, FrameType::Key, makeData(kMaxVideoPayload, 1), seq);
    CHECK(one.size() == 1);
    const auto two = packetize(2, FrameType::Delta, makeData(kMaxVideoPayload + 1, 1), seq);
    CHECK(two.size() == 2);
    CHECK(seq == 3);
    for (const auto& d : two)
        CHECK(d.size() + kAeadTagSize <= kMaxDatagram);
    std::atomic<uint64_t> s2{0};
    CHECK(!packetizeFrame({}, {}, 0, s2, [](std::span<const uint8_t>) {}));
}

static void testInOrder() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::atomic<uint64_t> seq{0};
    const auto d0 = makeData(5000, 1), d1 = makeData(300, 2);
    for (const auto& p : packetize(10, FrameType::Key, d0, seq))
        feed(r, p, out);
    for (const auto& p : packetize(11, FrameType::Delta, d1, seq))
        feed(r, p, out);
    CHECK(out.size() == 2);
    CHECK(out[0].frameId == 10 && out[0].data == d0 && out[0].captureTsUs == 1010);
    CHECK(out[1].frameId == 11 && out[1].data == d1);
    CHECK(!r.needKeyFrame());
    CHECK(r.lossEvents() == 0);
}

static void testReorderedAndDuplicateFragments() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::atomic<uint64_t> seq{0};
    const auto d = makeData(9000, 3);
    auto pk = packetize(1, FrameType::Key, d, seq);
    std::reverse(pk.begin(), pk.end());
    feed(r, pk[0], out);
    feed(r, pk[0], out);  // duplicate
    for (const auto& p : pk)
        feed(r, p, out);
    CHECK(out.size() == 1 && out[0].data == d);
    for (const auto& p : pk)  // late duplicates of a delivered frame
        feed(r, p, out);
    CHECK(out.size() == 1);
}

static void testWaitsForKeyFrame() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::atomic<uint64_t> seq{0};
    CHECK(r.needKeyFrame());
    for (const auto& p : packetize(5, FrameType::Delta, makeData(100, 1), seq))
        feed(r, p, out);
    CHECK(out.empty() && r.needKeyFrame());
    for (const auto& p : packetize(6, FrameType::Key, makeData(100, 1), seq))
        feed(r, p, out);
    CHECK(out.size() == 1 && !r.needKeyFrame());
}

static void testLossThenRecovery() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::atomic<uint64_t> seq{0};
    g_now = 1'000'000;
    for (const auto& p : packetize(1, FrameType::Key, makeData(3000, 1), seq))
        feed(r, p, out);
    // Frame 2 loses a fragment.
    auto f2 = packetize(2, FrameType::Delta, makeData(3 * kMaxVideoPayload - 100, 2), seq);
    feed(r, f2[0], out);
    CHECK(out.size() == 1 && !r.needKeyFrame());
    // Frame 3 completes: frame 2 may still be retransmitted, so nothing is lost yet.
    for (const auto& p : packetize(3, FrameType::Delta, makeData(200, 3), seq))
        feed(r, p, out);
    CHECK(out.size() == 1);
    CHECK(!r.needKeyFrame() && r.lossEvents() == 0);
    // The retransmits arrive: frame 2 and 3 are both delivered, in order.
    feed(r, f2[1], out);
    feed(r, f2[2], out);
    CHECK(out.size() == 3 && out[1].frameId == 2 && out[2].frameId == 3);
    CHECK(!r.needKeyFrame() && r.lossEvents() == 0);
}

static void testDeadlineLossAndNacks() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::atomic<uint64_t> seq{0};
    g_now = 2'000'000;
    for (const auto& p : packetize(1, FrameType::Key, makeData(100, 1), seq))
        feed(r, p, out);
    auto f2 = packetize(2, FrameType::Delta, makeData(3 * kMaxVideoPayload - 100, 2), seq);
    feed(r, f2[0], out);
    feed(r, f2[2], out);
    CHECK(out.size() == 1);

    // The NACK covers exactly the missing middle fragment.
    std::vector<NackRequest> nacks;
    r.collectNacks(g_now + 1'000, 0, nacks);
    CHECK(nacks.size() == 1);
    CHECK(nacks[0].frameId == 2 && nacks[0].fragCount == 3);
    CHECK(nacks[0].bitmap.size() == 1 && nacks[0].bitmap[0] == 0x02);
    // Rate limited: no repeat before the interval passes.
    nacks.clear();
    r.collectNacks(g_now + 2'000, 0, nacks);
    CHECK(nacks.empty());
    nacks.clear();
    r.collectNacks(g_now + 7'000, 0, nacks);
    CHECK(nacks.size() == 1);

    // The timeout starts when the frame becomes the head blocker: the first
    // expire() call arms it, the second one past the deadline declares the loss.
    r.expire(g_now + 1'000, 25'000);
    CHECK(!r.needKeyFrame());
    r.expire(g_now + 30'000, 25'000);
    CHECK(r.needKeyFrame() && r.lossEvents() == 1);
    // Deltas are ignored until a key frame arrives.
    for (const auto& p : packetize(4, FrameType::Delta, makeData(200, 4), seq))
        feed(r, p, out);
    CHECK(out.size() == 1);
    for (const auto& p : packetize(5, FrameType::Key, makeData(200, 5), seq))
        feed(r, p, out);
    for (const auto& p : packetize(6, FrameType::Delta, makeData(200, 6), seq))
        feed(r, p, out);
    CHECK(out.size() == 3 && out[1].frameId == 5 && out[2].frameId == 6);
    CHECK(!r.needKeyFrame());
    CHECK(r.lastDelivered() == 6u);
}

static void testLostVideoRepairGetsAnotherRoundTrip() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::vector<NackRequest> nacks;
    std::atomic<uint64_t> seq{0};
    constexpr uint64_t rttUs = 16'000;
    constexpr uint64_t frameTimeoutUs = rttUs + 15'000;
    g_now = 2'100'000;
    feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
    const auto f2 = packetize(2, FrameType::Delta, makeData(3 * kMaxVideoPayload, 2), seq);
    feed(r, f2[0], out);
    feed(r, f2[2], out);
    feed(r, packetize(3, FrameType::Delta, makeData(100, 3), seq).front(), out);
    feed(r, packetize(4, FrameType::Delta, makeData(100, 4), seq).front(), out);
    feed(r, packetize(5, FrameType::Delta, makeData(100, 5), seq).front(), out);
    r.expire(g_now, frameTimeoutUs);
    r.collectNacks(g_now, rttUs, nacks);
    CHECK(nacks.size() == 1 && nacks[0].bitmap == Datagram({0x02}));
    nacks.clear();  // First NACK or repair is lost.
    r.collectNacks(g_now + 18'000, rttUs, nacks);
    CHECK(nacks.size() == 1 && nacks[0].bitmap == Datagram({0x02}));
    r.expire(g_now + 32'000, frameTimeoutUs);
    CHECK(!r.needKeyFrame() && r.lossEvents() == 0);
    g_now += 34'000;
    feed(r, f2[1], out);
    CHECK(out.size() == 5 && r.lastDelivered() == 5u);
    std::deque<CompleteFrame> decodeQueue;
    const auto repaired = std::span(out).subspan(1);
    CHECK(detail::queueDecodeBatch(decodeQueue, repaired));
    CHECK(decodeQueue.size() == 4 && decodeQueue.front().frameId == 2 && decodeQueue.back().frameId == 5);
    CHECK(!detail::queueDecodeBatch(decodeQueue, repaired) && decodeQueue.empty());

    const auto f6 = packetize(6, FrameType::Delta, makeData(3 * kMaxVideoPayload, 6), seq);
    feed(r, f6[0], out);
    feed(r, f6[2], out);
    r.expire(g_now, frameTimeoutUs);
    nacks.clear();
    r.collectNacks(g_now, rttUs, nacks);
    nacks.clear();
    r.collectNacks(g_now + 18'000, rttUs, nacks);
    nacks.clear();
    r.collectNacks(g_now + 36'000, rttUs, nacks);
    r.expire(g_now + 40'000, frameTimeoutUs);
    CHECK(!r.needKeyFrame() && r.lossEvents() == 0);  // still inside the repair window
    nacks.clear();
    r.collectNacks(g_now + 54'000, rttUs, nacks);
    r.expire(g_now + 80'000, frameTimeoutUs);
    CHECK(r.needKeyFrame() && r.lossEvents() == 1);
}

static void testHighFpsVideoKeepsFramesDuringRepair() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::vector<NackRequest> nacks;
    std::atomic<uint64_t> seq{0};
    constexpr uint64_t rttUs = 16'000;
    constexpr uint64_t startUs = 2'200'000;
    g_now = startUs;
    feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
    const auto head = packetize(2, FrameType::Delta, makeData(3 * kMaxVideoPayload, 2), seq);
    feed(r, head[0], out);
    feed(r, head[2], out);
    r.expire(g_now, 31'000);
    r.collectNacks(g_now, rttUs, nacks);
    CHECK(nacks.size() == 1 && nacks[0].frameId == 2);
    for (uint32_t id = 3; id <= 10; ++id) {
        g_now = startUs + (id - 2) * 1'000'000 / 120;
        if (id == 4) {
            nacks.clear();  // First repair was lost.
            r.collectNacks(startUs + 18'000, rttUs, nacks);
            CHECK(nacks.size() == 1 && nacks[0].frameId == 2);
        }
        const auto packets = packetize(id, FrameType::Delta, makeData(2 * kMaxVideoPayload, 3), seq);
        feed(r, packets[0], out);
        feed(r, packets[1], out);
        r.expire(g_now, 31'000);
    }
    CHECK(out.size() == 1 && !r.needKeyFrame() && r.lossEvents() == 0);
    g_now = startUs + 70'000;
    feed(r, head[1], out);
    CHECK(out.size() == 10 && r.lastDelivered() == 10u);
}

static void testRepairDeadlineAndConfirmedLoss() {
    constexpr uint64_t rttUs = 16'000;
    constexpr uint64_t repairWindowUs = 4 * (rttUs + 2'000) + 2'000;
    std::atomic<uint64_t> seq{0};

    // A repair arriving inside the fixed window still completes the chain.
    {
        Reassembler r;
        std::vector<CompleteFrame> out;
        std::vector<NackRequest> nacks;
        constexpr uint64_t base = 4'000'000;
        g_now = base;
        feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
        const auto f2 = packetize(2, FrameType::Delta, makeData(3 * kMaxVideoPayload, 2), seq);
        feed(r, f2[0], out);
        feed(r, f2[2], out);
        r.collectNacks(base, rttUs, nacks);
        CHECK(nacks.size() == 1 && nacks[0].bitmap == Datagram({0x02}));
        nacks.clear();
        r.collectNacks(base + 18'000, rttUs, nacks);
        CHECK(nacks.size() == 1 && nacks[0].bitmap == Datagram({0x02}));
        g_now = base + 30'000;
        feed(r, f2[1], out);
        CHECK(out.size() == 2 && out[1].frameId == 2);
        CHECK(!r.needKeyFrame() && r.lossEvents() == 0);
    }

    // The deadline is anchored on the first NACK: a later fragment and later
    // NACKs do not extend it, and a confirmed missing head recovers at once.
    {
        Reassembler r;
        std::vector<CompleteFrame> out;
        std::vector<NackRequest> nacks;
        constexpr uint64_t base = 4'100'000;
        g_now = base;
        feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
        const auto f2 = packetize(2, FrameType::Delta, makeData(4 * kMaxVideoPayload, 2), seq);
        feed(r, f2[0], out);
        feed(r, f2[2], out);  // fragment 1 is a confirmed hole, fragment 3 unseen
        r.expire(base, 80'000);
        r.collectNacks(base, rttUs, nacks);
        CHECK(nacks.size() == 1 && nacks[0].bitmap == Datagram({0x02}));
        nacks.clear();
        g_now = base + 30'000;
        feed(r, f2[3], out);  // new tail arrives; must not move the deadline
        r.collectNacks(g_now, rttUs, nacks);
        CHECK(nacks.size() == 1 && nacks[0].bitmap == Datagram({0x02}));
        nacks.clear();
        r.collectNacks(base + repairWindowUs, rttUs, nacks);
        CHECK(nacks.empty());
        r.collectNacks(base + repairWindowUs + 50'000, rttUs, nacks);
        CHECK(nacks.empty());
        r.expire(base + repairWindowUs, 80'000);
        CHECK(r.needKeyFrame() && r.lossEvents() == 1);
        g_now = base + repairWindowUs + 1'000;
        feed(r, f2[1], out);
        CHECK(out.size() == 1);  // late repair is ignored after loss
    }

    // A high-RTT link gets at least one useful round trip, and no extra
    // retry is sent once the reply could not return inside the window.
    {
        Reassembler r;
        std::vector<CompleteFrame> out;
        std::vector<NackRequest> nacks;
        constexpr uint64_t base = 4'200'000;
        constexpr uint64_t highRttUs = 300'000;
        constexpr uint64_t intervalUs = highRttUs + highRttUs / 10;
        g_now = base;
        feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
        const auto f2 = packetize(2, FrameType::Delta, makeData(3 * kMaxVideoPayload, 2), seq);
        feed(r, f2[0], out);
        feed(r, f2[2], out);
        r.expire(base, 80'000);
        r.collectNacks(base, highRttUs, nacks);
        CHECK(nacks.size() == 1);
        nacks.clear();
        r.collectNacks(base + intervalUs, highRttUs, nacks);
        CHECK(nacks.empty());  // reply cannot fit in the remaining window
        r.expire(base + 499'000, 80'000);
        CHECK(!r.needKeyFrame() && r.lossEvents() == 0);
        r.expire(base + 500'000, 80'000);
        CHECK(r.needKeyFrame() && r.lossEvents() == 1);
    }
    {
        Reassembler r;
        std::vector<CompleteFrame> out;
        std::vector<NackRequest> nacks;
        constexpr uint64_t base = 4'250'000;
        constexpr uint64_t highRttUs = 300'000;
        g_now = base;
        feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
        const auto f2 = packetize(2, FrameType::Delta, makeData(3 * kMaxVideoPayload, 2), seq);
        feed(r, f2[0], out);
        feed(r, f2[2], out);
        r.collectNacks(base, highRttUs, nacks);
        CHECK(nacks.size() == 1);
        g_now = base + 331'000;
        feed(r, f2[1], out);  // first reply returns after ~one high RTT
        CHECK(out.size() == 2 && !r.needKeyFrame() && r.lossEvents() == 0);
    }
    // Beyond the 500 ms cap a retry cannot complete in time; do not transmit
    // a futile NACK, but still recover the confirmed head at the deadline.
    {
        Reassembler r;
        std::vector<CompleteFrame> out;
        std::vector<NackRequest> nacks;
        constexpr uint64_t base = 4'300'000;
        g_now = base;
        feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
        const auto f2 = packetize(2, FrameType::Delta, makeData(3 * kMaxVideoPayload, 2), seq);
        feed(r, f2[0], out);
        feed(r, f2[2], out);
        r.expire(base, 80'000);
        r.collectNacks(base, 700'000, nacks);
        CHECK(nacks.empty());
        r.expire(base + 499'000, 80'000);
        CHECK(!r.needKeyFrame() && r.lossEvents() == 0);
        r.expire(base + 500'000, 80'000);
        CHECK(r.needKeyFrame() && r.lossEvents() == 1);
    }
}

static void testSlowKeyFrameSurvivesSpeculativeDeadline() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::vector<NackRequest> nacks;
    std::atomic<uint64_t> seq{0};
    constexpr uint64_t frameTimeoutUs = 60'000;
    constexpr uint64_t base = 5'000'000;
    g_now = base;
    feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
    const auto slow = packetize(2, FrameType::Key, makeData(15 * kMaxVideoPayload, 2), seq);
    CHECK(slow.size() == 15);
    feed(r, slow[0], out);

    // Only a speculative tail NACK is possible here. It starts a bounded
    // speculative window (rtt 0 -> 22 ms), separate from confirmed repair.
    r.expire(base + 16'000, frameTimeoutUs);
    r.collectNacks(base + 16'000, 0, nacks);
    CHECK(nacks.size() == 1 && nacks[0].frameId == 2);
    nacks.clear();

    // Before the speculative deadline, a grace-expired tail may be retried.
    r.collectNacks(base + 30'000, 0, nacks);
    CHECK(nacks.size() == 1 && nacks[0].frameId == 2);
    nacks.clear();

    // After the deadline, the same grace-expired tail must not be NACKed.
    CHECK(base + 40'000 - base >= 15'000);
    r.collectNacks(base + 40'000, 0, nacks);
    CHECK(nacks.empty());
    r.expire(base + 40'000, frameTimeoutUs);
    CHECK(!r.needKeyFrame() && r.lossEvents() == 0);

    uint64_t t = base;
    for (size_t i = 1; i < slow.size(); ++i) {
        t += 55'000;
        g_now = t;
        feed(r, slow[i], out);
        r.expire(t, frameTimeoutUs);
        CHECK(!r.needKeyFrame() && r.lossEvents() == 0);
        if (i + 1 < slow.size()) {
            // 51 ms is past the 50 ms serialization grace, but still within
            // the observed 55 ms pacer interval and frameTimeout.
            const uint64_t probe = t + 51'000;
            nacks.clear();
            r.collectNacks(probe, 0, nacks);
            CHECK(nacks.empty());
            r.expire(probe, frameTimeoutUs);
            CHECK(!r.needKeyFrame() && r.lossEvents() == 0);
        }
    }
    CHECK(out.size() == 2 && out[1].frameId == 2);
    CHECK(!r.needKeyFrame() && r.lossEvents() == 0);
}

static void testExpireUsesPacerAwareStallBudget() {
    constexpr uint64_t frameTimeoutUs = 20'000;
    constexpr uint64_t spacingUs = 55'000;
    constexpr uint64_t stallBudgetUs = spacingUs * 3 + 5'000;
    std::atomic<uint64_t> seq{0};

    // A paced frame whose speculative window has expired must not be dropped
    // mid-frame just because the current gap exceeds frameTimeoutUs while it
    // matches the observed pacer interval. The stall allowance is bounded.
    {
        Reassembler r;
        std::vector<CompleteFrame> out;
        std::vector<NackRequest> nacks;
        constexpr uint64_t base = 7'000'000;
        g_now = base;
        feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
        const auto slow = packetize(2, FrameType::Key, makeData(15 * kMaxVideoPayload, 2), seq);
        CHECK(slow.size() == 15);
        feed(r, slow[0], out);
        r.expire(base, frameTimeoutUs);

        g_now = base + spacingUs;
        feed(r, slow[1], out);  // first observed spacing: 55 ms
        r.expire(g_now, frameTimeoutUs);

        // A speculative tail request at 105 ms starts a 22 ms window that
        // expires at 127 ms; the next fragment is still one pacer interval away.
        g_now = base + 105'000;
        nacks.clear();
        r.collectNacks(g_now, 0, nacks);
        CHECK(nacks.size() == 1);
        nacks.clear();

        g_now = base + 2 * spacingUs;
        feed(r, slow[2], out);
        r.expire(g_now, frameTimeoutUs);

        // 51 ms is past frameTimeoutUs but matches the 55 ms observed spacing.
        r.expire(base + 2 * spacingUs + 51'000, frameTimeoutUs);
        CHECK(!r.needKeyFrame() && r.lossEvents() == 0);

        for (size_t i = 3; i < slow.size(); ++i) {
            const uint64_t t = base + i * spacingUs;
            g_now = t;
            feed(r, slow[i], out);
            r.expire(t, frameTimeoutUs);
            CHECK(!r.needKeyFrame() && r.lossEvents() == 0);
        }
        CHECK(out.size() == 2 && out[1].frameId == 2);
        CHECK(!r.needKeyFrame() && r.lossEvents() == 0);
    }

    // Real loss after the speculative window is still bounded by the capped
    // pacer-aware stall budget, even when frameTimeoutUs is much smaller.
    {
        Reassembler r;
        std::vector<CompleteFrame> out;
        std::vector<NackRequest> nacks;
        constexpr uint64_t base = 7'200'000;
        g_now = base;
        feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
        const auto slow = packetize(2, FrameType::Key, makeData(15 * kMaxVideoPayload, 2), seq);
        feed(r, slow[0], out);
        r.expire(base, frameTimeoutUs);
        g_now = base + spacingUs;
        feed(r, slow[1], out);
        r.expire(g_now, frameTimeoutUs);
        g_now = base + 105'000;
        nacks.clear();
        r.collectNacks(g_now, 0, nacks);
        CHECK(nacks.size() == 1);
        nacks.clear();

        const uint64_t last = base + spacingUs;
        r.expire(last + stallBudgetUs, frameTimeoutUs);
        CHECK(!r.needKeyFrame() && r.lossEvents() == 0);
        r.expire(last + stallBudgetUs + 1, frameTimeoutUs);
        CHECK(r.needKeyFrame() && r.lossEvents() == 1);
    }
}

static void testParityOnlyNackAndDeadline() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::vector<NackRequest> nacks;
    std::atomic<uint64_t> seq{0};
    constexpr uint64_t base = 6'000'000;
    g_now = base;
    feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
    const auto data = makeData(5 * kMaxVideoPayload, 2);
    std::atomic<uint64_t> fseq{0};
    std::vector<Datagram> pk;
    CHECK(packetizeFrame(
        {2, FrameType::Delta, Codec::Hevc, 1000}, data, 7, fseq,
        [&](std::span<const uint8_t> d) { pk.emplace_back(d.begin(), d.end()); }, 4));
    CHECK(pk.size() == 7);  // 5 data + 2 parity
    feed(r, pk[5], out);    // parity arrives before any data fragment

    nacks.clear();
    r.collectNacks(base + 1'000, 0, nacks);
    CHECK(nacks.empty());
    r.collectNacks(base + 14'000, 0, nacks);
    CHECK(nacks.empty());
    r.expire(base + 14'000, 60'000);
    CHECK(!r.needKeyFrame() && r.lossEvents() == 0);

    // Only after the tail serialization grace does a valid request go out.
    r.collectNacks(base + 16'000, 0, nacks);
    CHECK(nacks.size() == 1 && nacks[0].frameId == 2 && nacks[0].fragCount == 5);
    CHECK(nacks[0].bitmap == Datagram({0x1f}));
    nacks.clear();

    // The speculative deadline was not anchored by the earlier grace period.
    r.collectNacks(base + 23'000, 0, nacks);
    CHECK(nacks.size() == 1 && nacks[0].bitmap == Datagram({0x1f}));
    nacks.clear();
    r.collectNacks(base + 38'000, 0, nacks);
    CHECK(nacks.empty());
    // A static tail that never arrives still recovers after a real stall.
    r.expire(base + 99'000, 60'000);
    CHECK(r.needKeyFrame() && r.lossEvents() == 1);
}

static void testParityRecoveryProgressAndDuplicate() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::vector<NackRequest> nacks;
    std::atomic<uint64_t> seq{0};
    constexpr uint64_t base = 6'500'000;
    g_now = base;
    feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
    const auto data = makeData(5 * kMaxVideoPayload, 3);
    std::atomic<uint64_t> fseq{0};
    std::vector<Datagram> pk;
    CHECK(packetizeFrame(
        {2, FrameType::Delta, Codec::Hevc, 1000}, data, 7, fseq,
        [&](std::span<const uint8_t> d) { pk.emplace_back(d.begin(), d.end()); }, 4));
    CHECK(pk.size() == 7);
    feed(r, pk[0], out);
    feed(r, pk[1], out);
    feed(r, pk[2], out);
    r.expire(base, 20'000);  // arm the head clock

    // Parity really recovers fragment 3; that forward progress refreshes the
    // stall clock.
    g_now = base + 30'000;
    feed(r, pk[5], out);
    r.expire(base + 45'000, 20'000);
    CHECK(!r.needKeyFrame() && r.lossEvents() == 0);

    // The recovered parity was consumed and erased, so this duplicate is a
    // fresh map entry again. It must not count as progress or delay loss.
    g_now = base + 55'000;
    feed(r, pk[5], out);
    r.expire(base + 65'000, 20'000);
    CHECK(r.needKeyFrame() && r.lossEvents() == 1);
}
static void testInterleavedFrames() {
    // The tail of frame 2 arrives after the head of frame 3: no loss.
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::atomic<uint64_t> seq{0};
    for (const auto& p : packetize(1, FrameType::Key, makeData(100, 1), seq))
        feed(r, p, out);
    const auto f2 = packetize(2, FrameType::Delta, makeData(3000, 2), seq);
    const auto f3 = packetize(3, FrameType::Delta, makeData(3000, 3), seq);
    feed(r, f2[0], out);
    feed(r, f2[1], out);
    feed(r, f3[0], out);
    feed(r, f2[2], out);
    feed(r, f3[1], out);
    feed(r, f3[2], out);
    CHECK(out.size() == 3 && out[2].frameId == 3);
    CHECK(r.lossEvents() == 0);
}

static void testNacksDoNotRaceSerialization() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::atomic<uint64_t> seq{0};
    g_now = 3'000'000;
    for (const auto& p : packetize(1, FrameType::Key, makeData(100, 1), seq))
        feed(r, p, out);

    // Only the first fragment of frame 2 has arrived. The remaining ones are
    // not provably lost yet: paced sending may simply not have reached them.
    const auto f2 = packetize(2, FrameType::Delta, makeData(3 * kMaxVideoPayload - 100, 2), seq);
    feed(r, f2[0], out);
    std::vector<NackRequest> nacks;
    r.collectNacks(g_now + 1'000, 0, nacks);
    CHECK(nacks.empty());

    // Before the minimum tail grace time has passed, the missing tail is not
    // NACKed even when fragments are paced several ms apart.
    r.collectNacks(g_now + 6'000, 0, nacks);
    CHECK(nacks.empty());

    // Once the tail grace time has passed, the missing fragments are NACKed.
    r.collectNacks(g_now + 16'000, 0, nacks);
    CHECK(nacks.size() == 1);
    CHECK(nacks[0].bitmap.size() == 1 && nacks[0].bitmap[0] == 0x06);

    // Reset the rate limiter state by using a fresh frame. A hole below a
    // received later fragment is NACKed immediately, without waiting for the
    // serialization grace period.
    Reassembler r2;
    std::vector<CompleteFrame> out2;
    for (const auto& p : packetize(1, FrameType::Key, makeData(100, 1), seq))
        feed(r2, p, out2);
    const auto f3 = packetize(2, FrameType::Delta, makeData(3 * kMaxVideoPayload - 100, 2), seq);
    feed(r2, f3[0], out2);
    feed(r2, f3[2], out2);
    nacks.clear();
    r2.collectNacks(g_now + 1'000, 0, nacks);
    CHECK(nacks.size() == 1);
    CHECK(nacks[0].bitmap.size() == 1 && nacks[0].bitmap[0] == 0x02);
}

static void testRejectsMalformed() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    const std::vector<uint8_t> payload(10);
    r.push(VideoHeader{1, 0, 0, FrameType::Key, Codec::Hevc, 0, 0, 10}, payload, g_now, out);  // fragCount 0
    r.push(VideoHeader{1, 2, 1, FrameType::Key, Codec::Hevc, 0, 0, 10}, payload, g_now, out);  // index >= count
    r.push(VideoHeader{1, 0, 1, FrameType::Key, Codec::Hevc, 0, 0, 11}, payload, g_now, out);  // size mismatch
    r.push(VideoHeader{1, 0, 5, FrameType::Key, Codec::Hevc, 0, 0, 10}, payload, g_now, out);  // count/size mismatch
    CHECK(out.empty());
    r.push(VideoHeader{1, 0, 1, FrameType::Key, Codec::Hevc, 0, 0, 10}, payload, g_now, out);
    CHECK(out.size() == 1);
}

static void testMailbox() {
    Mailbox<int> m;
    CHECK(!m.take());
    CHECK(!m.put(1));
    CHECK(m.put(2));  // replaced an unconsumed value
    CHECK(m.take() == 2);
    CHECK(!m.take());
    std::thread t([&] { m.put(9); });
    CHECK(m.waitTake(std::chrono::seconds(5)) == 9);
    t.join();
    CHECK(!m.waitTake(std::chrono::milliseconds(1)));
}

static void testReplayWindow() {
    ReplayWindow w;
    CHECK(w.wouldAdvance(10));
    CHECK(w.accept(10));
    CHECK(!w.wouldAdvance(10));
    CHECK(!w.accept(10));
    CHECK(w.accept(12));
    CHECK(!w.wouldAdvance(11));
    CHECK(w.wouldAdvance(13));
    CHECK(w.accept(11));   // ordinary reordering inside the window
    CHECK(!w.accept(11));  // but not twice
    CHECK(w.accept(9));    // never seen, and still inside the window
    CHECK(!w.accept(9));
    CHECK(w.accept(100));
    CHECK(!w.accept(10));  // outside the window
    CHECK(w.accept(99));
    w.reset();
    CHECK(w.wouldAdvance(3));
    CHECK(w.accept(3));
}

static void testCryptoRoundTrip() {
    CHECK(cryptoInit());
    HandshakeKeyPair clientKeys;
    CHECK(generateHandshakeKeyPair(clientKeys));

    // Host encapsulates to the client's Hello key; only the client can open it.
    HandshakeCiphertext ciphertext;
    CryptoKey hostShared;
    CHECK(handshakeEncapsulate(ciphertext, hostShared, clientKeys.publicKey));
    CryptoKey clientShared;
    CHECK(handshakeDecapsulate(clientShared, clientKeys, ciphertext));
    CHECK(clientShared == hostShared);

    SessionKeys client, server;
    CHECK(deriveClientSessionKeys(client, clientShared, "123456"));
    CHECK(deriveServerSessionKeys(server, hostShared, "123456"));
    CHECK(client.tx == server.rx);
    CHECK(server.tx == client.rx);
    CHECK(client.rx != client.tx);
    CHECK(client.rx != hostShared);

    uint8_t plain[64];
    const size_t plainLen = buildControl(plain, 42, Ping{123456789});
    CHECK(plainLen > kPacketHeaderSize);
    uint8_t encrypted[96], decrypted[96];
    const size_t encryptedLen = encryptDatagram(encrypted, {plain, plainLen}, client.tx);
    CHECK(encryptedLen == plainLen + kAeadTagSize);
    const size_t decryptedLen = decryptDatagram(decrypted, {encrypted, encryptedLen}, server.rx);
    CHECK(decryptedLen == plainLen);
    CHECK(std::memcmp(decrypted, plain, plainLen) == 0);

    encrypted[encryptedLen - 1] ^= 1;
    CHECK(decryptDatagram(decrypted, {encrypted, encryptedLen}, server.rx) == 0);

    SessionKeys wrongPassword;
    CHECK(deriveServerSessionKeys(wrongPassword, hostShared, "654321"));
    CHECK(wrongPassword.rx != client.tx);

    // X-Wing rejects a foreign ciphertext implicitly: it returns a different
    // secret instead of failing. The key digest in KeyReply is what stops the
    // client from ever reaching this point; check that the digest and the
    // secret both catch the mismatch.
    HandshakeKeyPair otherKeys;
    CHECK(generateHandshakeKeyPair(otherKeys));
    CHECK(handshakeKeyHash(otherKeys.publicKey) != handshakeKeyHash(clientKeys.publicKey));
    CryptoKey foreignShared;
    CHECK(handshakeDecapsulate(foreignShared, otherKeys, ciphertext));
    CHECK(foreignShared != hostShared);

    KeyReply reply;
    reply.ciphertext = ciphertext;
    reply.clientKeyHash = handshakeKeyHash(clientKeys.publicKey);
    std::array<uint8_t, kKeyReplySignedBodySize> msg{};
    CHECK(writeKeyReplyBody(msg.data(), reply) == kKeyReplyBodySize);
    const auto copy = parseKeyReplyBody({msg.data(), kKeyReplyBodySize});
    CHECK(copy.has_value());
    CHECK(copy->ciphertext == ciphertext);
    CHECK(copy->clientKeyHash == handshakeKeyHash(clientKeys.publicKey));
    CHECK(!copy->hasSignature);
    // An unsigned reply is a single slice; the signed one needs two.
    CHECK(handshakePartCount(kKeyReplyBodySize) == 1);
    CHECK(handshakePartCount(kKeyReplySignedBodySize) == 2);
}

static void testSecureChannel() {
    HandshakeKeyPair clientKeys;
    CHECK(generateHandshakeKeyPair(clientKeys));
    HandshakeCiphertext ciphertext;
    CryptoKey hostShared, clientShared;
    CHECK(handshakeEncapsulate(ciphertext, hostShared, clientKeys.publicKey));
    CHECK(handshakeDecapsulate(clientShared, clientKeys, ciphertext));
    SecureChannel client, host;
    CHECK(deriveClientSessionKeys(client.keys, clientShared, "123456"));
    CHECK(deriveServerSessionKeys(host.keys, hostShared, "123456"));

    // Encryption is refused until the channel is marked encrypted; plaintext
    // records still carry a fresh control sequence.
    uint8_t payload[] = {static_cast<uint8_t>(ControlType::Ping), 1, 2, 3};
    uint8_t record[kMaxDatagram];
    CHECK(client.sealControl(record, payload, true) == 0);
    const size_t plainSize = client.sealControl(record, payload, false);
    CHECK(plainSize == kPacketHeaderSize + sizeof(payload));
    ByteReader plainReader({record, plainSize});
    CHECK(readPacketHeader(plainReader).seq == 1);

    client.encrypted = host.encrypted = true;
    const size_t n = client.sealControl(record, payload, true);
    CHECK(n == kPacketHeaderSize + sizeof(payload) + kAeadTagSize);
    uint8_t plain[kMaxDatagram];
    const size_t plainLen = host.decrypt(plain, {record, n});
    CHECK(plainLen == kPacketHeaderSize + sizeof(payload));
    {
        ByteReader r({plain, plainLen});
        const auto h = host.acceptInner(r, Channel::Control);
        CHECK(h && h->seq == 2);
        CHECK(r.rest().size() == sizeof(payload) && std::memcmp(r.rest().data(), payload, sizeof(payload)) == 0);
    }
    {
        ByteReader replay({plain, plainLen});
        CHECK(!host.acceptInner(replay, Channel::Control));  // same seq twice
        ByteReader wrong({plain, plainLen});
        CHECK(!host.acceptInner(wrong, Channel::Video));  // control record on the video filter
    }
    record[n - 1] ^= 1;
    CHECK(host.decrypt(plain, {record, n}) == 0);

    // A reliable message crosses as chunks, and every chunk is acked.
    const std::vector<uint8_t> message = makeData(2 * kReliableFragPayload + 5, 3);
    const auto messageId = client.rtx.queue(message);
    CHECK(messageId.has_value());
    std::vector<std::vector<uint8_t>> chunks;
    client.pumpReliable(g_now, -1, true, [&](std::span<const uint8_t> c) {
        chunks.emplace_back(c.begin(), c.end());
        return true;
    });
    CHECK(chunks.size() == 3);
    std::optional<std::vector<uint8_t>> delivered;
    int acks = 0;
    for (const auto& c : chunks) {
        ByteReader r(c);
        CHECK(static_cast<ControlType>(r.get<uint8_t>()) == ControlType::ReliableChunk);
        uint32_t completedId = 0;
        auto done = host.receiveChunk(
            r, g_now,
            [&](std::span<const uint8_t> ack) {
                ByteReader ar(ack);
                CHECK(static_cast<ControlType>(ar.get<uint8_t>()) == ControlType::ReliableAck);
                client.receiveAck(ar);
                CHECK(ar.ok());
                ++acks;
            },
            &completedId);
        CHECK(r.ok());
        if (done) {
            CHECK(completedId == *messageId);
            delivered = std::move(done);
        }
    }
    CHECK(acks == 3);
    CHECK(delivered && *delivered == message);
    CHECK(client.rtx.inFlight() == 0);

    host.reset();
    CHECK(!host.encrypted && host.seqTx == 0 && host.keys.rx == CryptoKey{});
}

static void testUdpLoopback() {
    UdpSocket a, b;
    CHECK(a.open(0));
    CHECK(b.open(47991));
    const auto to = Endpoint::resolve("127.0.0.1", 47991);
    CHECK(to.has_value());
    const uint8_t msg[] = {1, 2, 3, 4};
    CHECK(a.sendTo(*to, msg));
    uint8_t buf[64];
    Endpoint from;
    CHECK(b.recvFrom(from, buf, 1000) == 4);
    CHECK(buf[3] == 4);
    CHECK(b.sendTo(from, msg));  // reply to the ephemeral source port
    CHECK(a.recvFrom(from, buf, 1000) == 4);
    CHECK(from.port == 47991);
    const uint64_t t0 = nowUs();
    CHECK(a.recvFrom(from, buf, 20) == -1);  // timeout
    CHECK(nowUs() - t0 < 1'000'000);
}

static void testUvSocket() {
    // Loopback echo through the threaded libuv transport, including a
    // cross-thread send and a clean close.
    std::atomic<int> echoReceived{0};
    std::atomic<int> housekeepingTicks{0};
    UvSocket server;
    server.setHousekeeping([&] { ++housekeepingTicks; }, 2);
    Endpoint clientEp;
    std::mutex epMutex;
    CHECK(server.open(47992, [&](const Endpoint& from, const uint8_t* data, size_t size) {
        {
            std::lock_guard lk(epMutex);
            clientEp = from;
        }
        server.send(from, std::span<const uint8_t>(data, size));  // echo back
    }));
    UvSocket client;
    CHECK(client.open(0, [&](const Endpoint&, const uint8_t* data, size_t size) {
        if (size == 4 && data[3] == 4)
            ++echoReceived;
    }));
    const auto to = Endpoint::resolve("127.0.0.1", 47992);
    CHECK(to.has_value());
    const uint8_t msg[] = {1, 2, 3, 4};
    client.send(*to, msg);
    // Wait for both the echo and the first housekeeping tick: the first tick
    // fires one interval (2 ms) after the loop thread starts, while loopback
    // echo can complete faster than that - waiting only for the echo is a race.
    for (int i = 0; i < 100 && (echoReceived.load() == 0 || housekeepingTicks.load() == 0); ++i)
        std::this_thread::sleep_for(std::chrono::milliseconds(10));
    CHECK(echoReceived.load() >= 1);
    CHECK(housekeepingTicks.load() > 0);
    client.close();
    server.close();
    // Reopen after close: the session UI restarts transports on property edits.
    CHECK(client.open(0, [](const Endpoint&, const uint8_t*, size_t) {}));
    client.close();
}

static void testFeedbackRoundTrip() {
    Feedback in{500, 900, 25, 2, 111'000, 142'000};
    uint8_t msg[64];
    ByteWriter w(msg);
    write(w, in);
    CHECK(w.ok() && w.size() == 25);
    ByteReader r({msg, w.size()});
    CHECK(r.get<uint8_t>() == static_cast<uint8_t>(ControlType::Feedback));
    const Feedback out = readFeedback(r);
    CHECK(r.ok() && r.rest().empty());
    CHECK(out.windowMs == 500 && out.packetsReceived == 900 && out.packetsLost == 25);
    CHECK(out.framesLost == 2 && out.rttUs == 111'000 && out.latencyUs == 142'000);
}

static void testCursorRoundTrip() {
    CursorPos in{12345, 54321, 1, static_cast<uint8_t>(CursorShape::IBeam)};
    uint8_t msg[16];
    ByteWriter w(msg);
    write(w, in);
    CHECK(w.ok() && w.size() == 7);
    const uint8_t expected[] = {8, 0x39, 0x30, 0x31, 0xd4, 1, 1};
    CHECK(std::memcmp(msg, expected, sizeof(expected)) == 0);
    ByteReader r({msg, w.size()});
    CHECK(r.get<uint8_t>() == static_cast<uint8_t>(ControlType::CursorPos));
    const CursorPos out = readCursorPos(r);
    CHECK(r.ok() && r.rest().empty());
    CHECK(out.x == 12345 && out.y == 54321 && out.visible == 1);
    CHECK(out.shape == static_cast<uint8_t>(CursorShape::IBeam));

    const uint8_t hidden[] = {8, 0x39, 0x30, 0x31, 0xd4, 0, 4};
    ByteReader hiddenReader(hidden);
    CHECK(hiddenReader.get<uint8_t>() == static_cast<uint8_t>(ControlType::CursorPos));
    const CursorPos hiddenOut = readCursorPos(hiddenReader);
    CHECK(hiddenReader.ok() && hiddenReader.rest().empty());
    CHECK(hiddenOut.visible == 0 && hiddenOut.shape == static_cast<uint8_t>(CursorShape::Hand));
}

static void testAdaptiveController() {
    AdaptiveConfig cfg;
    cfg.maxBitrate = 30'000'000;
    cfg.initialBitrate = 8'000'000;
    cfg.maxFps = 144;
    AdaptiveController c(cfg);
    CHECK(c.bitrate() == 8'000'000);
    CHECK(c.fps() == 144);

    uint64_t now = 10'000'000;
    const Feedback clean{500, 1000, 0, 0, 10'000, 20'000};
    for (int i = 0; i < 4; ++i)
        c.update(clean, now += 500'000);
    const uint64_t increased = c.bitrate();
    CHECK(increased > 8'000'000);

    const Feedback lossy{500, 900, 100, 2, 10'000, 20'000};
    c.update(lossy, now += 500'000);
    CHECK(c.bitrate() < increased);
    CHECK(c.fps() == 144);  // one bad window does not step the frame rate down
    c.update(lossy, now += 500'000);
    CHECK(c.fps() == 120);  // repeated unrecoverable frames are severe
    c.update(lossy, now += 5'000'000);
    CHECK(c.fps() == 90);

    AdaptiveController q(cfg);
    const uint64_t before = q.bitrate();
    const AdaptiveUpdate queueDecision = q.update(Feedback{500, 1000, 0, 0, 100'000, 260'000}, now);
    CHECK(queueDecision.sampled && queueDecision.congested && queueDecision.severe);
    CHECK(queueDecision.queueing && queueDecision.severeQueueing && !queueDecision.repeatedFrameLoss);
    CHECK(queueDecision.bitrateChanged && queueDecision.fpsChanged);
    CHECK(queueDecision.oldBitrate == before && queueDecision.bitrate == q.bitrate());
    CHECK(q.bitrate() < before);  // queueing latency alone is congestion
    const uint64_t reduced = q.bitrate();
    q.update(Feedback{500, 0, 0, 0, 100'000, 500'000}, now + 500'000);
    CHECK(q.bitrate() == reduced);  // too little traffic: static screen, hold

    // Pure high RTT is not congestion when the latency matches one-way RTT.
    AdaptiveController high(cfg);
    uint64_t highNow = 30'000'000;
    const Feedback highRttClean{500, 1000, 0, 0, 300'000, 150'000};
    for (int i = 0; i < 4; ++i)
        high.update(highRttClean, highNow += 500'000);
    CHECK(high.bitrate() > 8'000'000);
    CHECK(high.fps() == 144);
    // Queueing on top of the same high RTT still reduces the target.
    const uint64_t highBefore = high.bitrate();
    high.update(Feedback{500, 1000, 0, 0, 300'000, 270'000}, highNow += 500'000);
    CHECK(high.bitrate() < highBefore);
    // Explicit loss above the congestion threshold is still a signal on a
    // high-RTT path whose latency matches the measured one-way delay.
    AdaptiveController highLoss(cfg);
    highLoss.update(Feedback{500, 900, 100, 0, 300'000, 150'000}, highNow + 500'000);
    CHECK(highLoss.bitrate() < 8'000'000);
}

static void testHostEncodeOverloadController() {
    HostEncodeOverloadConfig cfg;
    cfg.maxFps = 144;
    cfg.minFps = 30;
    constexpr uint64_t windowUs = 500'000;

    const auto makeSample = [](uint64_t window, int fps, uint32_t frames, uint32_t encoded, uint32_t poolMisses,
                               uint64_t convertAvgUs, uint64_t submitAvgUs, uint64_t latencyAvgUs,
                               uint64_t senderBackpressureUs = 0, uint64_t encoderSaturationUs = 0) {
        HostEncodeLoadSample s;
        s.windowUs = window;
        s.targetFps = fps;
        s.submittedFrames = frames;
        s.encodedFrames = encoded;
        s.poolMisses = poolMisses;
        s.convertUs = convertAvgUs * frames;
        s.submitUs = submitAvgUs * frames;
        s.encodeLatencyUs = latencyAvgUs * encoded;
        s.senderBackpressureUs = senderBackpressureUs;
        s.encoderSaturationUs = encoderSaturationUs;
        return s;
    };
    const auto active = [&](int fps, uint64_t latencyAvgUs, uint64_t senderBackpressureUs = 0,
                            uint64_t encoderSaturationUs = 0) {
        const uint32_t frames = static_cast<uint32_t>(fps * windowUs / 1'000'000);
        return makeSample(windowUs, fps, frames, frames, 0, 100, 200, latencyAvgUs, senderBackpressureUs,
                          encoderSaturationUs);
    };

    // A healthy active stream never caps, and short jitter must not accumulate.
    {
        HostEncodeOverloadController c(cfg);
        for (int i = 0; i < 10; ++i) {
            const auto u = c.observe(active(144, 8'000), 144);
            CHECK(!u.changed && !u.overloaded && u.fpsCap == 0 && u.effectiveFps == 144);
            CHECK(u.window == HostEncodeWindowVerdict::RecoverySafe);
        }
        for (int burst = 0; burst < 4; ++burst) {
            CHECK(!c.observe(active(144, 60'000), 144).changed);
            CHECK(!c.observe(active(144, 60'000), 144).changed);
            CHECK(!c.observe(active(144, 8'000), 144).changed);
        }
        CHECK(!c.overloaded() && c.fpsCap() == 0);
    }

    // Sustained overload steps down the shared FPS ladder; sustained recovery
    // steps back up with hysteresis and clears the cap back to the base target.
    {
        HostEncodeOverloadController c(cfg);
        CHECK(!c.observe(active(144, 60'000), 144).changed);
        CHECK(!c.observe(active(144, 60'000), 144).changed);
        const auto step1 = c.observe(active(144, 60'000), 144);
        CHECK(step1.changed && step1.overloadChanged && step1.capChanged);
        CHECK(step1.overloaded && step1.fpsCap == 120 && step1.effectiveFps == 120);
        CHECK(step1.window == HostEncodeWindowVerdict::Overload);
        CHECK(c.applyFps(144) == 120 && c.applyFps(90) == 90 && c.applyFps(0) == 0);

        CHECK(!c.observe(active(120, 60'000), 144).changed);
        CHECK(!c.observe(active(120, 60'000), 144).changed);
        const auto step2 = c.observe(active(120, 60'000), 144);
        CHECK(step2.changed && !step2.overloadChanged && step2.capChanged);
        CHECK(step2.overloaded && step2.fpsCap == 90 && step2.effectiveFps == 90);

        for (int i = 0; i < 3; ++i) {
            const auto u = c.observe(active(90, 8'000), 144);
            CHECK(!u.changed && u.overloaded && u.fpsCap == 90 && u.effectiveFps == 90);
            CHECK(u.window == HostEncodeWindowVerdict::RecoverySafe);
        }
        const auto up1 = c.observe(active(90, 8'000), 144);
        CHECK(up1.changed && !up1.overloadChanged && up1.capChanged);
        CHECK(up1.overloaded && up1.fpsCap == 120 && up1.effectiveFps == 120);

        // A neutral window (not overloaded, not comfortably safe) breaks the
        // recovery streak without dropping the active cap.
        for (int i = 0; i < 3; ++i)
            CHECK(!c.observe(active(120, 8'000), 144).changed);
        const auto neutral = c.observe(active(120, 25'000), 144);
        CHECK(!neutral.changed && neutral.overloaded && neutral.fpsCap == 120);
        CHECK(neutral.window == HostEncodeWindowVerdict::Neutral);
        for (int i = 0; i < 3; ++i) {
            const auto u = c.observe(active(120, 8'000), 144);
            CHECK(!u.changed && u.overloaded && u.fpsCap == 120);
        }
        const auto up2 = c.observe(active(120, 8'000), 144);
        CHECK(up2.changed && up2.overloadChanged && up2.capChanged);
        CHECK(!up2.overloaded && up2.fpsCap == 0 && up2.effectiveFps == 144);
    }

    // Slow convert/submit calls are genuine host encode work and can trigger
    // even when capture-to-encoded latency is still short.
    {
        HostEncodeOverloadController submit(cfg);
        const auto slowSubmit = makeSample(windowUs, 144, 72, 72, 0, 100, 10'000, 8'000);
        CHECK(!submit.observe(slowSubmit, 144).changed);
        CHECK(!submit.observe(slowSubmit, 144).changed);
        CHECK(submit.observe(slowSubmit, 144).fpsCap == 120);

        HostEncodeOverloadController convert(cfg);
        const auto slowConvert = makeSample(windowUs, 144, 72, 72, 0, 10'000, 100, 8'000);
        CHECK(!convert.observe(slowConvert, 144).changed);
        CHECK(!convert.observe(slowConvert, 144).changed);
        CHECK(convert.observe(slowConvert, 144).fpsCap == 120);
    }

    // Encoder texture pool misses (including a stuck encoder with no output)
    // are overload.
    {
        HostEncodeOverloadController pool(cfg);
        const auto miss = makeSample(windowUs, 144, 36, 0, 36, 100, 200, 0);
        CHECK(!pool.observe(miss, 144).changed);
        CHECK(!pool.observe(miss, 144).changed);
        const auto hit = pool.observe(miss, 144);
        CHECK(hit.overloaded && hit.fpsCap == 120);
    }

    // Sustained sender-only backpressure blocks both overload and recovery
    // evidence, even if the synthetic encode latency looks high. A small
    // occasional sender stall does not block a healthy recovery.
    {
        HostEncodeOverloadController net(cfg);
        const auto senderOnly = active(144, 60'000, 300'000, 0);
        for (int i = 0; i < 10; ++i) {
            const auto u = net.observe(senderOnly, 144);
            CHECK(!u.changed && !u.overloaded && net.fpsCap() == 0);
            CHECK(u.window == HostEncodeWindowVerdict::SenderBackpressure);
        }
        // High per-frame cost at only 10 fps is a starved/static source, not
        // sustained encoding overload at the requested 144 fps.
        const auto sparse = makeSample(windowUs, 144, 10, 10, 0, 100, 200, 200'000);
        for (int i = 0; i < 10; ++i) {
            const auto u = net.observe(sparse, 144);
            CHECK(!u.changed && !u.overloaded && net.fpsCap() == 0);
        }

        HostEncodeOverloadController held(cfg);
        for (int i = 0; i < 3; ++i)
            held.observe(active(144, 60'000), 144);
        CHECK(held.overloaded() && held.fpsCap() == 120);
        const auto staticFrame = makeSample(windowUs, 120, 1, 1, 0, 100, 200, 200'000);
        for (int i = 0; i < 6; ++i) {
            const auto u = held.observe(staticFrame, 144);
            CHECK(!u.changed && held.overloaded() && held.fpsCap() == 120);
        }
        const auto sustainedSender = active(120, 8'000, 300'000, 0);
        for (int i = 0; i < 6; ++i) {
            const auto u = held.observe(sustainedSender, 144);
            CHECK(!u.changed && held.overloaded() && held.fpsCap() == 120);
            CHECK(u.window == HostEncodeWindowVerdict::SenderBackpressure);
        }
        const auto smallSenderStall = active(120, 8'000, 20'000, 0);
        for (int i = 0; i < 3; ++i) {
            const auto u = held.observe(smallSenderStall, 144);
            CHECK(!u.changed && held.overloaded() && held.fpsCap() == 120);
            CHECK(u.window == HostEncodeWindowVerdict::RecoverySafe);
        }
        const auto recovered = held.observe(smallSenderStall, 144);
        CHECK(recovered.changed && recovered.overloadChanged && recovered.capChanged);
        CHECK(!recovered.overloaded && recovered.fpsCap == 0 && recovered.effectiveFps == 144);
    }

    // Encoder-only saturation is real host overload evidence, not sender
    // backpressure. Mixed sender+encoder stalls stay conservative and hold.
    {
        HostEncodeOverloadController enc(cfg);
        const auto encoderOnly = active(144, 8'000, 0, 200'000);
        CHECK(!enc.observe(encoderOnly, 144).changed);
        CHECK(!enc.observe(encoderOnly, 144).changed);
        const auto hit = enc.observe(encoderOnly, 144);
        CHECK(hit.changed && hit.overloadChanged && hit.capChanged);
        CHECK(hit.overloaded && hit.fpsCap == 120);
        CHECK(hit.window == HostEncodeWindowVerdict::EncoderSaturation);

        HostEncodeOverloadController mixed(cfg);
        const auto bothBlocked = active(144, 60'000, 300'000, 200'000);
        for (int i = 0; i < 10; ++i) {
            const auto u = mixed.observe(bothBlocked, 144);
            CHECK(!u.changed && !u.overloaded && mixed.fpsCap() == 0);
            CHECK(u.window == HostEncodeWindowVerdict::MixedBackpressure);
        }
    }

    // At the minimum fps ceiling there is no lower step; the overloaded state
    // is still observable and clears after sustained healthy windows.
    {
        HostEncodeOverloadController c(cfg);
        const auto bad30 = active(30, 120'000);
        CHECK(!c.observe(bad30, 30).changed);
        CHECK(!c.observe(bad30, 30).changed);
        const auto hit = c.observe(bad30, 30);
        CHECK(hit.changed && hit.overloadChanged && hit.overloaded);
        CHECK(hit.fpsCap == 0 && hit.effectiveFps == 30);
        const auto clean = active(30, 10'000);
        for (int i = 0; i < 3; ++i) {
            const auto u = c.observe(clean, 30);
            CHECK(!u.changed && u.overloaded && u.fpsCap == 0);
        }
        const auto cleared = c.observe(clean, 30);
        CHECK(cleared.changed && cleared.overloadChanged && !cleared.overloaded);
        CHECK(cleared.fpsCap == 0 && cleared.effectiveFps == 30);
    }

    // Dynamic base cap interaction: when the client/plan lowers the requested
    // base below the temporary cap, the redundant cap clears; recovery then
    // clears overload, and a later base increase starts with fresh streaks.
    {
        HostEncodeOverloadController c(cfg);
        for (int i = 0; i < 3; ++i)
            c.observe(active(144, 60'000), 144);
        CHECK(c.overloaded() && c.fpsCap() == 120);
        const auto lowered = c.observe(active(90, 8'000), 90);
        CHECK(lowered.changed && lowered.capChanged && !lowered.overloadChanged);
        CHECK(lowered.overloaded && lowered.fpsCap == 0 && lowered.effectiveFps == 90);
        CHECK(c.applyFps(144) == 144 && c.applyFps(90) == 90);
        for (int i = 0; i < 2; ++i) {
            const auto u = c.observe(active(90, 8'000), 90);
            CHECK(!u.changed && u.overloaded && u.fpsCap == 0);
        }
        const auto cleared = c.observe(active(90, 8'000), 90);
        CHECK(cleared.changed && cleared.overloadChanged && !cleared.overloaded && cleared.fpsCap == 0);
        CHECK(!c.observe(active(144, 60'000), 144).changed);
        CHECK(!c.observe(active(144, 60'000), 144).changed);
        const auto again = c.observe(active(144, 60'000), 144);
        CHECK(again.changed && again.overloaded && again.fpsCap == 120);
    }

    // Session/encoder lifecycle reset clears the cap and in-progress streaks.
    {
        HostEncodeOverloadController c(cfg);
        for (int i = 0; i < 3; ++i)
            c.observe(active(144, 60'000), 144);
        CHECK(c.overloaded() && c.fpsCap() == 120);
        c.reset();
        CHECK(!c.overloaded() && c.fpsCap() == 0 && c.applyFps(144) == 144);
        CHECK(!c.observe(active(144, 60'000), 144).changed);
        CHECK(!c.observe(active(144, 60'000), 144).changed);
        const auto again = c.observe(active(144, 60'000), 144);
        CHECK(again.changed && again.overloaded && again.fpsCap == 120);
    }
}

// ---------------------------------------------------------------------------
// Reliable layer: fragment loss, reordering and duplication must all still
// deliver the complete message exactly once.
// ---------------------------------------------------------------------------

struct Wire {
    // Captured fragments in flight; tests drop/reorder/duplicate at will.
    struct Frag {
        uint32_t id;
        uint16_t idx, count;
        std::vector<uint8_t> payload;
    };
    std::vector<Frag> frags;

    static void capture(void* self, uint32_t id, uint16_t idx, uint16_t count, std::span<const uint8_t> payload) {
        auto* w = static_cast<Wire*>(self);
        w->frags.push_back({id, idx, count, std::vector<uint8_t>(payload.begin(), payload.end())});
    }
};

static void drainTx(ReliableTx& tx, Wire& wire, uint64_t now) {
    tx.poll(now, 0, [&](uint32_t id, uint16_t idx, uint16_t count, std::span<const uint8_t> payload) {
        Wire::capture(&wire, id, idx, count, payload);
        return true;
    });
}

static void testReliableSimpleRoundTrip() {
    ReliableTx tx;
    ReliableRx rx;
    std::vector<uint8_t> msg(3000);
    for (size_t i = 0; i < msg.size(); ++i)
        msg[i] = static_cast<uint8_t>(i * 7 + 1);
    CHECK(tx.queue(msg));
    Wire wire;
    drainTx(tx, wire, 0);
    CHECK(wire.frags.size() == 4);  // 3000 bytes / 960 -> 4 fragments

    std::optional<std::vector<uint8_t>> complete;
    for (const auto& f : wire.frags) {
        auto got = rx.onChunk(f.id, f.idx, f.count, f.payload, 0);
        if (got)
            complete = std::move(got);
    }
    CHECK(complete.has_value());
    CHECK(complete && *complete == msg);
    // Full bitmap ack frees the sender state.
    tx.onAck(wire.frags[0].id, ~0ull);
    CHECK(tx.inFlight() == 0);
}

static void testReliableLossReorderDuplicate() {
    ReliableTx tx;
    ReliableRx rx;
    std::vector<uint8_t> msg(5000, 0xAB);
    CHECK(tx.queue(msg));
    Wire wire;
    drainTx(tx, wire, 0);
    CHECK(wire.frags.size() == 6);

    std::optional<std::vector<uint8_t>> complete;
    auto feed = [&](const Wire::Frag& f) {
        if (auto got = rx.onChunk(f.id, f.idx, f.count, f.payload, 0))
            complete = std::move(got);
    };
    // Drop fragment 2, reverse the order, duplicate fragment 0.
    feed(wire.frags[5]);
    feed(wire.frags[4]);
    feed(wire.frags[3]);
    feed(wire.frags[1]);
    feed(wire.frags[0]);
    feed(wire.frags[0]);
    CHECK(!complete.has_value());

    // Bitmap reflects exactly what arrived.
    const uint64_t mask = rx.ackMask(wire.frags[0].id);
    CHECK((mask & (1ull << 2)) == 0);
    CHECK((mask & (1ull << 0)) != 0);

    // Sender retransmits what the ack says is missing; feeding fragment 2 completes it.
    tx.onAck(wire.frags[0].id, mask);
    Wire wire2;
    drainTx(tx, wire2, 1'000'000);
    CHECK(wire2.frags.size() == 1);
    CHECK(wire2.frags[0].idx == 2);
    feed(wire2.frags[0]);
    CHECK(complete.has_value());
    CHECK(complete && *complete == msg);

    // A duplicate of the completed message must not deliver twice.
    auto dupe = rx.onChunk(wire.frags[0].id, wire.frags[0].idx, wire.frags[0].count, wire.frags[0].payload, 0);
    CHECK(!dupe.has_value());
    // ...but its ack mask is still complete so retransmissions stop.
    CHECK(rx.ackMask(wire.frags[0].id) == ((1ull << 6) - 1));
}

static void testMediaInfoReliableOrder() {
    MediaInfoOrder order;
    MediaInfoMsg open{};
    open.policyOptions = 7;
    MediaInfoMsg blocked{};
    blocked.policyOptions = 7 | kMediaVirtualDisplayBlocked;
    // Two MediaInfo updates complete before the SessionOpen reply (id 5):
    // only the newest one survives into the new epoch; an older completion
    // after it must not overwrite the policy.
    CHECK(order.stage(6, open));
    CHECK(!order.stage(5, blocked));
    CHECK(order.stage(8, blocked));
    auto activation = order.beginEpoch(5);
    CHECK(activation.has_value() && activation->policyOptions == blocked.policyOptions);
    CHECK(order.policyOptions() == blocked.policyOptions);
    bool changed = true;
    CHECK(!order.accept(7, open, changed));  // older in-flight MediaInfo
    CHECK(!changed && order.policyOptions() == blocked.policyOptions);
    CHECK(order.accept(9, open, changed));
    CHECK(changed && order.policyOptions() == open.policyOptions);
    CHECK(!order.accept(9, blocked, changed));  // duplicate completion ignored
    CHECK(!changed && order.policyOptions() == open.policyOptions);

    // A staged MediaInfo at or below the SessionOpen reply belongs to the old
    // epoch and is dropped; the next update starts strictly above the reply id.
    MediaInfoOrder nextEpoch;
    CHECK(nextEpoch.stage(4, blocked));
    CHECK(!nextEpoch.beginEpoch(5).has_value());
    CHECK(nextEpoch.policyOptions() == 0);
    CHECK(!nextEpoch.accept(5, blocked, changed));
    CHECK(nextEpoch.accept(6, blocked, changed));
    CHECK(changed && nextEpoch.policyOptions() == blocked.policyOptions);
}

static void testReliableCaps() {
    ReliableTx tx;
    std::vector<uint8_t> tooBig(kReliableMaxMessage + 1, 1);
    CHECK(!tx.queue(tooBig));
    std::vector<uint8_t> empty;
    CHECK(!tx.queue(empty));
    std::vector<uint8_t> ok(100, 1);
    for (int i = 0; i < 8; ++i)
        CHECK(tx.queue(ok));
    CHECK(!tx.queue(ok));  // in-flight cap reached

    ReliableTx tagged;
    std::vector<uint8_t> clipboard{1, 2, 3};
    std::vector<uint8_t> file{2, 4, 5};
    CHECK(tagged.queue(clipboard));
    CHECK(tagged.queue(file));
    tagged.discardPayloadTag(1);
    CHECK(tagged.inFlight() == 1);
    Wire wire;
    drainTx(tagged, wire, 0);
    CHECK(wire.frags.size() == 1);
    CHECK(wire.frags[0].payload == std::vector<uint8_t>({2, 4, 5}));
}

static void testReliableTcpBackpressureRetry() {
    ReliableTx tx;
    std::vector<uint8_t> msg(1000, 7);  // two fragments
    CHECK(tx.queue(msg));
    int attempts = 0;
    int emitted = 0;
    const auto emit = [&](uint32_t, uint16_t, uint16_t, std::span<const uint8_t>) {
        ++attempts;
        if (attempts == 1)
            return false;  // simulate a full TCP control queue
        ++emitted;
        return true;
    };
    tx.poll(1'000, 0, emit, false);
    CHECK(attempts == 2 && emitted == 1);  // fragment 0 rejected, fragment 1 accepted
    tx.poll(51'000, 0, emit, false);       // retry just the rejected fragment
    CHECK(attempts == 3 && emitted == 2);
    tx.poll(2'000'000, 0, emit, false);    // both marked sent: no duplicate TCP write
    CHECK(attempts == 3 && emitted == 2);
}

static void testReliableRxBounds() {
    ReliableRx rx;
    std::vector<uint8_t> oversize(kReliableFragPayload + 1, 1);
    CHECK(!rx.onChunk(42, 0, 1, oversize, 0));
    CHECK(rx.ackMask(42) == 0);

    std::vector<uint8_t> shortNonFinal(100, 2);
    CHECK(!rx.onChunk(43, 0, 2, shortNonFinal, 0));
    CHECK(rx.ackMask(43) == 0);

    std::vector<uint8_t> full(kReliableFragPayload, 3);
    std::vector<uint8_t> tail(10, 4);
    CHECK(!rx.onChunk(44, 0, 2, full, 0));
    auto complete = rx.onChunk(44, 1, 2, tail, 0);
    CHECK(complete.has_value());
    CHECK(complete && complete->size() == kReliableFragPayload + 10);
    CHECK(rx.ackMask(44) == 3);
}

static void testReliableRxIncomingCap() {
    ReliableRx rx;
    const std::vector<uint8_t> full(kReliableFragPayload, 9);
    const std::vector<uint8_t> tail(10, 10);
    for (uint32_t i = 0; i < kReliableMaxIncoming; ++i) {
        CHECK(!rx.onChunk(100 + i, 0, 2, full, 0));
        CHECK(rx.ackMask(100 + i) == 1);
    }
    // A new id at the cap is refused instead of reserving another message
    // buffer; its ack mask stays empty so the sender retries.
    CHECK(!rx.onChunk(999, 0, 2, full, 0));
    CHECK(rx.ackMask(999) == 0);
    // The refusal is not permanent: sweeping the stalled entries frees room.
    rx.sweep(11'000'000);
    CHECK(!rx.onChunk(999, 0, 2, full, 11'000'000));
    const auto done = rx.onChunk(999, 1, 2, tail, 11'000'000);
    CHECK(done.has_value());
    CHECK(done && done->size() == kReliableFragPayload + tail.size());
}

static void testNackParsing() {
    Nack in;
    in.frameId = 0x01020304;
    in.fragCount = 10;  // two bitmap bytes
    const uint8_t bits[2] = {0xAA, 0x03};
    in.bitmap = {bits, sizeof(bits)};
    uint8_t buf[64];
    ByteWriter w(buf);
    write(w, in);
    CHECK(w.ok() && w.size() == 1 + 4 + 2 + 2);
    ByteReader r({buf, w.size()});
    CHECK(r.get<uint8_t>() == static_cast<uint8_t>(ControlType::Nack));
    const Nack out = readNack(r);
    CHECK(r.ok());
    CHECK(out.frameId == in.frameId && out.fragCount == in.fragCount);
    CHECK(out.bitmap.size() == 2 && out.bitmap[0] == 0xAA && out.bitmap[1] == 0x03);

    // A bitmap shorter than fragCount needs fails the reader instead of
    // yielding an empty Nack that the caller silently ignores.
    ByteReader shortBitmap({buf, w.size() - 1});
    shortBitmap.get<uint8_t>();
    readNack(shortBitmap);
    CHECK(!shortBitmap.ok());

    // fragCount 0 has no bitmap on the wire and is malformed too.
    uint8_t zero[8];
    ByteWriter wz(zero);
    wz.put(static_cast<uint8_t>(ControlType::Nack));
    wz.put<uint32_t>(1);
    wz.put<uint16_t>(0);
    ByteReader rz({zero, wz.size()});
    rz.get<uint8_t>();
    readNack(rz);
    CHECK(!rz.ok());
}

static void testIdentitySignVerify() {
    uint8_t pk[32], sk[64];
    CHECK(generateIdentityKeyPair(pk, sk));
    const char* msg = "handshake transcript";
    uint8_t sig[64];
    CHECK(identitySign(sig, {reinterpret_cast<const uint8_t*>(msg), strlen(msg)}, sk));
    CHECK(identityVerify(sig, {reinterpret_cast<const uint8_t*>(msg), strlen(msg)}, pk));
    // Wrong message, wrong key, corrupted signature all fail.
    CHECK(!identityVerify(sig, {reinterpret_cast<const uint8_t*>("handshake transcripx"), strlen(msg)}, pk));
    uint8_t pk2[32], sk2[64];
    CHECK(generateIdentityKeyPair(pk2, sk2));
    CHECK(!identityVerify(sig, {reinterpret_cast<const uint8_t*>(msg), strlen(msg)}, pk2));
    sig[0] ^= 1;
    CHECK(!identityVerify(sig, {reinterpret_cast<const uint8_t*>(msg), strlen(msg)}, pk));
}

// Drives a NatProbe with scripted replies. The probe datagrams produced by
// poll() carry the cookies, so the helper extracts them to craft replies.
struct NatProbeHarness {
    NatProbe probe;
    Endpoint master;
    uint8_t cookieA[4] = {}, cookieB[4] = {};
    Endpoint destA, destB;

    explicit NatProbeHarness(uint64_t t0) {
        master = *Endpoint::resolve("10.0.0.1", relay::kDefaultPort);
        probe.start(master, t0);
        Endpoint dest[2];
        uint8_t out[2][relay::kNatProbeSize];
        CHECK(probe.poll(t0, dest, out) == 2);
        destA = dest[0];
        destB = dest[1];
        std::memcpy(cookieA, out[0] + 5, 4);
        std::memcpy(cookieB, out[1] + 5, 4);
        CHECK(destA.port == master.port);
        CHECK(destB.port == master.port + relay::kNatProbePortOffset);
    }

    void reply(uint8_t cookie[4], const Endpoint& from, uint8_t observedIpByte, uint16_t observedPort) {
        uint8_t ip[4] = {1, 2, 3, observedIpByte};
        uint8_t port[2] = {static_cast<uint8_t>(observedPort >> 8), static_cast<uint8_t>(observedPort & 0xff)};
        uint8_t msg[16];
        const size_t n = relay::writeNatReply(msg, cookie, ip, port);
        CHECK(probe.feed(from, msg, n));
    }
};

static void testForwarderHelloExtension() {
    namespace relay = remoteflash::relay;
    CHECK(relay::kForwarderHelloExtMinSize == 87);
    CHECK(relay::kForwarderHelloExtMaxSize == 119);
    uint8_t msg[relay::kForwarderHelloExtMaxSize];
    std::memset(msg, 0xee, sizeof(msg));
    const uint8_t port[2] = {0xba, 0xc3};
    const uint8_t ip[4] = {203, 0, 113, 9};
    CHECK(relay::writeForwarderHello(msg, port, ip) == relay::kForwarderHelloSize);
    CHECK(relay::writeForwarderHelloExt(msg, 0x0102, "sh-1") == 91);
    const uint8_t expected[] = {'T', 'F', 'R', '3', 8, 0xba, 0xc3, 203, 0, 113, 9};
    CHECK(std::memcmp(msg, expected, sizeof(expected)) == 0);
    const uint8_t extension[] = {2, 0x01, 0x02, 4, 's', 'h', '-', '1'};
    CHECK(std::memcmp(msg + relay::kForwarderHelloSize, extension, sizeof(extension)) == 0);
    for (size_t i = 59; i < 91; ++i)
        CHECK(msg[i] == 0);
    CHECK(relay::writeForwarderHelloExt(msg, 7, "bad region") == relay::kForwarderHelloExtMinSize);
    CHECK(msg[54] == 0);
    CHECK(relay::validRegion("") && relay::validRegion("cn-east_1.a"));
    CHECK(!relay::validRegion(std::string(33, 'a')) && !relay::validRegion("é"));
}

static void testNatProbeClassification() {
    constexpr uint64_t t0 = 10'000'000;

    // Symmetric: endpoint-dependent mapping detected as soon as both replies are in.
    {
        NatProbeHarness h(t0);
        h.reply(h.cookieA, h.destA, 4, 5000);
        h.reply(h.cookieB, h.destB, 4, 6000);
        Endpoint dest[2];
        uint8_t out[2][relay::kNatProbeSize];
        h.probe.poll(t0 + 100'000, dest, out);
        CHECK(h.probe.done());
        CHECK(h.probe.type() == NatType::Symmetric);
    }

    // Full cone: same mapping plus the unsolicited copy from the secondary socket.
    {
        NatProbeHarness h(t0);
        Endpoint secondary = *Endpoint::resolve("10.0.0.1", relay::kDefaultPort + relay::kNatProbePortOffset);
        h.reply(h.cookieA, h.destA, 4, 5000);
        h.reply(h.cookieB, h.destB, 4, 5000);
        h.reply(h.cookieA, secondary, 4, 5000);  // the filtering-test copy
        Endpoint dest[2];
        uint8_t out[2][relay::kNatProbeSize];
        h.probe.poll(t0 + 100'000, dest, out);
        CHECK(h.probe.done());
        CHECK(h.probe.type() == NatType::FullCone);
    }

    // Restricted cone: same mapping, no copy, classification waits out the window.
    {
        NatProbeHarness h(t0);
        h.reply(h.cookieA, h.destA, 4, 5000);
        h.reply(h.cookieB, h.destB, 4, 5000);
        Endpoint dest[2];
        uint8_t out[2][relay::kNatProbeSize];
        h.probe.poll(t0 + 1'100'000, dest, out);   // round 2
        h.probe.poll(t0 + 2'200'000, dest, out);   // round 3
        h.probe.poll(t0 + 2'600'000, dest, out);   // window not closed yet
        CHECK(!h.probe.done());
        h.probe.poll(t0 + 4'000'000, dest, out);   // 1.5 s after round 3
        CHECK(h.probe.done());
        CHECK(h.probe.type() == NatType::RestrictedCone);
    }

    // No replies at all: unknown - old master or blocked UDP, never a wrong verdict.
    {
        NatProbeHarness h(t0);
        Endpoint dest[2];
        uint8_t out[2][relay::kNatProbeSize];
        h.probe.poll(t0 + 1'100'000, dest, out);
        h.probe.poll(t0 + 2'200'000, dest, out);
        h.probe.poll(t0 + 4'000'000, dest, out);
        CHECK(h.probe.done());
        CHECK(h.probe.type() == NatType::Unknown);
    }
}

static void testKeyReplySignatureRoundTrip() {
    HandshakeKeyPair clientKeys;
    CHECK(generateHandshakeKeyPair(clientKeys));
    HandshakeCiphertext ciphertext;
    CryptoKey shared;
    CHECK(handshakeEncapsulate(ciphertext, shared, clientKeys.publicKey));
    uint8_t pk[32], sk[64];
    CHECK(generateIdentityKeyPair(pk, sk));
    IdentityKey identity;
    std::memcpy(identity.pk, pk, sizeof(pk));
    std::memcpy(identity.sk, sk, sizeof(sk));
    identity.valid = true;

    KeyReply reply;
    reply.ciphertext = ciphertext;
    reply.clientKeyHash = handshakeKeyHash(clientKeys.publicKey);
    signKeyReply(reply, clientKeys.publicKey, identity);
    CHECK(reply.hasSignature);
    // The reply carries the key that signed it, so a direct connection with no
    // master can show and pin it.
    CHECK(std::memcmp(reply.identityKey.data(), pk, sizeof(pk)) == 0);

    std::array<uint8_t, kKeyReplySignedBodySize> msg{};
    CHECK(writeKeyReplyBody(msg.data(), reply) == kKeyReplySignedBodySize);
    CHECK(std::memcmp(msg.data(), ciphertext.data(), 1120) == 0);
    CHECK(std::memcmp(msg.data() + 1120, reply.clientKeyHash.data(), 32) == 0);
    CHECK(std::memcmp(msg.data() + 1152, pk, 32) == 0);
    CHECK(msg[1184] == 6);
    CHECK(kProtocolVersion == 6);
    CHECK(std::memcmp(msg.data() + 1185, reply.signature.data(), 64) == 0);
    CHECK(!parseKeyReplyBody({msg.data(), msg.size() - 1}));
    const auto copy = parseKeyReplyBody({msg.data(), kKeyReplySignedBodySize});
    CHECK(copy.has_value());
    CHECK(copy->hasSignature);
    CHECK(copy->version == kProtocolVersion);
    CHECK(copy->ciphertext == ciphertext);
    CHECK(copy->clientKeyHash == handshakeKeyHash(clientKeys.publicKey));
    CHECK(copy->identityKey == reply.identityKey);
    CHECK(verifyKeyReply(*copy, clientKeys.publicKey, identity.pk));
    // The signed reply is two slices and its body is larger than a keyed Hello,
    // so the reassembly buffer must cover it.
    {
        HandshakeAssembly asmReply;
        const std::span<const uint8_t> r0{msg.data(), kHandshakeChunkSize};
        const std::span<const uint8_t> r1{msg.data() + kHandshakeChunkSize,
                                          kKeyReplySignedBodySize - kHandshakeChunkSize};
        CHECK(!asmReply.push(0, 2, kKeyReplySignedBodySize, r0).has_value());
        const auto done = asmReply.push(1, 2, kKeyReplySignedBodySize, r1);
        CHECK(done.has_value());
        CHECK(done && parseKeyReplyBody(*done).has_value());
    }
    std::array<uint8_t, 32> wrongKey{};
    wrongKey.fill(0x5a);
    CHECK(!verifyKeyReply(*copy, clientKeys.publicKey, wrongKey.data()));
    // The identity key is part of the signed transcript: swapping it for
    // another key invalidates the signature even if the bytes are otherwise
    // intact.
    KeyReply tampered = *copy;
    tampered.identityKey[0] ^= 0x01;
    CHECK(!verifyKeyReply(tampered, clientKeys.publicKey, tampered.identityKey.data()));
    // The transcript is bound to the Hello key, so a reply lifted onto another
    // handshake does not verify even though the signature itself is genuine.
    HandshakeKeyPair otherKeys;
    CHECK(generateHandshakeKeyPair(otherKeys));
    CHECK(!verifyKeyReply(*copy, otherKeys.publicKey, identity.pk));

    // An unsigned reply is the single-slice shape and parses without a
    // signature.
    KeyReply unsignedReply;
    unsignedReply.ciphertext = ciphertext;
    unsignedReply.clientKeyHash = handshakeKeyHash(clientKeys.publicKey);
    CHECK(writeKeyReplyBody(msg.data(), unsignedReply) == kKeyReplyBodySize);
    const auto copy2 = parseKeyReplyBody({msg.data(), kKeyReplyBodySize});
    CHECK(copy2.has_value());
    CHECK(!copy2->hasSignature);
    CHECK(copy2->version == kProtocolVersion);
    CHECK(!verifyKeyReply(*copy2, clientKeys.publicKey, identity.pk));
}

static void testHelloRoundTrip() {
    Hello in;
    in.flags = kHelloRequestKeyFrame | kHelloHasLastFrame | kHelloHasKey;
    in.lastFrameId = 123456;
    for (size_t i = 0; i < in.publicKey.size(); ++i)
        in.publicKey[i] = static_cast<uint8_t>(i + 1);
    constexpr uint8_t codecCaps = kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444 | kCodecCapHevcChroma444;
    static_assert(codecCaps == 0x1B);
    in.codecCaps = codecCaps;
    in.natType = 3;
    in.version = kProtocolVersion;

    std::array<uint8_t, kHelloFullSize> body{};
    CHECK(writeHelloBody(body.data(), in) == kHelloFullSize);
    const auto parsed = parseHelloBody({body.data(), kHelloFullSize});
    CHECK(parsed.has_value());
    CHECK(parsed->flags == in.flags);
    CHECK(parsed->lastFrameId == in.lastFrameId);
    CHECK(parsed->publicKey == in.publicKey);
    CHECK(parsed->codecCaps == in.codecCaps);
    CHECK(parsed->natType == in.natType);
    CHECK(parsed->version == kProtocolVersion);

    // The handshake messages do not fit one datagram: they take exactly two
    // slices, each inside the budget.
    CHECK(handshakePartCount(kHelloFullSize) == 2);
    CHECK(kHandshakePartDatagramSize <= kMaxDatagram);
    CHECK(kHandshakeChunkSize < kHelloFullSize);
    uint8_t sent = 0;
    sendHandshakeParts(ControlType::Hello, {body.data(), kHelloFullSize}, [&](const HandshakePart& part) {
        CHECK(part.type == ControlType::Hello);
        CHECK(part.index == sent++);
        CHECK(part.count == 2);
        CHECK(part.body.size() == handshakeSliceLength(part.index, kHelloFullSize));
        CHECK(part.body.data() == body.data() + part.index * kHandshakeChunkSize);
    });
    CHECK(sent == 2);
    // Pin the wire sizes: an accidental change here is a protocol break.
    CHECK(kMaxDatagram == 1200);
    CHECK(kHelloFullSize == 1224);
    CHECK(kHelloMetaSize == 8);
    CHECK(kHandshakePartDatagramSize == 1200);
    CHECK(kKeyReplyBodySize == 1185);
    CHECK(kKeyReplySignedBodySize == 1249);
    CHECK(kHandshakeChunkSize == 1185);
    // The sender and the receiver agree on each slice; the second slice of a
    // keyed Hello is shorter than a full datagram, so a receiver must not
    // insist on one fixed datagram size.
    CHECK(handshakeSliceLength(0, kHelloFullSize) == kHandshakeChunkSize);
    CHECK(handshakeSliceLength(1, kHelloFullSize) == kHelloFullSize - kHandshakeChunkSize);
    CHECK(handshakeSliceLength(0, kKeyReplySignedBodySize) == kHandshakeChunkSize);
    CHECK(handshakeSliceLength(1, kKeyReplySignedBodySize) == kKeyReplySignedBodySize - kHandshakeChunkSize);
    CHECK(handshakeSliceLength(2, kKeyReplySignedBodySize) == 0);
    CHECK(handshakePartCount(kHelloFullSize) == 2);
    CHECK(handshakePartCount(kHelloMetaSize) == 1);
    CHECK(handshakePartCount(kKeyReplyBodySize) == 1);
    CHECK(handshakePartCount(kKeyReplySignedBodySize) == 2);

    // A steady-state Hello drops the key and fits one small record.
    Hello meta = in;
    meta.flags = kHelloHasLastFrame;
    std::array<uint8_t, kHelloFullSize> metaBody{};
    CHECK(writeHelloBody(metaBody.data(), meta) == kHelloMetaSize);
    CHECK(helloSize(meta) == kHelloMetaSize);
    const auto metaOut = parseHelloBody({metaBody.data(), kHelloMetaSize});
    CHECK(metaOut.has_value() && !(metaOut->flags & kHelloHasKey));

    // A keyed Hello's fixed byte layout.
    Hello keyed = in;
    keyed.lastFrameId = 0x01020304;
    std::array<uint8_t, kHelloFullSize> keyedBody{};
    CHECK(writeHelloBody(keyedBody.data(), keyed) == keyedBody.size());
    const uint8_t prefix[] = {in.flags, 4, 3, 2, 1};
    const uint8_t suffix[] = {0x1B, 3, 6};
    CHECK(std::memcmp(keyedBody.data(), prefix, sizeof(prefix)) == 0);
    CHECK(std::memcmp(keyedBody.data() + 5, keyed.publicKey.data(), 1216) == 0);
    CHECK(std::memcmp(keyedBody.data() + 1221, suffix, sizeof(suffix)) == 0);
    const auto keyedParsed = parseHelloBody(keyedBody);
    CHECK(keyedParsed && keyedParsed->version == kProtocolVersion && keyedParsed->publicKey == keyed.publicKey);

    // Per-codec 4:4:4 flags share the same single codecCaps byte: the wire
    // size does not grow and the per-codec mask round-trips.
    Hello modern = in;
    modern.codecCaps = kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444;
    std::array<uint8_t, kHelloFullSize> modernBody{};
    CHECK(writeHelloBody(modernBody.data(), modern) == kHelloFullSize);
    CHECK(modernBody[1221] == modern.codecCaps);
    const auto modernParsed = parseHelloBody(modernBody);
    CHECK(modernParsed && modernParsed->codecCaps == modern.codecCaps && modernParsed->publicKey == modern.publicKey);

    // The size decides whether a key is present; a disagreeing flag is
    // malformed, never a silently truncated key.
    CHECK(!parseHelloBody({body.data(), kHelloMetaSize}).has_value());
    CHECK(!parseHelloBody({metaBody.data(), kHelloFullSize}).has_value());

    const std::span<const uint8_t> p0{body.data(), kHandshakeChunkSize};
    const std::span<const uint8_t> p1{body.data() + kHandshakeChunkSize, kHelloFullSize - kHandshakeChunkSize};

    // Out-of-order slices still assemble.
    HandshakeAssembly ordered;
    CHECK(!ordered.push(0, 2, kHelloFullSize, p0).has_value());
    const auto done = ordered.push(1, 2, kHelloFullSize, p1);
    CHECK(done.has_value());
    const auto doneBody = done ? parseHelloBody(*done) : std::nullopt;
    CHECK(doneBody.has_value() && doneBody->publicKey == in.publicKey && doneBody->lastFrameId == in.lastFrameId);
    HandshakeAssembly reordered;
    CHECK(!reordered.push(1, 2, kHelloFullSize, p1).has_value());
    CHECK(reordered.push(0, 2, kHelloFullSize, p0).has_value());

    // A new round starting before the old one finished drops the stale half
    // instead of mixing two keys into one message.
    HandshakeAssembly restarted;
    CHECK(!restarted.push(0, 2, kHelloFullSize, p0).has_value());
    Hello other = in;
    other.publicKey[0] ^= 0xff;
    std::array<uint8_t, kHelloFullSize> otherBody{};
    CHECK(writeHelloBody(otherBody.data(), other) == kHelloFullSize);
    CHECK(!restarted.push(0, 2, kHelloFullSize, {otherBody.data(), kHandshakeChunkSize}).has_value());
    const auto restartedDone = restarted.push(
        1, 2, kHelloFullSize, {otherBody.data() + kHandshakeChunkSize, kHelloFullSize - kHandshakeChunkSize});
    const auto restartedBody = restartedDone ? parseHelloBody(*restartedDone) : std::nullopt;
    CHECK(restartedBody.has_value() && restartedBody->publicKey == other.publicKey);

    // A short slice or a bogus part count never produces a message.
    HandshakeAssembly rejected;
    CHECK(!rejected.push(1, 2, kHelloFullSize, {p1.data(), p1.size() - 1}).has_value());
    CHECK(!rejected.push(0, 9, kHelloFullSize, p0).has_value());
    CHECK(!rejected.push(2, 2, kHelloFullSize, p1).has_value());

    // The steady-state Hello is a single slice.
    HandshakeAssembly single;
    const auto singleDone = single.push(0, 1, kHelloMetaSize, {metaBody.data(), kHelloMetaSize});
    CHECK(singleDone.has_value());
    CHECK(singleDone ? parseHelloBody(*singleDone).has_value() : false);
}

static void testKnownHosts() {
    std::array<uint8_t, 32> a{}, b{};
    a[0] = 1;
    b[0] = 2;
    std::optional<std::array<uint8_t, 32>> expected;

    CHECK(decideHostKey(std::nullopt, std::nullopt, expected) == HostKeyDecision::Unverified);
    CHECK(!expected);
    CHECK(decideHostKey(std::nullopt, a, expected) == HostKeyDecision::Verify);
    CHECK(expected && *expected == a);
    CHECK(decideHostKey(a, std::nullopt, expected) == HostKeyDecision::Verify);
    CHECK(expected && *expected == a);
    CHECK(decideHostKey(a, b, expected) == HostKeyDecision::Refuse);

    const auto path = (std::filesystem::temp_directory_path() / "remoteflash_known_hosts_test").string();
    std::filesystem::remove(path);
    saveHostKeyPin(path, "123456789", a);
    auto loaded = loadHostKeyPin(path, "123456789");
    CHECK(loaded && *loaded == a);
    saveHostKeyPin(path, "123456789", b);
    loaded = loadHostKeyPin(path, "123456789");
    CHECK(loaded && *loaded == b);
    std::ifstream in(path);
    int lines = 0;
    std::string line;
    while (std::getline(in, line))
        ++lines;
    in.close();
    CHECK(lines == 1);
    // Direct-mode pins are keyed by the typed address, not a device id.
    saveHostKeyPin(path, "ip:192.168.1.5:47800", a);
    const auto direct = loadHostKeyPin(path, "ip:192.168.1.5:47800");
    CHECK(direct && *direct == a);
    // The display form is the same key, grouped for reading.
    std::array<uint8_t, 32> fp{};
    for (size_t i = 0; i < fp.size(); ++i)
        fp[i] = static_cast<uint8_t>(i);
    CHECK(formatFingerprint(fp) == "00010203 04050607 08090a0b 0c0d0e0f 10111213 14151617 18191a1b 1c1d1e1f");
    std::filesystem::remove(path);
}

static void testAuthLimiter() {
    AuthLimiter limiter;
    constexpr uint32_t ip = 0x7f000001;
    constexpr uint64_t t0 = 1'000'000;
    for (int i = 0; i < 4; ++i) {
        CHECK(limiter.onFailure(ip, t0 + i) == 0);
        CHECK(!limiter.blocked(ip, t0 + i + 1));
    }
    CHECK(limiter.onFailure(ip, t0 + 10) == 1);
    CHECK(limiter.blocked(ip, t0 + 999'999));
    CHECK(!limiter.blocked(ip, t0 + 1'000'010));

    uint32_t seen[8] = {};
    for (int i = 5; i < 35; ++i) {
        const uint32_t secs = limiter.onFailure(ip, t0 + 2'000'000 + i);
        if (i == 5)
            seen[0] = secs;
        if (i == 9)
            seen[1] = secs;
        if (i == 14)
            seen[2] = secs;
        if (i == 19)
            seen[3] = secs;
        if (i == 24)
            seen[4] = secs;
        if (i == 29)
            seen[5] = secs;
        if (i == 34)
            seen[6] = secs;
    }
    CHECK(seen[0] == 1 && seen[1] == 2 && seen[2] == 4 && seen[3] == 8);
    CHECK(seen[4] == 16 && seen[5] == 30 && seen[6] == 30);

    limiter.onSuccess(ip);
    CHECK(!limiter.blocked(ip, t0 + 3'000'000));
    CHECK(limiter.onFailure(ip, t0 + 3'000'001) == 0);

    AuthLimiter decay;
    for (int i = 0; i < 4; ++i)
        CHECK(decay.onFailure(ip, t0 + i) == 0);
    CHECK(decay.onFailure(ip, t0 + 10ull * 60 * 1'000'000 + 10) == 0);
    CHECK(!decay.blocked(ip, t0 + 10ull * 60 * 1'000'000 + 11));

    AuthLimiter other;
    for (int i = 0; i < 5; ++i)
        other.onFailure(ip, t0 + i);
    CHECK(other.blocked(ip, t0 + 10));
    CHECK(!other.blocked(ip + 1, t0 + 10));

    AuthLimiter evict;
    constexpr uint32_t oldestIp = 1000;
    for (int i = 0; i < 4; ++i)
        CHECK(evict.onFailure(oldestIp, t0 + i) == 0);
    for (uint32_t x = 1; x <= 255; ++x)
        CHECK(evict.onFailure(1000 + x, t0 + 1'000'000 + x) == 0);
    CHECK(evict.onFailure(2000, t0 + 2'000'000) == 0);  // insert #257 evicts oldestIp
    CHECK(evict.onFailure(oldestIp, t0 + 3'000'000) == 0);  // would block if its 4 failures survived
    CHECK(!evict.blocked(oldestIp, t0 + 3'000'001));

    AuthLimiter hello;
    for (int i = 0; i < 10; ++i)
        CHECK(hello.allowHello(ip, t0 + i));
    CHECK(!hello.allowHello(ip, t0 + 10));
    CHECK(hello.allowHello(ip, t0 + 1'000'000));
    CHECK(hello.allowHello(ip + 1, t0 + 1'000'000));

    AuthLimiter blockedHello;
    for (int i = 0; i < 5; ++i)
        blockedHello.onFailure(ip, t0 + i);
    CHECK(!blockedHello.allowHello(ip, t0 + 10));
    CHECK(blockedHello.allowHello(ip, t0 + 1'000'010));
}

// ---------------------------------------------------------------------------
// v3: TCP record framing
// ---------------------------------------------------------------------------

static void testRecordFraming() {
    // writeRecordFramed round-trips through the decoder.
    const auto body = makeData(300, 5);
    uint8_t framed[kMaxRecordFramedSize];
    const size_t fn = writeRecordFramed(framed, body);
    CHECK(fn == 2 + body.size());
    CHECK(framed[0] == 0x2c && framed[1] == 0x01);  // 300 little-endian
    CHECK(writeRecordFramed(framed, {}) == 0);
    const auto oversize = makeData(kMaxRecordSize + 1, 1);
    CHECK(writeRecordFramed(framed, oversize) == 0);
    uint8_t tiny[4];
    CHECK(writeRecordFramed(tiny, body) == 0);  // does not fit

    // Multiple records glued into one read.
    std::vector<uint8_t> stream;
    stream.insert(stream.end(), framed, framed + fn);
    stream.insert(stream.end(), framed, framed + fn);
    stream.insert(stream.end(), framed, framed + 10);  // partial trailer
    std::vector<std::vector<uint8_t>> got;
    RecordFrameDecoder dec;
    CHECK(
        dec.feed(stream.data(), stream.size(), [&](const uint8_t* rec, size_t n) { got.emplace_back(rec, rec + n); }));
    CHECK(got.size() == 2);
    CHECK(got[0] == body && got[1] == body);
    CHECK(dec.leftover() == 10);

    // Byte-at-a-time delivery of the same stream yields the same records.
    got.clear();
    RecordFrameDecoder dec2;
    for (const uint8_t b : stream) {
        CHECK(dec2.feed(&b, 1, [&](const uint8_t* rec, size_t n) { got.emplace_back(rec, rec + n); }));
    }
    CHECK(got.size() == 2 && got[0] == body);

    // Illegal lengths are fatal.
    const uint8_t zeroLen[2] = {0, 0};
    RecordFrameDecoder dec3;
    CHECK(!dec3.feed(zeroLen, 2, [](const uint8_t*, size_t) {}));
    const uint8_t bigLen[2] = {0x2d, 0x08};  // 2093 > 1200
    RecordFrameDecoder dec4;
    CHECK(!dec4.feed(bigLen, 2, [](const uint8_t*, size_t) {}));
}

// ---------------------------------------------------------------------------
// TFR3 infrastructure wire vectors (fixed bytes)
// ---------------------------------------------------------------------------

static void writeLe64(uint8_t* p, uint64_t v) {
    for (int i = 0; i < 8; ++i)
        p[i] = static_cast<uint8_t>(v >> (8 * i));
}

static size_t buildCert(uint8_t* out, const char* id, const uint8_t hostKey[32], const uint8_t tenant[16],
                        const uint8_t sk[64], uint64_t issued, uint64_t expires) {
    out[0] = remoteflash::relay::kDeviceCertType;
    std::memcpy(out + 1, id, remoteflash::relay::kIdSize);
    std::memcpy(out + 1 + 9, hostKey, 32);
    std::memcpy(out + 1 + 9 + 32, tenant, 16);
    writeLe64(out + 1 + 9 + 32 + 16, issued);
    writeLe64(out + 1 + 9 + 32 + 16 + 8, expires);
    unsigned long long sigLen = 0;
    crypto_sign_detached(out + remoteflash::relay::kDeviceCertSignedSize, &sigLen, out,
                         remoteflash::relay::kDeviceCertSignedSize, sk);
    return remoteflash::relay::kDeviceCertSize;
}

static void testTfr3Wire() {
    // Query device 123456789 framed for TCP:
    // 0e 00 | 'TFR3' | 03 | "123456789"
    uint8_t raw[remoteflash::relay::kLookupIdSize];
    const size_t n = remoteflash::relay::writeLookupId(raw, "123456789");
    CHECK(n == 14);
    uint8_t framed[64];
    const size_t fn = writeRecordFramed(framed, {raw, n});
    const uint8_t expect[] = {0x0e, 0x00, 'T', 'F', 'R', '3', 0x03, '1', '2', '3', '4', '5', '6', '7', '8', '9'};
    CHECK(fn == sizeof(expect));
    CHECK(std::memcmp(framed, expect, fn) == 0);

    // Fixed-size v3 control shapes.
    CHECK(remoteflash::relay::kRegisterSize == 46);   // header + id + mandatory identity key
    CHECK(remoteflash::relay::kLookupReplyOkSize == 60);
    CHECK(remoteflash::relay::kLookupReplyOkMacSize == 92);
    CHECK(remoteflash::relay::kPairOfferSize == 27);
    CHECK(remoteflash::relay::kPairOfferMacSize == 59);
    CHECK(remoteflash::relay::kBindSize == 21);
    CHECK(remoteflash::relay::kBindMacSize == 53);
    CHECK(remoteflash::relay::kDeviceCertSize == 138);
    CHECK(remoteflash::relay::kMagic[3] == '3');

    uint8_t reg[256];
    std::array<uint8_t, 32> key{};
    key[31] = 0xAB;
    CHECK(remoteflash::relay::writeRegister(reg, "123456789", key.data()) == 46);
    CHECK(std::memcmp(reg, "TFR3", 4) == 0 && reg[4] == 1);
    CHECK(reg[5 + 9 + 31] == 0xAB);

    uint8_t reply[160];
    std::array<uint8_t, 16> token{};
    token[0] = 0x11;
    std::array<uint8_t, 32> mac{};
    mac[0] = 0x22;
    const uint8_t fwdIp[4] = {203, 0, 113, 7};
    const uint8_t fwdPort[2] = {0xB8, 0x23};
    CHECK(remoteflash::relay::writeLookupReplyOk(reply, token.data(), fwdIp, fwdPort, key.data()) == 60);
    CHECK(reply[5] == 0);  // status Ok
    CHECK(std::memcmp(reply + 6, token.data(), 16) == 0);
    CHECK(reply[6 + 16 + 4] == 0xB8);
    CHECK(reply[6 + 16 + 6 + 31] == 0xAB);
    CHECK(remoteflash::relay::writeLookupReplyOk(reply, token.data(), fwdIp, fwdPort, key.data(), mac.data()) == 92);
    CHECK(std::memcmp(reply + 6 + 16, mac.data(), 32) == 0);
    CHECK(reply[6 + 16 + 32 + 4] == 0xB8);
    CHECK(remoteflash::relay::writePairOffer(reply, token.data(), fwdIp, fwdPort, mac.data()) == 59);
    CHECK(remoteflash::relay::writeBind(reply, token.data(), mac.data()) == 53);
    remoteflash::relay::Binding binding;
    CHECK(!binding.matches(token.data()));
    binding.assign(token.data(), mac.data());
    CHECK(binding.matches(token.data()));
    binding.send([&](std::span<const uint8_t> record) {
        CHECK(record.size() == 53 && std::memcmp(record.data(), reply, record.size()) == 0);
    });
    binding.assign(token.data(), nullptr);
    CHECK(remoteflash::relay::writeBind(reply, token.data()) == 21);
    binding.send([&](std::span<const uint8_t> record) {
        CHECK(record.size() == 21 && std::memcmp(record.data(), reply, record.size()) == 0);
    });

    // The endpoint readers decode exactly those wire forms; the host and client
    // both use them instead of re-parsing by hand.
    remoteflash::relay::LookupReplyView lookup;
    CHECK(remoteflash::relay::writeLookupReplyOk(reply, token.data(), fwdIp, fwdPort, key.data(), mac.data()) == 92);
    CHECK(remoteflash::relay::readLookupReply(reply, 92, lookup));
    CHECK(lookup.status == remoteflash::relay::Status::Ok);
    CHECK(lookup.token && std::memcmp(lookup.token, token.data(), token.size()) == 0);
    CHECK(lookup.tokenMac && std::memcmp(lookup.tokenMac, mac.data(), mac.size()) == 0);
    CHECK(lookup.hostKey && lookup.hostKey[31] == 0xAB);
    Endpoint fwdEp = endpointFromWire(lookup.fwdIpNbo, lookup.fwdPortNbo);
    CHECK(fwdEp.port == 0xB823);
    uint8_t ipBack[4];
    std::memcpy(ipBack, &fwdEp.ip, 4);
    CHECK(std::memcmp(ipBack, fwdIp, 4) == 0);

    // Failure form: status only, no pairing payload.
    CHECK(remoteflash::relay::writeLookupReply(reply, remoteflash::relay::Status::NotFound) ==
          remoteflash::relay::kLookupReplySize);
    CHECK(remoteflash::relay::readLookupReply(reply, remoteflash::relay::kLookupReplySize, lookup));
    CHECK(lookup.status == remoteflash::relay::Status::NotFound);
    CHECK(!lookup.token && !lookup.tokenMac && !lookup.hostKey);

    remoteflash::relay::PairOfferView offer;
    CHECK(remoteflash::relay::writePairOffer(reply, token.data(), fwdIp, fwdPort, mac.data()) == 59);
    CHECK(remoteflash::relay::readPairOffer(reply, 59, offer));
    CHECK(offer.token && std::memcmp(offer.token, token.data(), token.size()) == 0);
    CHECK(offer.tokenMac && std::memcmp(offer.tokenMac, mac.data(), mac.size()) == 0);
    CHECK(endpointFromWire(offer.fwdIpNbo, offer.fwdPortNbo).port == 0xB823);
    CHECK(!remoteflash::relay::readPairOffer(reply, 26, offer));  // truncated

    remoteflash::relay::PeerInfoView peer;
    CHECK(remoteflash::relay::writePeerInfo(reply, fwdIp, fwdPort) == remoteflash::relay::kPeerInfoSize);
    CHECK(remoteflash::relay::readPeerInfo(reply, remoteflash::relay::kPeerInfoSize, peer));
    fwdEp = endpointFromWire(peer.ipNbo, peer.portNbo);
    CHECK(fwdEp.port == 0xB823);
    std::memcpy(ipBack, &fwdEp.ip, 4);
    CHECK(std::memcmp(ipBack, fwdIp, 4) == 0);

    // Access-key trailer: HMAC over the message, trailer header and nonce.
    const std::string secret = "deployment-secret";
    size_t rn = remoteflash::relay::appendAccessKeyAuth(reg, 46, secret);
    CHECK(rn == 46 + 59);
    remoteflash::relay::AuthInfo auth;
    CHECK(remoteflash::relay::verifyAuth(reg, rn, 46, secret, nullptr, auth));
    CHECK(auth.mode == remoteflash::relay::AuthMode::AccessKey);
    CHECK(!remoteflash::relay::verifyAuth(reg, rn, 46, "wrong", nullptr, auth));
    reg[20] ^= 1;
    CHECK(!remoteflash::relay::verifyAuth(reg, rn, 46, secret, nullptr, auth));
    CHECK(remoteflash::relay::verifyAuth(reg, 46, 46, secret, nullptr, auth));  // open form still accepted

    // Account trailer: the payload carries its own ed25519 signature.
    uint8_t accountPk[32];
    uint8_t accountSk[64];
    CHECK(crypto_sign_keypair(accountPk, accountSk) == 0);
    uint8_t tenant[16];
    for (int i = 0; i < 16; ++i)
        tenant[i] = static_cast<uint8_t>(i);
    uint8_t cert[remoteflash::relay::kDeviceCertSize];
    const uint64_t now = remoteflash::relay::authNowSec();
    CHECK(buildCert(cert, "123456789", key.data(), tenant, accountSk, now, now + 3600) ==
          remoteflash::relay::kDeviceCertSize);
    rn = remoteflash::relay::writeRegister(reg, "123456789", key.data());
    rn = remoteflash::relay::appendAccountAuth(reg, rn, cert, sizeof(cert));
    CHECK(remoteflash::relay::verifyAuth(reg, rn, 46, "", accountPk, auth));
    CHECK(auth.mode == remoteflash::relay::AuthMode::Account);
    remoteflash::relay::DeviceCertFields certFields;
    CHECK(remoteflash::relay::decodeDeviceCert(auth.payload, auth.payloadLen, certFields) == sizeof(cert));
    CHECK(std::memcmp(certFields.deviceId, "123456789", 9) == 0);
    CHECK(cert[0] == 2 && certFields.notAfter == now + 3600);
    CHECK(rn == 195 && relay::kDeviceCertSignedSize == 74);
    cert[10] ^= 1;
    reg[46 + remoteflash::relay::kAuthHeaderSize + 10] ^= 1;
    CHECK(!remoteflash::relay::verifyAuth(reg, rn, 46, "", accountPk, auth));

    // A device certificate is the only account payload this wire accepts: any
    // other type byte is refused.
    cert[0] = 1;
    CHECK(remoteflash::relay::decodeDeviceCert(cert, sizeof(cert), certFields) == 0);

    // Relay token MAC.
    uint8_t tokenMac[32];
    remoteflash::relay::buildTokenMac(tokenMac, token.data(), secret);
    CHECK(remoteflash::relay::verifyTokenMac(token.data(), tokenMac, secret));
    tokenMac[0] ^= 1;
    CHECK(!remoteflash::relay::verifyTokenMac(token.data(), tokenMac, secret));

    const auto* fixedToken = reinterpret_cast<const uint8_t*>("0123456789abcdef");
    relay::buildCreditTokenMac(tokenMac, fixedToken, "secret");
    char hex[65];
    sodium_bin2hex(hex, sizeof(hex), tokenMac, sizeof(tokenMac));
    CHECK(std::string_view(hex) == "72ce6d2979a6ad18510d7564e9a59bbb9e7920fa8241d186585c78e9793bad5f");
    CHECK(relay::verifyCreditTokenMac(fixedToken, tokenMac, "secret"));
    CHECK(!relay::verifyCreditTokenMac(fixedToken, tokenMac, ""));
    CHECK(!relay::verifyTokenMac(fixedToken, tokenMac, "secret"));
    relay::buildTokenMac(tokenMac, fixedToken, "secret");
    CHECK(!relay::verifyCreditTokenMac(fixedToken, tokenMac, "secret"));
}

// ---------------------------------------------------------------------------
// v3: session application messages (reliable layer bodies)
// ---------------------------------------------------------------------------

static void testV3AppMessages() {
    // Large enough for any reliable application message these cases build.
    uint8_t msg[1024];
    size_t n = buildSessionOpen(msg, 1, 0, 0x1122334455667788ull);
    const uint8_t expectOpen[] = {0x01, 0x01, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00,
                                  0x88, 0x77, 0x66, 0x55, 0x44, 0x33, 0x22, 0x11};
    CHECK(n == 1 + kSessionOpenBodySize);
    CHECK(std::memcmp(msg, expectOpen, n) == 0);
    n = buildAllowUpdate(msg, 2, 1);
    const uint8_t expectUpdate[] = {0x02, 0x02, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00, 0x00, 0x00};
    CHECK(n == 13);
    CHECK(std::memcmp(msg, expectUpdate, n) == 0);
    AllowUpdateMsg upd;
    CHECK(parseAllowUpdate({msg, n}, upd));
    CHECK(upd.revision == 2 && upd.allow == 1);
    CHECK(std::memcmp(msg, expectUpdate, n) == 0);
    SessionOpenMsg open;
    CHECK(parseSessionOpen({expectOpen, sizeof(expectOpen)}, open));
    CHECK(open.caps == 1 && open.allow == 0 && open.nonce == 0x1122334455667788ull);
    CHECK(!parseSessionOpen({expectOpen, 8}, open));  // wrong length rejected
    CHECK(!parseAllowUpdate({expectUpdate, 12}, upd));

    // SessionConfig with revision and client media requirements.
    SessionConfigMsg cfg{7, 14, 120, static_cast<uint8_t>(Codec::Hevc), kMediaChromaGray};
    n = buildSessionConfig(msg, cfg);
    CHECK(n == 1 + kSessionConfigBodySize);
    SessionConfigMsg cfg2;
    CHECK(parseSessionConfig({msg, n}, cfg2));
    CHECK(cfg2.revision == 7 && cfg2.bitrateCapMbps == 14 && cfg2.fpsCap == 120);
    CHECK(cfg2.codec == static_cast<uint8_t>(Codec::Hevc) && cfg2.chroma == kMediaChromaGray);
    CHECK(!parseSessionConfig({msg, n - 1}, cfg2));

    // MediaInfo fixes the host's ceilings and chroma bits.
    const uint8_t expectMedia[] = {11, 3, 7, 144, 0, 35, 0, 0xac, 0x8a, 0, 0, 5};
    MediaInfoMsg info{
        kCodecCapH264 | kCodecCapHevc,   kChromaCapYuv420 | kChromaCapYuv444 | kChromaCapGray, 144, 35, 35500,
        kMediaOriginal | kMediaCustomFps};
    CHECK(MediaInfoMsg{}.policyOptions == 7 && MediaInfoMsg{}.maxVideoKbps == 0);
    CHECK(!buildMediaInfo({msg, 11}, info));
    n = buildMediaInfo(msg, info);
    CHECK(n == sizeof(expectMedia));
    CHECK(std::memcmp(msg, expectMedia, n) == 0);
    MediaInfoMsg info2;
    CHECK(parseMediaInfo({msg, n}, info2));
    CHECK(info2.codecCaps == info.codecCaps && info2.chromaCaps == info.chromaCaps);
    CHECK(info2.maxFps == 144 && info2.maxBitrateMbps == 35);
    CHECK(info2.maxVideoKbps == 35500 && info2.policyOptions == 5);
    CHECK(!parseMediaInfo({msg, 7}, info2));
    CHECK(!parseMediaInfo({msg, n + 1}, info2));
    CHECK(!parseMediaInfo({msg, n - 1}, info2));

    // Virtual display is advertised only by the host, never in Allow.
    {
        CHECK(kCapVirtualDisplay == 0x400 && (kCapsDefined & kCapVirtualDisplay) == 0);
        CHECK(allowWithinCaps(kCapsDefined | kCapVirtualDisplay, kCapsDefined));
        CHECK(!allowWithinCaps(kCapsDefined | kCapVirtualDisplay, kCapVirtualDisplay));
        uint8_t wire[8]{};
        const uint8_t request[] = {25, 4, 3, 2, 1, 1};
        VirtualDisplayRequestMsg req{0x01020304, VirtualDisplayAction::Add};
        CHECK(writeVirtualDisplayRequest(wire, req) == sizeof(request));
        CHECK(std::memcmp(wire, request, sizeof(request)) == 0);
        CHECK(readVirtualDisplayRequest(request, req) && req.requestId == 0x01020304 &&
              req.action == VirtualDisplayAction::Add);
        CHECK(!readVirtualDisplayRequest({wire, 5}, req));
        CHECK(!readVirtualDisplayRequest({wire, 7}, req));
        wire[5] = 2;
        CHECK(readVirtualDisplayRequest({wire, 6}, req) && req.action == VirtualDisplayAction::Restore);
        CHECK(writeVirtualDisplayRequest({wire, 5}, req) == 0);
        wire[5] = 3;
        CHECK(!readVirtualDisplayRequest({wire, 6}, req));
        CHECK(writeVirtualDisplayRequest(wire, {1, static_cast<VirtualDisplayAction>(0)}) == 0);
        CHECK(writeVirtualDisplayRequest(wire, {0, VirtualDisplayAction::Add}) == 0);
        wire[0] = 26;
        wire[5] = 1;
        CHECK(!readVirtualDisplayRequest({wire, 6}, req));

        const uint8_t result[] = {26, 4, 3, 2, 1, 5, 1};
        VirtualDisplayResultMsg res{0x01020304, VirtualDisplayStatus::Pending, true};
        CHECK(writeVirtualDisplayResult(wire, res) == sizeof(result));
        CHECK(std::memcmp(wire, result, sizeof(result)) == 0);
        CHECK(readVirtualDisplayResult(result, res) && res.requestId == 0x01020304 &&
              res.status == VirtualDisplayStatus::Pending && res.active);
        CHECK(!readVirtualDisplayResult({wire, 6}, res));
        CHECK(!readVirtualDisplayResult(wire, res));
        CHECK(writeVirtualDisplayResult({wire, 6}, res) == 0);
        wire[6] = 2;
        CHECK(!readVirtualDisplayResult({wire, 7}, res));
        wire[6] = 0;
        wire[5] = 6;
        CHECK(readVirtualDisplayResult({wire, 7}, res) && res.status == VirtualDisplayStatus::Conflict && !res.active);
        wire[5] = 7;
        CHECK(!readVirtualDisplayResult({wire, 7}, res));
        CHECK(writeVirtualDisplayResult(wire, {1, static_cast<VirtualDisplayStatus>(7), true}) == 0);
        CHECK(writeVirtualDisplayResult(wire, {0, VirtualDisplayStatus::Ok, false}) == 0);
        wire[5] = 1;
        wire[0] = 25;
        CHECK(!readVirtualDisplayResult({wire, 7}, res));
        std::memset(wire + 1, 0, 4);
        CHECK(!readVirtualDisplayRequest({wire, 6}, req));
        wire[0] = 26;
        CHECK(!readVirtualDisplayResult({wire, 7}, res));
    }

    // Monitor listing/switching: host-only capability, fixed wire bytes and
    // strict malformed-packet rejection.
    {
        CHECK(kCapMonitorSwitch == 0x800 && (kCapsDefined & kCapMonitorSwitch) == 0);
        CHECK(allowWithinCaps(kCapsDefined | kCapMonitorSwitch, kCapsDefined));
        CHECK(!allowWithinCaps(kCapsDefined | kCapMonitorSwitch, kCapMonitorSwitch));

        const uint8_t listRequest[] = {27, 4, 3, 2, 1};
        uint8_t bytes[8]{};
        MonitorListRequestMsg listReq{0x01020304};
        CHECK(writeMonitorListRequest(bytes, listReq) == sizeof(listRequest));
        CHECK(std::memcmp(bytes, listRequest, sizeof(listRequest)) == 0);
        MonitorListRequestMsg parsedListReq;
        CHECK(readMonitorListRequest(listRequest, parsedListReq) && parsedListReq.requestId == 0x01020304);
        CHECK(!readMonitorListRequest({listRequest, 4}, parsedListReq));
        CHECK(!readMonitorListRequest({listRequest, 6}, parsedListReq));
        const uint8_t zeroListRequest[] = {27, 0, 0, 0, 0};
        CHECK(!readMonitorListRequest(zeroListRequest, parsedListReq));
        CHECK(writeMonitorListRequest(bytes, {0}) == 0);

        const uint8_t listWire[] = {28,   4,    3,    2,    1,    0,    2,    0,    3,    0x80, 0x07, 0x38, 0x04,
                                    0,    0,    0,    0,    0,    0,    0,    0,    0x80, 0x07, 0,    0,    0x38,
                                    0x04, 0,    0,    9,    'D',  'i',  's',  'p',  'l',  'a',  'y',  ' ',  '1',
                                    1,    0,    0x00, 0x0A, 0xA0, 0x05, 0x80, 0x07, 0,    0,    0x9C, 0xFF, 0xFF,
                                    0xFF, 0x80, 0x11, 0,    0,    0x3C, 0x05, 0,    0,    3,    'A',  0xC3, 0xA9};
        MonitorListResultMsg listResult;
        listResult.requestId = 0x01020304;
        listResult.status = MonitorListStatus::Ok;
        MonitorEntry e0;
        e0.index = 0;
        e0.flags = kMonitorFlagPrimary | kMonitorFlagCurrent;
        e0.width = 1920;
        e0.height = 1080;
        e0.left = 0;
        e0.top = 0;
        e0.right = 1920;
        e0.bottom = 1080;
        e0.name = "Display 1";
        MonitorEntry e1;
        e1.index = 1;
        e1.flags = 0;
        e1.width = 2560;
        e1.height = 1440;
        e1.left = 1920;
        e1.top = -100;
        e1.right = 4480;
        e1.bottom = 1340;
        e1.name = "A\xC3\xA9";
        listResult.monitors = {e0, e1};
        uint8_t listBuf[kMonitorListResultMax]{};
        CHECK(writeMonitorListResult(listBuf, listResult) == sizeof(listWire));
        CHECK(std::memcmp(listBuf, listWire, sizeof(listWire)) == 0);
        MonitorListResultMsg parsedList;
        CHECK(readMonitorListResult(listWire, parsedList) && parsedList.requestId == 0x01020304 &&
              parsedList.status == MonitorListStatus::Ok && parsedList.monitors.size() == 2);
        CHECK(parsedList.monitors[0].index == 0 && parsedList.monitors[0].flags == 3 &&
              parsedList.monitors[0].width == 1920 && parsedList.monitors[0].height == 1080 &&
              parsedList.monitors[0].right == 1920 && parsedList.monitors[0].name == "Display 1");
        CHECK(parsedList.monitors[1].index == 1 && parsedList.monitors[1].top == -100 &&
              parsedList.monitors[1].bottom == 1340 && parsedList.monitors[1].name == "A\xC3\xA9");
        CHECK(!readMonitorListResult({listWire, sizeof(listWire) - 1}, parsedList));
        std::vector<uint8_t> extra(std::begin(listWire), std::end(listWire));
        extra.push_back(0);
        CHECK(!readMonitorListResult(extra, parsedList));

        auto mutated = [&](auto apply) {
            std::vector<uint8_t> copy(std::begin(listWire), std::end(listWire));
            apply(copy);
            MonitorListResultMsg out;
            return readMonitorListResult(copy, out);
        };
        CHECK(!mutated([](std::vector<uint8_t>& v) { v[5] = 4; }));             // unknown status
        CHECK(!mutated([](std::vector<uint8_t>& v) { v[5] = 1; }));             // Denied with entries
        CHECK(!mutated([](std::vector<uint8_t>& v) {
            v[1] = 0;
            v[2] = 0;
            v[3] = 0;
            v[4] = 0;
        }));  // zero id
        CHECK(!mutated([](std::vector<uint8_t>& v) { v[8] = 0x04; }));          // unknown flag
        CHECK(!mutated([](std::vector<uint8_t>& v) {
            v[9] = 0;
            v[10] = 0;
        }));  // zero width
        CHECK(!mutated([](std::vector<uint8_t>& v) { v[21] = 0x81; }));        // bounds mismatch
        CHECK(!mutated([](std::vector<uint8_t>& v) { v[29] = 0; }));            // empty name
        CHECK(!mutated([](std::vector<uint8_t>& v) { v[29] = 65; }));           // name too long
        CHECK(!mutated([](std::vector<uint8_t>& v) { v[39] = 0; }));            // non-increasing index
        CHECK(!mutated([](std::vector<uint8_t>& v) { v[63] = 0xFF; }));         // invalid UTF-8
        CHECK(!mutated([](std::vector<uint8_t>& v) {
            v[62] = 0xED;  // UTF-8 surrogate
            v[63] = 0xA0;
            v[64] = 0x80;
        }));
        CHECK(!mutated([](std::vector<uint8_t>& v) { v[0] = 27; }));            // wrong tag
        CHECK(!mutated([](std::vector<uint8_t>& v) { v[6] = 17; }));            // count over cap

        MonitorListResultMsg statusOnly;
        statusOnly.requestId = 0x01020304;
        statusOnly.status = MonitorListStatus::Denied;
        CHECK(writeMonitorListResult(listBuf, statusOnly) == 7);
        CHECK(readMonitorListResult({listBuf, 7}, parsedList) && parsedList.status == MonitorListStatus::Denied &&
              parsedList.monitors.empty());
        statusOnly.monitors.push_back(e0);
        CHECK(writeMonitorListResult(listBuf, statusOnly) == 0);  // error status must carry no entries

        auto copyResult = listResult;
        copyResult.requestId = 0;
        CHECK(writeMonitorListResult(listBuf, copyResult) == 0);
        copyResult = listResult;
        copyResult.status = static_cast<MonitorListStatus>(4);
        CHECK(writeMonitorListResult(listBuf, copyResult) == 0);
        copyResult = listResult;
        copyResult.monitors[0].name.clear();
        CHECK(writeMonitorListResult(listBuf, copyResult) == 0);
        copyResult = listResult;
        copyResult.monitors[0].name.assign(kMonitorNameMaxBytes + 1, 'a');
        CHECK(writeMonitorListResult(listBuf, copyResult) == 0);
        copyResult = listResult;
        copyResult.monitors[0].name = "\xC0\x80";
        CHECK(writeMonitorListResult(listBuf, copyResult) == 0);
        copyResult = listResult;
        copyResult.monitors[0].flags = 4;
        CHECK(writeMonitorListResult(listBuf, copyResult) == 0);
        copyResult = listResult;
        copyResult.monitors[0].width = 0;
        CHECK(writeMonitorListResult(listBuf, copyResult) == 0);
        copyResult = listResult;
        copyResult.monitors[0].right = 1921;
        CHECK(writeMonitorListResult(listBuf, copyResult) == 0);
        copyResult = listResult;
        copyResult.monitors[1].index = 0;
        CHECK(writeMonitorListResult(listBuf, copyResult) == 0);
        copyResult = listResult;
        copyResult.monitors.clear();
        for (int i = 0; i < static_cast<int>(kMonitorMaxCount) + 1; ++i) {
            auto e = e0;
            e.index = static_cast<uint8_t>(i);
            e.left = i * 100;
            e.right = i * 100 + e.width;
            e.name = "D" + std::to_string(i);
            copyResult.monitors.push_back(e);
        }
        CHECK(writeMonitorListResult(listBuf, copyResult) == 0);

        CHECK(validUtf8("Display 1") && validUtf8("A\xC3\xA9") && validUtf8("\xE6\x98\xBE\xE7\xA4\xBA"));
        CHECK(!validUtf8(std::string_view("\0", 1)) && !validUtf8("\xC0\x80") && !validUtf8("\xED\xA0\x80") &&
              !validUtf8("\xF4\x90\x80\x80") && !validUtf8("\xE6\x98"));
        CHECK(truncateUtf8("A\xC3\xA9", 2) == "A");
        CHECK(truncateUtf8("A\xC3\xA9", 3) == "A\xC3\xA9");
        CHECK(truncateUtf8("\xE6\x98\xBE\xE7\xA4\xBA", 4) == "\xE6\x98\xBE");

        const uint8_t switchRequest[] = {29, 4, 3, 2, 1, 2};
        MonitorSwitchRequestMsg switchReq{0x01020304, 2};
        CHECK(writeMonitorSwitchRequest(bytes, switchReq) == sizeof(switchRequest));
        CHECK(std::memcmp(bytes, switchRequest, sizeof(switchRequest)) == 0);
        MonitorSwitchRequestMsg parsedSwitchReq;
        CHECK(readMonitorSwitchRequest(switchRequest, parsedSwitchReq) && parsedSwitchReq.requestId == 0x01020304 &&
              parsedSwitchReq.index == 2);
        const uint8_t zeroSwitchRequest[] = {29, 0, 0, 0, 0, 0};
        CHECK(!readMonitorSwitchRequest(zeroSwitchRequest, parsedSwitchReq));
        CHECK(!readMonitorSwitchRequest({switchRequest, 5}, parsedSwitchReq));
        CHECK(writeMonitorSwitchRequest(bytes, {0, 1}) == 0);

        const uint8_t switchResult[] = {30, 4, 3, 2, 1, 5};
        MonitorSwitchResultMsg switchRes{0x01020304, MonitorSwitchStatus::Conflict};
        CHECK(writeMonitorSwitchResult(bytes, switchRes) == sizeof(switchResult));
        CHECK(std::memcmp(bytes, switchResult, sizeof(switchResult)) == 0);
        MonitorSwitchResultMsg parsedSwitchRes;
        CHECK(readMonitorSwitchResult(switchResult, parsedSwitchRes) && parsedSwitchRes.requestId == 0x01020304 &&
              parsedSwitchRes.status == MonitorSwitchStatus::Conflict);
        const uint8_t badSwitchStatus[] = {30, 4, 3, 2, 1, 6};
        CHECK(!readMonitorSwitchResult(badSwitchStatus, parsedSwitchRes));
        CHECK(!readMonitorSwitchResult({switchResult, 5}, parsedSwitchRes));
        CHECK(writeMonitorSwitchResult(bytes, {0, MonitorSwitchStatus::Ok}) == 0);
        CHECK(writeMonitorSwitchResult(bytes, {1, static_cast<MonitorSwitchStatus>(6)}) == 0);
    }

    // HostStatus fixed wire bytes, validity and local-clock expiry.
    {
        ReliableTx tx;
        HostStatusDelivery delivery;
        const uint8_t payload[] = {24, 0};
        std::vector<uint32_t> bulk;
        for (int i = 0; i < 4; ++i)
            bulk.push_back(*tx.queue(payload));
        CHECK(delivery.queue(tx, 1, payload)); // downloads already occupy four slots
        CHECK(tx.inFlight() == 5);
        CHECK(!delivery.queue(tx, 2, payload)); // only one outstanding status
        tx.onAck(*delivery.messageId, 1);
        CHECK(delivery.queue(tx, 2, payload));
        tx.onAck(*delivery.messageId, 1);
        CHECK(!delivery.queue(tx, 2, payload)); // no duplicate sample
        while (tx.inFlight() < 8)
            bulk.push_back(*tx.queue(payload));
        CHECK(!delivery.queue(tx, 3, payload)); // full window retains revision
        CHECK(delivery.revision == 2);
        tx.onAck(bulk.front(), 1);
        CHECK(delivery.queue(tx, 4, payload)); // next tick gets newest sample before bulk refill
        CHECK(tx.inFlight() == 8);
        ReliableTx secondTx;
        HostStatusDelivery secondSession;
        CHECK(secondSession.queue(secondTx, 4, payload)); // independent sessions
        tx.reset();
        delivery = {};
        CHECK(delivery.queue(tx, 4, payload)); // path/epoch reset
    }
    SystemCpuCounter cpuCounter;
    CHECK(!cpuCounter.update(100, 50));
    CHECK(cpuCounter.update(200, 75) == 7500);
    CHECK(cpuCounter.update(300, 175) == 0);
    CHECK(cpuCounter.update(400, 175) == 10000);
    CHECK(!cpuCounter.update(400, 175));
    CHECK(!cpuCounter.update(10, 5));
    CHECK(!cpuCounter.update(20, 30));
    cpuCounter.reset();
    CHECK(!cpuCounter.update(100, 50));
    uint8_t statusBuf[29]{};
    HostStatusMsg status{7, 2500, 1, 2, 3}, status2;
    const uint8_t expectedStatus[] = {24, 7, 0xc4, 9, 1, 0, 0, 0, 0, 0, 0, 0, 2, 0,
                                      0,  0, 0,    0, 0, 0, 3, 0, 0, 0, 0, 0, 0, 0};
    CHECK(buildHostStatus(statusBuf, status) == sizeof(expectedStatus));
    CHECK(std::memcmp(statusBuf, expectedStatus, sizeof(expectedStatus)) == 0);
    CHECK(parseHostStatus({statusBuf, 28}, status2));
    CHECK(status2.cpuBasisPoints == 2500 && status2.memoryTotalBytes == 2 && status2.uptimeSeconds == 3);
    for (size_t length = 0; length < 28; ++length)
        CHECK(!parseHostStatus({statusBuf, length}, status2));
    CHECK(!parseHostStatus(statusBuf, status2));
    statusBuf[1] = 8;
    CHECK(!parseHostStatus({statusBuf, 28}, status2));
    statusBuf[1] = 7;
    statusBuf[2] = 0xff;
    statusBuf[3] = 0xff;
    CHECK(!parseHostStatus({statusBuf, 28}, status2));
    status.cpuBasisPoints = 10001;
    CHECK(buildHostStatus(statusBuf, status) == 0);
    status = {2, 0, 3, 2, 0};
    CHECK(buildHostStatus(statusBuf, status) == 0);
    status = {0, 1, 0, 0, 0};
    CHECK(buildHostStatus(statusBuf, status) == 0);
    status = {};
    CHECK(buildHostStatus(statusBuf, status) == 28);
    CHECK(parseHostStatus({statusBuf, 28}, status2) && status2.valid == 0);
    CHECK(!hostStatusFresh(0, 100));
    CHECK(hostStatusFresh(100, 5'000'099));
    CHECK(!hostStatusFresh(100, 5'000'100));
    CHECK(!hostStatusFresh(100, 99));

    // HostInfo encodes version, capture backend, encoder and host IP as u8-prefixed UTF-8 strings.
    uint8_t hostInfoBuf[300];
    const uint8_t expectHostInfo[] = {
        static_cast<uint8_t>(ReliableApp::HostInfo),
        5,
        '0',
        '.',
        '3',
        '.',
        '0',
        4,
        'D',
        'X',
        'G',
        'I',
        10,
        'h',
        'e',
        'v',
        'c',
        '_',
        'n',
        'v',
        'e',
        'n',
        'c',
        9,
        '1',
        '2',
        '7',
        '.',
        '0',
        '.',
        '0',
        '.',
        '1',
    };
    HostInfoMsg hostInfo{"0.3.0", "DXGI", "hevc_nvenc", "127.0.0.1"};
    n = buildHostInfo(hostInfoBuf, hostInfo);
    CHECK(n == sizeof(expectHostInfo));
    CHECK(std::memcmp(hostInfoBuf, expectHostInfo, n) == 0);
    HostInfoMsg hostInfo2;
    CHECK(parseHostInfo({hostInfoBuf, n}, hostInfo2));
    CHECK(hostInfo2.version == "0.3.0" && hostInfo2.capture == "DXGI");
    CHECK(hostInfo2.encoder == "hevc_nvenc" && hostInfo2.hostIp == "127.0.0.1");
    CHECK(!parseHostInfo({hostInfoBuf, n - 1}, hostInfo2));
    hostInfoBuf[n] = 0;
    CHECK(!parseHostInfo({hostInfoBuf, n + 1}, hostInfo2));

    // InputOp round-trips per kind with exact length enforcement.
    AllowAuth auth{5, 3};
    uint8_t opBuf[64];
    n = buildInputOpKey(opBuf, auth, 9, 0x07, 0x04, 1);
    InputOpMsg op;
    CHECK(n == 1 + 16 + 8 + 1 + 5);
    CHECK(parseInputOp({opBuf, n}, op));
    CHECK(op.kind == InputOpKind::Key && op.page == 0x07 && op.usage == 0x04 && op.down == 1 && op.seq == 9);
    CHECK(op.auth.senderAllowRev == 5 && op.auth.receiverAllowRev == 3);

    const uint8_t text[] = {'h', 'i'};
    auto big = std::vector<uint8_t>(1 + 16 + 8 + 1 + sizeof(text));
    CHECK(buildInputOpCommitText(std::span{big}.first(big.size() - 1), auth, 10, text) == 0);
    n = buildInputOpCommitText(big, auth, 10, text);
    CHECK(parseInputOp({big.data(), n}, op));
    CHECK(op.kind == InputOpKind::CommitText && op.text.size() == 2 && op.text[0] == 'h');

    // CommitText must be 1..4096 bytes.
    std::vector<uint8_t> emptyText(1 + 16 + 8 + 1);
    emptyText[0] = static_cast<uint8_t>(ReliableApp::InputOp);
    CHECK(!parseInputOp(emptyText, op));

    n = buildInputOpEdit(opBuf, auth, 11, 2);
    CHECK(parseInputOp({opBuf, n}, op) && op.kind == InputOpKind::Edit && op.action == 2);
    // action 4 is not defined
    CHECK(n == 1 + 16 + 8 + 1 + 1);
    opBuf[n - 1] = 4;
    CHECK(!parseInputOp({opBuf, n}, op));

    n = buildInputOpButton(opBuf, auth, 12, 1, 0, 1000, 2000, 44);
    CHECK(n == 1 + 16 + 8 + 1 + 14);
    CHECK(parseInputOp({opBuf, n}, op));
    CHECK(op.kind == InputOpKind::Button && op.button == 1 && op.down == 0 && op.x == 1000 && op.y == 2000 &&
          op.pointerSeq == 44);

    n = buildInputOpWheel(opBuf, auth, 13, -120, 240, 5, 6, 45);
    CHECK(n == 1 + 16 + 8 + 1 + 16);
    CHECK(parseInputOp({opBuf, n}, op));
    CHECK(op.kind == InputOpKind::Wheel && op.dx == -120 && op.dy == 240 && op.pointerSeq == 45);

    n = buildInputOpReleaseAll(opBuf, auth, 14);
    CHECK(n == 1 + 16 + 8 + 1);
    CHECK(parseInputOp({opBuf, n}, op) && op.kind == InputOpKind::ReleaseAll);

    n = buildInputOpPaste(opBuf, auth, 15, 99);
    CHECK(parseInputOp({opBuf, n}, op) && op.kind == InputOpKind::Paste && op.clock == 99);

    // Button id > 4 rejected.
    n = buildInputOpButton(opBuf, auth, 16, 5, 1, 0, 0, 1);
    CHECK(!parseInputOp({opBuf, n}, op));

    // ClipUpdate: text mode, clear mode, and rejections.
    const uint8_t hello[] = {'a', 'b', 'c'};
    n = buildClipUpdate(msg, auth, 4, ClipMode::Text, hello);
    ClipUpdateMsg clip;
    CHECK(n == 1 + 16 + 8 + 1 + 3);
    CHECK(parseClipUpdate({msg, n}, clip));
    CHECK(clip.mode == static_cast<uint8_t>(ClipMode::Text) && clip.data.size() == 3 && clip.clock == 4);
    CHECK(buildClipUpdate(msg, auth, 5, ClipMode::Clear, hello) == 0);  // clear must be empty
    n = buildClipUpdate(msg, auth, 5, ClipMode::Clear, {});
    CHECK(parseClipUpdate({msg, n}, clip) && clip.data.empty());

    std::vector<uint8_t> pngBuf(kReliableMaxMessage);
    n = buildClipPngChunk(pngBuf, {1, 2}, 3, 3, 0, hello);
    const uint8_t pngWire[] = {7, 1, 0, 0, 0, 0, 0, 0, 0, 2, 0, 0, 0, 0, 0, 0,   0,   3,  0,
                               0, 0, 0, 0, 0, 0, 3, 3, 0, 0, 0, 0, 0, 0, 0, 'a', 'b', 'c'};
    CHECK(n == sizeof(pngWire) && std::memcmp(pngBuf.data(), pngWire, n) == 0);
    CHECK(parseClipUpdate({pngBuf.data(), n}, clip) && clip.offset == 0 && clip.total == 3);
    CHECK(!parseClipUpdate({pngBuf.data(), n - 1}, clip));
    CHECK(buildClipPngChunk(msg, auth, 6, kClipPngMaxBytes + 1, 0, hello) == 0);
    CHECK(buildClipPngChunk(msg, auth, 6, 4, 1, hello) == 0);
    CHECK(allowWithinCaps(kCapsDefined | kCapClipPng, kCapsDefined));
    CHECK(!allowWithinCaps(kCapsDefined | kCapClipPng, kCapsDefined | kCapClipPng));

    std::string png("\x89PNG\r\n\x1a\n\0\0\0\x0dIHDR\0\0\0\1\0\0\0\1", 24);
    png.resize(kClipPngChunkBytes + 1, 'p');
    auto pngBytes = std::span{reinterpret_cast<const uint8_t*>(png.data()), png.size()};
    ClipPngRx rx;
    n = buildClipPngChunk(pngBuf, auth, 6, png.size(), kClipPngChunkBytes, pngBytes.last(1));
    CHECK(parseClipUpdate({pngBuf.data(), n}, clip) && !rx.accept(clip));
    n = buildClipPngChunk(pngBuf, auth, 6, png.size(), 0, pngBytes.first(kClipPngChunkBytes));
    CHECK(parseClipUpdate({pngBuf.data(), n}, clip) && !rx.accept(clip));
    n = buildClipPngChunk(pngBuf, {99, 99}, 6, png.size(), kClipPngChunkBytes, pngBytes.last(1));
    CHECK(parseClipUpdate({pngBuf.data(), n}, clip) && !rx.accept(clip));
    n = buildClipPngChunk(pngBuf, auth, 6, png.size(), kClipPngChunkBytes, pngBytes.last(1));
    CHECK(parseClipUpdate({pngBuf.data(), n}, clip) && rx.accept(clip) == png);

    // Oversized clip text rejected at build time.
    const auto huge = std::vector<uint8_t>(kClipTextMaxBytes + 1, 'x');
    auto hugeBuf = std::vector<uint8_t>(1 + 16 + 8 + 1 + huge.size());
    CHECK(buildClipUpdate(hugeBuf, auth, 6, ClipMode::Text, huge) == 0);

    // Clipboard file list: bounded, UTF-8 relative names, fixed bytes.
    const ClipFileDesc fileA{0, 5, "a.txt"};
    const ClipFileDesc dirB{static_cast<uint8_t>(kClipFileFlagDirectory), 0, "sub"};
    const ClipFileDesc fileC{0, 0x0102030405060708ull, "sub/b.bin"};
    const ClipFileDesc fileList[] = {fileA, dirB, fileC};
    std::vector<uint8_t> listBuf(kClipTextMaxBytes);
    const size_t listLen = buildClipFileList(listBuf, fileList);
    const std::vector<uint8_t> listWire = {
        3, 0,                                        // count
        0, 5, 0, 0, 0, 0, 0, 0, 0, 5, 0, 'a', '.', 't', 'x', 't',  // file a.txt
        1, 0, 0, 0, 0, 0, 0, 0, 0, 3, 0, 's', 'u', 'b',             // dir sub
        0, 8, 7, 6, 5, 4, 3, 2, 1, 9, 0, 's', 'u', 'b', '/', 'b', '.', 'b', 'i', 'n',
    };
    CHECK(listLen == listWire.size() && std::memcmp(listBuf.data(), listWire.data(), listLen) == 0);
    std::vector<ClipFileDesc> parsedFiles;
    CHECK(parseClipFileList({listBuf.data(), listLen}, parsedFiles) && parsedFiles.size() == 3 &&
          parsedFiles[1] == dirB && parsedFiles[2].size == 0x0102030405060708ull && parsedFiles[2].name == "sub/b.bin");
    ClipUpdateMsg filesClip;
    n = buildClipUpdate(msg, auth, 9, ClipMode::Files, {listBuf.data(), listLen});
    CHECK(n == 1 + 16 + 8 + 1 + listLen && parseClipUpdate({msg, n}, filesClip) &&
          filesClip.mode == static_cast<uint8_t>(ClipMode::Files) && filesClip.files == parsedFiles);
    // Duplicate names, traversal, separators and directories with size are rejected.
    const ClipFileDesc duplicateList[] = {fileA, fileA};
    CHECK(buildClipFileList(listBuf, duplicateList) == 0);
    const ClipFileDesc traversal{0, 1, "../x"};
    CHECK(buildClipFileList(listBuf, std::span<const ClipFileDesc>(&traversal, 1)) == 0);
    const ClipFileDesc backslash{0, 1, "a\\b"};
    CHECK(buildClipFileList(listBuf, std::span<const ClipFileDesc>(&backslash, 1)) == 0);
    const ClipFileDesc badDir{static_cast<uint8_t>(kClipFileFlagDirectory), 3, "dir"};
    CHECK(buildClipFileList(listBuf, std::span<const ClipFileDesc>(&badDir, 1)) == 0);
    ClipFileDesc tooMany[kClipFilesMaxEntries + 1];
    for (size_t i = 0; i < kClipFilesMaxEntries + 1; ++i)
        tooMany[i] = {0, 1, "f" + std::to_string(i)};
    CHECK(buildClipFileList(listBuf, tooMany) == 0);

    // HTML clipboard payload: plainLen(u16 LE) + plain + html.
    std::vector<uint8_t> htmlBuf(kClipTextMaxBytes);
    const size_t htmlLen = buildClipHtmlPayload(htmlBuf, "hi", "<b>hi</b>");
    const std::vector<uint8_t> htmlWire = {2, 0, 'h', 'i', '<', 'b', '>', 'h', 'i', '<', '/', 'b', '>'};
    CHECK(htmlLen == htmlWire.size() && std::memcmp(htmlBuf.data(), htmlWire.data(), htmlLen) == 0);
    std::string htmlPlain, htmlText;
    CHECK(parseClipHtmlPayload({htmlBuf.data(), htmlLen}, htmlPlain, htmlText) && htmlPlain == "hi" &&
          htmlText == "<b>hi</b>");
    CHECK(parseClipUpdate({msg, n = buildClipUpdate(msg, auth, 10, ClipMode::Html, {htmlBuf.data(), htmlLen})},
                          filesClip) &&
          filesClip.mode == static_cast<uint8_t>(ClipMode::Html));
    CHECK(buildClipHtmlPayload(htmlBuf, "", "") == 0);
    const auto bigHtml = std::string(kClipTextMaxBytes, 'x');
    CHECK(buildClipHtmlPayload(htmlBuf, "a", bigHtml) == 0);
    CHECK(parseClipUpdate({msg, n = buildClipUpdate(msg, auth, 10, ClipMode::Html, hello)}, filesClip) == false);

    // Clipboard file request/pull messages and upload verification result.
    ClipFileGetMsg get;
    get.auth = {11, 12};
    get.transferId = 0x01020304u;
    get.clock = 0x0102030405060708ull;
    get.index = 0x0A0B0C0Du;
    uint8_t fileReq[64];
    n = buildClipFileGet(fileReq, get);
    const uint8_t expectedGet[] = {static_cast<uint8_t>(ReliableApp::ClipFileGet),
                                   11,
                                   0,
                                   0,
                                   0,
                                   0,
                                   0,
                                   0,
                                   0,
                                   12,
                                   0,
                                   0,
                                   0,
                                   0,
                                   0,
                                   0,
                                   0,
                                   4,
                                   3,
                                   2,
                                   1,
                                   8,
                                   7,
                                   6,
                                   5,
                                   4,
                                   3,
                                   2,
                                   1,
                                   13,
                                   12,
                                   11,
                                   10};
    CHECK(n == sizeof(expectedGet) && std::memcmp(fileReq, expectedGet, n) == 0);
    ClipFileGetMsg parsedGet;
    CHECK(parseClipFileGet({fileReq, n}, parsedGet) && parsedGet.transferId == 0x01020304u &&
          parsedGet.clock == 0x0102030405060708ull && parsedGet.index == 0x0A0B0C0Du);
    get.transferId = 0;
    CHECK(buildClipFileGet(fileReq, get) == 0);
    get.transferId = 5;
    n = buildClipFilePull(fileReq, get);
    CHECK(n == sizeof(expectedGet) && fileReq[0] == static_cast<uint8_t>(ReliableApp::ClipFilePull));
    CHECK(parseClipFilePull({fileReq, n}, parsedGet) && parsedGet.transferId == 5);
    n = buildFileVerifyResult(fileReq, 7, FileVerifyStatus::Mismatch);
    FileVerifyResultMsg verify;
    CHECK(n == 1 + kFileVerifyResultBodySize && fileReq[0] == static_cast<uint8_t>(ReliableApp::FileVerifyResult) &&
          fileReq[1] == 7 && fileReq[5] == 1 && parseFileVerifyResult({fileReq, n}, verify) && verify.fileId == 7 &&
          verify.status == 1);
    fileReq[5] = 9;
    CHECK(!parseFileVerifyResult({fileReq, n}, verify));
    // New capability bits stay capability-only and never enter Allow.
    CHECK(!allowWithinCaps(kCapsDefined, kCapClipFiles));
    CHECK(!allowWithinCaps(kCapsDefined, kCapClipHtml));
    CHECK(allowWithinCaps(kCapsDefined | kCapClipFiles | kCapClipHtml, kCapsDefined));

    n = buildClipResult(msg, 4, ClipStatus::Applied);
    CHECK(n == 10);
    ClipResultMsg cr;
    CHECK(parseClipResult({msg, n}, cr) && cr.clock == 4 && cr.status == 0);
    n = buildPasteResult(msg, 15, PasteStatus::Committed);
    PasteResultMsg pr;
    CHECK(parsePasteResult({msg, n}, pr) && pr.seq == 15);
    n = buildFileResult(msg, 7, kFileResultMetaPart, FileStatus::Accepted);
    FileResultMsg fr;
    CHECK(parseFileResult({msg, n}, fr) && fr.part == 0xFFFFFFFFu && fr.fileId == 7);
    // status out of range rejected
    msg[n - 1] = 3;
    CHECK(!parseFileResult({msg, n}, fr));

    // FileResume: bitmap slice, empty last slice, fixed header bytes, bad flag.
    std::vector<uint8_t> bitmap(fileBitmapBytes(100), 0);
    bitmap[0] = 0x05;   // chunks 0 and 2
    bitmap[12] = 0x08;  // chunk 99
    uint8_t resumeBuf[1 + kFileResumeHeaderSize + 64];
    n = buildFileResume(resumeBuf, 9, 0, true, bitmap);
    FileResumeMsg resume;
    CHECK(n == 1 + kFileResumeHeaderSize + bitmap.size());
    CHECK(parseFileResume({resumeBuf, n}, resume));
    CHECK(resume.fileId == 9 && resume.bitmapOffset == 0 && resume.last && resume.bitmap.size() == bitmap.size());
    CHECK((resume.bitmap[0] & 0x05) == 0x05 && (resume.bitmap[12] & 0x08) != 0);

    n = buildFileResume(resumeBuf, 9, 0, true, {});
    CHECK(parseFileResume({resumeBuf, n}, resume) && resume.bitmap.empty());

    n = buildFileResume(resumeBuf, 0x01020304u, 0x0A0B0C0Du, false, {});
    CHECK(n == 1 + kFileResumeHeaderSize);
    CHECK(resumeBuf[0] == static_cast<uint8_t>(ReliableApp::FileResume));
    CHECK(resumeBuf[1] == 0x04 && resumeBuf[2] == 0x03 && resumeBuf[3] == 0x02 && resumeBuf[4] == 0x01);
    CHECK(resumeBuf[5] == 0x0D && resumeBuf[6] == 0x0C && resumeBuf[7] == 0x0B && resumeBuf[8] == 0x0A);
    CHECK(resumeBuf[9] == 0);
    CHECK(parseFileResume({resumeBuf, n}, resume) && !resume.last);

    resumeBuf[9] = 2;
    CHECK(!parseFileResume({resumeBuf, n}, resume));  // flag must be 0 or 1
}

// ---------------------------------------------------------------------------
// File browser: shared FileMeta/FileChunk codec, listing, download, file ops
// ---------------------------------------------------------------------------

static void testFileBrowserProtocol() {
    std::vector<uint8_t> buf(1 + kAllowAuthSize + 64 + kFilePathMax);

    // FileMeta canonical layout: name, dirLen=0, flags=0, hasHash=0.
    FileMetaMsg meta;
    meta.auth = {3, 4};
    meta.fileId = 0x01020304u;
    meta.chunkCount = 2;
    meta.fileSize = kFileChunkSize + 5;
    meta.name = "ab";
    size_t n = buildFileMeta(buf, meta);
    CHECK(kFileMetaTailSize == 4);
    CHECK(n == 1 + kFileMetaHeaderSize + 2 + kFileMetaTailSize);
    CHECK(buf[0] == static_cast<uint8_t>(ReliableApp::FileMeta));
    CHECK(buf[1] == 3 && buf[9] == 4);  // auth revisions, little-endian u64s
    CHECK(buf[17] == 0x04 && buf[18] == 0x03 && buf[19] == 0x02 && buf[20] == 0x01);
    CHECK(buf[21] == 2 && buf[22] == 0 && buf[23] == 0 && buf[24] == 0);  // chunkCount
    CHECK(buf[33] == 2 && buf[34] == 0);                                  // nameLen
    CHECK(buf[35] == 'a' && buf[36] == 'b');
    CHECK(buf[37] == 0 && buf[38] == 0);  // dirLen = 0 -> default directory
    CHECK(buf[39] == 0 && buf[40] == 0);  // flags, hasHash
    FileMetaMsg parsed;
    CHECK(parseFileMeta({buf.data(), n}, parsed) && parsed.dir.empty() && parsed.name == "ab" &&
          parsed.fileId == 0x01020304u && parsed.chunkCount == 2 && parsed.fileSize == kFileChunkSize + 5 &&
          parsed.auth.senderAllowRev == 3 && parsed.auth.receiverAllowRev == 4 && !parsed.hasHash && parsed.flags == 0);
    // The old short layout ending after the name is rejected.
    CHECK(!parseFileMeta({buf.data(), static_cast<size_t>(1 + kFileMetaHeaderSize + 2)}, parsed));
    CHECK(!parseFileMeta({buf.data(), n - 1}, parsed));  // truncated tail

    // Clipboard staging with an optional real hash: dirLen=0, flags=clipboard,
    // hasHash=1, then the 32-byte hash.
    FileMetaMsg extended = meta;
    extended.flags = kFileMetaFlagClipboard;
    extended.hasHash = true;
    for (size_t i = 0; i < extended.hash.size(); ++i)
        extended.hash[i] = static_cast<uint8_t>(i + 1);
    n = buildFileMeta(buf, extended);
    CHECK(n == 1 + kFileMetaHeaderSize + 2 + kFileMetaTailSize + kFileHashSize);
    CHECK(buf[37] == 0 && buf[38] == 0 && buf[39] == kFileMetaFlagClipboard && buf[40] == 1);
    CHECK(buf[1 + kFileMetaHeaderSize + 2 + kFileMetaTailSize + kFileHashSize - 1] == 32);
    CHECK(parseFileMeta({buf.data(), n}, parsed) && parsed.flags == kFileMetaFlagClipboard && parsed.hasHash &&
          parsed.hash == extended.hash && parsed.dir.empty());
    CHECK(!parseFileMeta({buf.data(), n - 1}, parsed));  // truncated hash
    buf[n] = 0;
    CHECK(!parseFileMeta({buf.data(), n + 1}, parsed));  // extra byte after hash
    // Clipboard staging without a hash is valid and explicitly marked hasHash=0.
    FileMetaMsg clipboardNoHash = meta;
    clipboardNoHash.flags = kFileMetaFlagClipboard;
    n = buildFileMeta(buf, clipboardNoHash);
    CHECK(n == 1 + kFileMetaHeaderSize + 2 + kFileMetaTailSize);
    CHECK(buf[39] == kFileMetaFlagClipboard && buf[40] == 0);
    CHECK(parseFileMeta({buf.data(), n}, parsed) && parsed.flags == kFileMetaFlagClipboard && !parsed.hasHash);
    buf[n] = 0;
    CHECK(!parseFileMeta({buf.data(), n + 1}, parsed));  // extra byte after flags
    FileMetaMsg badFlags = extended;
    badFlags.flags = 2;
    CHECK(buildFileMeta(buf, badFlags) == 0);
    // Unknown wire flags, an invalid hasHash marker and extra bytes are rejected.
    FileMetaMsg normalNoHash = meta;
    n = buildFileMeta(buf, normalNoHash);
    CHECK(n == 1 + kFileMetaHeaderSize + 2 + kFileMetaTailSize);
    buf[39] = 2;
    CHECK(!parseFileMeta({buf.data(), n}, parsed));
    buf[39] = 0;
    buf[40] = 2;
    CHECK(!parseFileMeta({buf.data(), n}, parsed));
    buf[40] = 0;
    buf[n] = 0;
    CHECK(!parseFileMeta({buf.data(), n + 1}, parsed));

    // With a directory: dirLen(2) + dir always precedes flags and hasHash.
    meta.dir = "C:\\Users\\me\\Downloads";
    n = buildFileMeta(buf, meta);
    CHECK(n == 1 + kFileMetaHeaderSize + 2 + meta.dir.size() + kFileMetaTailSize);
    CHECK(parseFileMeta({buf.data(), n}, parsed) && parsed.dir == meta.dir && !parsed.hasHash);
    CHECK(!parseFileMeta({buf.data(), n - 1}, parsed));  // truncated trailing field
    CHECK(!parseFileMeta({buf.data(), n - kFileMetaTailSize}, parsed));  // old dir layout without flags/hasHash
    FileMetaMsg bad = meta;
    bad.name.clear();
    CHECK(buildFileMeta(buf, bad) == 0);
    bad = meta;
    bad.name.assign(kFileMetaMaxName + 1, 'x');
    CHECK(buildFileMeta(buf, bad) == 0);

    // FileChunk: auth fileId chunkIndex data.
    const std::vector<uint8_t> chunk = makeData(16, 3);
    FileChunkMsg cm;
    cm.auth = {5, 6};
    cm.fileId = 9;
    cm.chunkIndex = 0x0A0B0C0Du;
    cm.data = chunk;
    n = buildFileChunk(buf, cm);
    CHECK(n == 1 + kFileChunkHeaderSize + chunk.size());
    CHECK(buf[0] == static_cast<uint8_t>(ReliableApp::FileChunk));
    CHECK(buf[17] == 9 && buf[21] == 0x0D && buf[22] == 0x0C && buf[23] == 0x0B && buf[24] == 0x0A);
    FileChunkMsg pc;
    CHECK(parseFileChunk({buf.data(), n}, pc) && pc.fileId == 9 && pc.chunkIndex == 0x0A0B0C0Du &&
          pc.data.size() == chunk.size() && pc.auth.senderAllowRev == 5);

    // DirList: auth requestId pathLen path.
    DirListMsg dl;
    dl.auth = {1, 2};
    dl.requestId = 77;
    dl.path = "/home/me";
    n = buildDirList(buf, dl);
    CHECK(n == 1 + kDirListHeaderSize + dl.path.size());
    CHECK(buf[0] == static_cast<uint8_t>(ReliableApp::DirList));
    CHECK(buf[17] == 77 && buf[21] == 8 && buf[23] == '/');
    DirListMsg pd;
    CHECK(parseDirList({buf.data(), n}, pd) && pd.requestId == 77 && pd.path == dl.path &&
          pd.auth.receiverAllowRev == 2);
    CHECK(!parseDirList({buf.data(), n - 1}, pd));
    dl.path.assign(kFilePathMax + 1, 'p');
    CHECK(buildDirList(buf, dl) == 0);

    // DirListResult: requestId status last pathLen path entries.
    DirListResultMsg res;
    res.requestId = 5;
    res.status = static_cast<uint8_t>(DirStatus::Ok);
    res.last = true;
    res.path = "/";
    res.entries.push_back({static_cast<uint8_t>(DirEntryType::Directory), 0, 1700000000, "etc"});
    res.entries.push_back({static_cast<uint8_t>(DirEntryType::File), 1234, 1700000001, "a.txt"});
    n = buildDirListResult(buf, res);
    CHECK(n == 1 + kDirListResultHeaderSize + 1 + 2 * kDirEntryHeaderSize + 3 + 5);
    CHECK(buf[0] == static_cast<uint8_t>(ReliableApp::DirListResult));
    CHECK(buf[1] == 5 && buf[5] == 0 && buf[6] == 1 && buf[7] == 1 && buf[8] == 0);
    DirListResultMsg pr;
    CHECK(parseDirListResult({buf.data(), n}, pr) && pr.last && pr.path == "/" && pr.entries.size() == 2 &&
          pr.entries[1].name == "a.txt" && pr.entries[1].size == 1234 && pr.entries[1].mtimeSec == 1700000001 &&
          pr.entries[0].type == static_cast<uint8_t>(DirEntryType::Directory));
    res.entries[0].name.clear();
    CHECK(buildDirListResult(buf, res) == 0);  // nameless entries never reach the wire
    res.entries[0].name = "etc";
    res.status = 9;
    CHECK(buildDirListResult(buf, res) == 0);

    // FileGet: auth transferId startChunk pathLen path.
    FileGetMsg get;
    get.auth = {1, 1};
    get.transferId = 0x11223344u;
    get.startChunk = 3;
    get.path = "/tmp/x.bin";
    n = buildFileGet(buf, get);
    CHECK(n == 1 + kFileGetHeaderSize + get.path.size());
    CHECK(buf[0] == static_cast<uint8_t>(ReliableApp::FileGet));
    CHECK(buf[17] == 0x44 && buf[20] == 0x11 && buf[21] == 3 && buf[25] == 10);
    FileGetMsg pg;
    CHECK(parseFileGet({buf.data(), n}, pg) && pg.transferId == 0x11223344u && pg.startChunk == 3 &&
          pg.path == get.path);

    // FileGetMeta: transferId status chunkCount fileSize mtimeSec nameLen name.
    FileGetMetaMsg gm;
    gm.transferId = 8;
    gm.status = static_cast<uint8_t>(FileGetStatus::Ok);
    gm.chunkCount = 2;
    gm.fileSize = kFileChunkSize + 1;
    gm.mtimeSec = 42;
    gm.name = "x.bin";
    n = buildFileGetMeta(buf, gm);
    CHECK(n == 1 + kFileGetMetaHeaderSize + gm.name.size());
    FileGetMetaMsg pgm;
    CHECK(parseFileGetMeta({buf.data(), n}, pgm) && pgm.transferId == 8 && pgm.chunkCount == 2 &&
          pgm.fileSize == kFileChunkSize + 1 && pgm.mtimeSec == 42 && pgm.name == "x.bin");
    gm.status = 7;
    CHECK(buildFileGetMeta(buf, gm) == 0);

    // FileData: transferId chunkIndex data.
    FileDataMsg fd;
    fd.transferId = 8;
    fd.chunkIndex = 1;
    fd.data = chunk;
    n = buildFileData(buf, fd);
    CHECK(n == 1 + kFileDataHeaderSize + chunk.size());
    CHECK(buf[0] == static_cast<uint8_t>(ReliableApp::FileData));
    FileDataMsg pfd;
    CHECK(parseFileData({buf.data(), n}, pfd) && pfd.transferId == 8 && pfd.chunkIndex == 1 &&
          pfd.data.size() == chunk.size());
    fd.data = {};
    CHECK(buildFileData(buf, fd) == 0);

    // FileAck: transferId chunkIndex status.
    n = buildFileAck(buf, 8, 1, 0);
    CHECK(n == 1 + kFileAckBodySize);
    FileAckMsg ack;
    CHECK(parseFileAck({buf.data(), n}, ack) && ack.transferId == 8 && ack.chunkIndex == 1 && ack.status == 0);
    CHECK(!parseFileAck({buf.data(), n - 1}, ack));

    // FileCtl: auth transferId action.
    FileCtlMsg ctl;
    ctl.auth = {2, 2};
    ctl.transferId = 8;
    ctl.action = static_cast<uint8_t>(FileCtlAction::Pause);
    n = buildFileCtl(buf, ctl);
    CHECK(n == 1 + kFileCtlBodySize);
    CHECK(buf[0] == static_cast<uint8_t>(ReliableApp::FileCtl) && buf[21] == 2);
    FileCtlMsg pctl;
    CHECK(parseFileCtl({buf.data(), n}, pctl) && pctl.transferId == 8 && pctl.action == 2);
    ctl.action = 4;
    CHECK(buildFileCtl(buf, ctl) == 0);

    // FileOp: auth requestId op pathLen path argLen arg.
    FileOpMsg op;
    op.auth = {1, 1};
    op.requestId = 3;
    op.op = static_cast<uint8_t>(FileOpKind::Rename);
    op.path = "/tmp/a.txt";
    op.arg = "b.txt";
    n = buildFileOp(buf, op);
    CHECK(n == 1 + kFileOpHeaderSize + op.path.size() + op.arg.size());
    CHECK(buf[0] == static_cast<uint8_t>(ReliableApp::FileOp) && buf[21] == 2);
    FileOpMsg pop;
    CHECK(parseFileOp({buf.data(), n}, pop) && pop.requestId == 3 && pop.op == 2 && pop.path == op.path &&
          pop.arg == op.arg);
    op.op = 0;
    CHECK(buildFileOp(buf, op) == 0);
    op.op = static_cast<uint8_t>(FileOpKind::Mkdir);
    op.arg.clear();
    n = buildFileOp(buf, op);
    CHECK(parseFileOp({buf.data(), n}, pop) && pop.arg.empty());

    // FileOpResult: requestId status.
    n = buildFileOpResult(buf, 3, FileOpStatus::NotEmpty);
    CHECK(n == 1 + kFileOpResultBodySize);
    FileOpResultMsg por;
    CHECK(parseFileOpResult({buf.data(), n}, por) && por.requestId == 3 && por.status == 3);

    // Permission bits: browse and modify are defined allow bits; the clip PNG
    // bit stays capability-only and is rejected inside an allow mask.
    CHECK((kCapFileBrowse | kCapFileModify) == 0x300 && kCapsDefined == 0x37F);
    CHECK(allowWithinCaps(kCapsDefined, kCapFileBrowse | kCapFileModify | kCapFileUpload));
    CHECK(!allowWithinCaps(kCapsDefined, kCapClipPng));
}

// ---------------------------------------------------------------------------
// v3: control-channel pointer move and probes
// ---------------------------------------------------------------------------

static void testReconnectAndSecureAttentionWire() {
    // Reconnect credential message: tag 31, ttlSec(4 LE), len(1), credential.
    CHECK(static_cast<uint8_t>(ReliableApp::ReconnectCredential) == 31);
    const std::string token = "abcdefghijklmnopqrstuvwxyzABCDEFGHIJ1234567";
    CHECK(token.size() == 43 && validReconnectCredential(token));
    CHECK(!validReconnectCredential("short"));
    CHECK(!validReconnectCredential(std::string(65, 'a')));
    CHECK(!validReconnectCredential("abcdefghijklmnop qrstuv"));
    CHECK(validReconnectCredential(std::string(16, '-')) && validReconnectCredential(std::string(64, '_')));

    uint8_t msg[128]{};
    ReconnectCredentialMsg credential{600, token};
    const size_t n = buildReconnectCredential(msg, credential);
    CHECK(n == kReconnectCredentialHeaderSize + token.size());
    CHECK(msg[0] == static_cast<uint8_t>(ReliableApp::ReconnectCredential));
    CHECK(msg[1] == 0x58 && msg[2] == 0x02 && msg[3] == 0 && msg[4] == 0);  // 600 LE
    CHECK(msg[5] == token.size());
    CHECK(std::memcmp(msg + 6, token.data(), token.size()) == 0);
    ReconnectCredentialMsg parsed;
    CHECK(parseReconnectCredential({msg, n}, parsed) && parsed.ttlSec == 600 && parsed.credential == token);
    CHECK(!parseReconnectCredential({msg, n - 1}, parsed));
    msg[n] = 0;
    CHECK(!parseReconnectCredential({msg, n + 1}, parsed));
    CHECK(buildReconnectCredential(msg, {0, token}) == 0);
    CHECK(buildReconnectCredential(msg, {kReconnectCredentialMaxTtlSec + 1, token}) == 0);
    CHECK(buildReconnectCredential(msg, {600, "bad token with space"}) == 0);
    msg[1] = 0;
    msg[2] = 0;
    CHECK(!parseReconnectCredential({msg, n}, parsed));  // ttl 0
    msg[1] = 0x58;
    msg[2] = 0x02;
    msg[6] = static_cast<uint8_t>(' ');
    CHECK(!parseReconnectCredential({msg, n}, parsed));  // invalid credential byte

    // SecureAttention InputOp: tag 6, auth revisions, seq, kind 8, empty body.
    CHECK(static_cast<uint8_t>(InputOpKind::SecureAttention) == 8);
    const AllowAuth auth{2, 3};
    uint8_t op[32]{};
    const size_t on = buildInputOpSecureAttention(op, auth, 0x0102030405060708ull);
    CHECK(on == 1 + kAllowAuthSize + 8 + 1);
    CHECK(op[0] == static_cast<uint8_t>(ReliableApp::InputOp));
    CHECK(op[1] == 2 && op[9] == 3);
    CHECK(op[17] == 8 && op[18] == 7 && op[19] == 6 && op[20] == 5 && op[21] == 4);
    CHECK(op[25] == static_cast<uint8_t>(InputOpKind::SecureAttention));
    InputOpMsg parsedOp;
    CHECK(parseInputOp({op, on}, parsedOp) && parsedOp.kind == InputOpKind::SecureAttention &&
          parsedOp.seq == 0x0102030405060708ull && parsedOp.auth.senderAllowRev == 2);
    CHECK(!parseInputOp({op, on - 1}, parsedOp));
    op[on] = 0;
    CHECK(!parseInputOp({op, on + 1}, parsedOp));

    // Capability-only bits stay out of Allow.
    CHECK(kCapSecureAttention == 0x2000);
    CHECK((kCapsDefined & kCapSecureAttention) == 0);
    CHECK(!allowWithinCaps(kCapsDefined | kCapSecureAttention, kCapSecureAttention));
    // Reserved capability bits are never defined allow bits.
    CHECK((kCapsDefined & ((1u << 12) | (1u << 15))) == 0);
    CHECK(!allowWithinCaps(0xFFFFu, 1u << 12));
    CHECK(!allowWithinCaps(0xFFFFu, 1u << 15));
}

static void testV3PointerAndProbe() {
    // PointerMove: fixed 37-byte body, exact length enforced.
    PointerMoveMsg pm;
    pm.auth = {2, 9};
    pm.pointerSeq = 17;
    pm.x = 65535;
    pm.y = 32768;
    pm.afterOp = 12;
    uint8_t msg[128];
    ByteWriter w(msg);
    write(w, pm);
    CHECK(w.ok());
    CHECK(w.size() == 1 + kPointerMoveBodySize);
    ByteReader r({msg, w.size()});
    CHECK(r.get<uint8_t>() == static_cast<uint8_t>(ControlType::PointerMove));
    const PointerMoveMsg pm2 = readPointerMove(r);
    CHECK(r.ok() && r.rest().empty());
    CHECK(pm2.pointerSeq == 17 && pm2.x == 65535 && pm2.afterOp == 12 && pm2.auth.senderAllowRev == 2);
    // One extra byte is fatal.
    ByteReader bad({msg, w.size() + 1});
    bad.get<uint8_t>();
    readPointerMove(bad);
    CHECK(!bad.ok());

    // Probe request/sent/ack round-trips.
    ByteWriter w2(msg);
    write(w2, ProbeRequestMsg{0xDEADBEEF});
    CHECK(w2.size() == 9);
    ByteReader r2({msg, w2.size()});
    r2.get<uint8_t>();
    CHECK(readProbeRequest(r2).id == 0xDEADBEEF);

    // ProbeData must fill the datagram to exactly kMaxDatagram once encrypted:
    // header(12) + type(1) + id(8) + padding(1163) + tag(16) = 1200.
    auto probeBuf = std::vector<uint8_t>(2048);
    const size_t body = writeProbeData(probeBuf, 42);
    CHECK(body == 1 + 8 + kProbePadding);
    ByteReader r3({probeBuf.data(), body});
    CHECK(r3.get<uint8_t>() == static_cast<uint8_t>(ControlType::ProbeData));
    CHECK(readProbeData(r3) == 42 && r3.ok());
    CHECK(kPacketHeaderSize + body + kAeadTagSize == kMaxDatagram);
    // A short ProbeData is rejected.
    ByteReader r4({msg, body - 1});
    r4.get<uint8_t>();
    readProbeData(r4);
    CHECK(!r4.ok());
}

// ---------------------------------------------------------------------------
// v3: authorization ledger, activation slot, input pipeline, clip clock
// ---------------------------------------------------------------------------

static void testV3AuthzLedger() {
    RemoteAuthz remote;
    bool reset = false;
    CHECK(remote.applyUpdate(2, 1, reset) == NegotiationVerdict::ProtocolError);  // no initial snapshot
    CHECK(remote.installInitial(kCapKeyPhysical | kCapTextEdit, kCapKeyPhysical) == NegotiationVerdict::Installed);
    CHECK(remote.revision() == 1);
    CHECK(remote.installInitial(kCapKeyPhysical | kCapTextEdit, kCapKeyPhysical) == NegotiationVerdict::Duplicate);
    CHECK(remote.installInitial(kCapKeyPhysical, kCapKeyPhysical) == NegotiationVerdict::ProtocolError);

    RemoteAuthz fresh;
    CHECK(fresh.installInitial(1, 3) == NegotiationVerdict::ProtocolError);  // allow exceeds caps

    CHECK(remote.applyUpdate(2, kCapKeyPhysical | kCapTextEdit, reset) == NegotiationVerdict::Installed);
    CHECK(reset);
    CHECK(remote.allow() == (kCapKeyPhysical | kCapTextEdit) && remote.revision() == 2);
    CHECK(remote.applyUpdate(2, kCapKeyPhysical | kCapTextEdit, reset) == NegotiationVerdict::Duplicate);
    CHECK(remote.applyUpdate(2, 0, reset) == NegotiationVerdict::ProtocolError);  // same rev, other content
    CHECK(remote.applyUpdate(1, 0, reset) == NegotiationVerdict::Stale);
    CHECK(remote.applyUpdate(3, kCapKeyPhysical, reset) == NegotiationVerdict::Installed);
    CHECK(reset);  // revision bump requires the input-state reset even though bits shrink
    CHECK(remote.applyUpdate(4, kCapFileUpload, reset) == NegotiationVerdict::ProtocolError);  // outside caps

    // effective mask: caps intersection & both allows, bit5 gated by bit3.
    AuthzSnapshot local{kCapClipToHost | kCapPasteVersioned | kCapKeyPhysical,
                        kCapClipToHost | kCapPasteVersioned | kCapKeyPhysical, 1};
    AuthzSnapshot peer{kCapPasteVersioned | kCapKeyPhysical, kCapPasteVersioned | kCapKeyPhysical, 1};
    // bit3 missing from peer caps: paste bit must fall even though both allow it.
    CHECK((effectiveAllow(local, peer) & kCapPasteVersioned) == 0);
    CHECK((effectiveAllow(local, peer) & kCapKeyPhysical) != 0);
    AuthzSnapshot peer2{kCapClipToHost | kCapPasteVersioned, kCapClipToHost | kCapPasteVersioned, 1};
    CHECK(effectiveAllow(local, peer2) == (kCapClipToHost | kCapPasteVersioned));
    // allow=0 is the legitimate read-only initial state.
    AuthzSnapshot ro{kCapKeyPhysical, 0, 1};
    CHECK(effectiveAllow(local, ro) == 0);
}

static void testV3HostSlot() {
    HostActivationSlot slot;
    const std::vector<uint8_t> req = {1, 1, 0, 0, 0, 0, 0, 0, 0};
    CHECK(slot.active() == false);
    CHECK(slot.tryActivate(7, req) == ActivationVerdict::Claimed);
    CHECK(slot.tryActivate(7, req) == ActivationVerdict::Replay);
    const std::vector<uint8_t> otherReq = {1, 3, 0, 0, 0, 0, 0, 0, 0};
    CHECK(slot.tryActivate(7, otherReq) == ActivationVerdict::Error);
    CHECK(slot.tryActivate(9, req) == ActivationVerdict::Ignored);
    slot.setReply(otherReq);
    CHECK(slot.reply() == otherReq);
    slot.release();
    CHECK(!slot.active());
    CHECK(slot.tryActivate(9, otherReq) == ActivationVerdict::Claimed);
}

static void testV3InputPipeline() {
    InputPipeline pipe;
    std::vector<std::vector<uint8_t>> executed;
    auto mk = [&](uint8_t t) { return std::vector<uint8_t>{t}; };
    // In-order execution.
    CHECK(pipe.push(
        1, mk(11), 1000, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::Execute; },
        executed));
    CHECK(executed.size() == 1 && executed[0][0] == 11);
    // Out-of-order buffering then gap fill.
    CHECK(pipe.push(
        3, mk(33), 1000, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::Execute; },
        executed));
    CHECK(executed.size() == 1 && pipe.buffered() == 1);
    CHECK(pipe.nextSeq() == 2);
    CHECK(pipe.push(
        2, mk(22), 1000, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::Execute; },
        executed));
    CHECK(executed.size() == 3);  // 2 then 3 released in order
    CHECK(pipe.nextSeq() == 4 && pipe.buffered() == 0);
    // Duplicate seq ignored.
    CHECK(pipe.push(
        2, mk(99), 1000, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::Execute; },
        executed));
    CHECK(executed.size() == 3);
    // Wait stalls the head; a later gate pass (after the AllowUpdate lands)
    // executes it via tick.
    CHECK(pipe.push(
        4, mk(44), 1000, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::Wait; }, executed));
    CHECK(executed.size() == 3 && pipe.nextSeq() == 4);
    bool fatal = false;
    pipe.tick(
        1500, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::Execute; }, executed, fatal);
    CHECK(executed.size() == 4 && !fatal);
    // Stale ops consume seq without executing.
    CHECK(pipe.push(
        5, mk(55), 1500, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::ConsumeStale; },
        executed));
    CHECK(executed.size() == 4 && pipe.nextSeq() == 6);  // consumed without executing

    // UDP can deliver a new-revision op before both an old-revision op and
    // the AllowUpdate. The old op must consume its slot without executing.
    InputPipeline reordered;
    std::vector<std::vector<uint8_t>> confirmed;
    uint8_t revision = 1;
    const auto gate = [&](uint64_t, const std::vector<uint8_t>& msg) {
        return msg.front() > revision   ? InputPipeline::Verdict::Wait
               : msg.front() < revision ? InputPipeline::Verdict::ConsumeStale
                                        : InputPipeline::Verdict::Execute;
    };
    CHECK(reordered.push(1, mk(2), 1500, gate, confirmed));
    CHECK(reordered.push(2, mk(1), 1500, gate, confirmed));
    CHECK(confirmed.empty() && reordered.buffered() == 2);
    revision = 2;
    reordered.tick(1501, gate, confirmed, fatal);
    CHECK(!fatal && confirmed == std::vector<std::vector<uint8_t>>{{2}} && reordered.nextSeq() == 3);

    // 5 s stall is fatal.
    CHECK(pipe.push(
        7, mk(77), 2000, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::Wait; }, executed));
    pipe.tick(
        2000, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::Wait; }, executed, fatal);
    CHECK(!fatal);
    pipe.tick(
        7'000'100, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::Wait; }, executed, fatal);
    CHECK(fatal && pipe.nextSeq() == 1);  // reset for the next activation

    // Gap expiry: hole at seq 6..8 while 9 waits.
    fatal = false;
    CHECK(pipe.push(
        9, mk(99), 8'000'000, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::Execute; },
        executed));
    pipe.tick(
        13'000'100, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::Execute; }, executed,
        fatal);
    CHECK(fatal);

    // Entry budget: 65 buffered ops overflow.
    std::vector<uint8_t> big = mk(1);
    bool ok = true;
    for (uint64_t i = 2; i <= 66 && ok; ++i)
        ok = pipe.push(
            i, big, 20'000'000, [](uint64_t, const std::vector<uint8_t>&) { return InputPipeline::Verdict::Execute; },
            executed);
    CHECK(!ok);
}

static void testHidKeyboardMap() {
    // Both directions share the table, so every entry except the documented
    // non-US '#' alias must round-trip. A scan code that appears twice with
    // the same extended flag shadows the later key (for example a wrong 'v'
    // entry would turn Left Shift into 'v').
    for (const auto& m : kHidKeyboardMap) {
        const auto fwd = hidUsageToScan(m.usage);
        CHECK(fwd && fwd->scan == m.scan && fwd->ext == m.ext);
        const auto rev = hidScanToUsage(m.scan, m.ext != 0);
        CHECK(rev.has_value());
        if (rev && m.usage != 0x32)  // non-US '#': aliases backslash scan 0x2B
            CHECK(*rev == m.usage);
    }
    auto rev = [](uint8_t scan, bool ext) { return hidScanToUsage(scan, ext).value_or(0xFFFF); };
    CHECK(rev(0x2F, false) == 0x19);  // v
    CHECK(rev(0x2A, false) == 0xE1);  // Left Shift
    CHECK(rev(0x34, false) == 0x37);  // .
    CHECK(rev(0x35, false) == 0x38);  // /
    CHECK(rev(0x48, true) == 0x52);   // Up, extended
    CHECK(rev(0x48, false) == 0x60);  // keypad 8
    CHECK(rev(0x51, false) == 0x5B);  // keypad 3
    CHECK(rev(0x49, false) == 0x61);  // keypad 9
    CHECK(rev(0x51, true) == 0x4E);   // PageDown, extended
    CHECK(rev(0x5C, true) == 0xE7);   // Right GUI

    // Linux evdev codes (X11 keycode - 8) round-trip through the scan table.
    for (const auto& m : kHidKeyboardMap) {
        const uint16_t evdev = hidScanToEvdev(m.scan, m.ext != 0);
        if (!evdev || m.usage == 0x32)
            continue;
        CHECK(evdevToHidUsage(evdev).value_or(0xFFFF) == m.usage);
    }
    CHECK(hidScanToEvdev(0x1E, false) == 30);                // KEY_A
    CHECK(hidScanToEvdev(0x48, true) == 103);                // KEY_UP
    CHECK(hidScanToEvdev(0x1C, true) == 96);                 // KEY_KPENTER
    CHECK(evdevToHidUsage(126).value_or(0xFFFF) == 0xE7);    // KEY_RIGHTMETA
    CHECK(evdevToHidUsage(72).value_or(0xFFFF) == 0x60);     // KEY_KP8
    CHECK(!evdevToHidUsage(0x1FF));
}

static void testClipVersionDecision() {
    ClipVersionState state;
    ClipStatus duplicate = ClipStatus::Applied;
    CHECK(classifyClipVersion(state, 1, ClipOrigin::Host, duplicate) == ClipVersionVerdict::Apply);

    state = {5, ClipOrigin::Host, static_cast<uint8_t>(ClipStatus::Applied), true};
    CHECK(classifyClipVersion(state, 5, ClipOrigin::Host, duplicate) == ClipVersionVerdict::Pending);
    CHECK(classifyClipVersion(state, 5, ClipOrigin::Client, duplicate) == ClipVersionVerdict::Stale);
    CHECK(classifyClipVersion(state, 4, ClipOrigin::Host, duplicate) == ClipVersionVerdict::Stale);
    CHECK(classifyClipVersion(state, 6, ClipOrigin::Host, duplicate) == ClipVersionVerdict::Apply);
    state.pending = false;
    state.status = static_cast<uint8_t>(ClipStatus::Failed);
    CHECK(classifyClipVersion(state, 5, ClipOrigin::Host, duplicate) == ClipVersionVerdict::Duplicate);
    CHECK(duplicate == ClipStatus::Failed);

    CHECK(classifyClipAuth({3, 4}, 2, 1, true) == ClipAuthVerdict::Future);
    CHECK(classifyClipAuth({1, 4}, 2, 1, true) == ClipAuthVerdict::Stale);
    CHECK(classifyClipAuth({2, 2}, 2, 1, true) == ClipAuthVerdict::Stale);  // receiver ahead
    CHECK(classifyClipAuth({2, 1}, 2, 1, false) == ClipAuthVerdict::Denied);
    CHECK(classifyClipAuth({2, 1}, 2, 1, true) == ClipAuthVerdict::Apply);

    CHECK(clipVersionPasteable(5, 5, 7, 7, 2, 2));
    CHECK(!clipVersionPasteable(5, 6, 7, 7, 2, 2));  // another session
    CHECK(!clipVersionPasteable(5, 5, 7, 6, 2, 2));  // older version
    CHECK(!clipVersionPasteable(5, 5, 7, 7, 2, 3));  // local clipboard changed since
}

static void testV3ClipClock() {
    ClipClock client(ClipOrigin::Client), host(ClipOrigin::Host);
    CHECK(client.publish() == 1);
    client.observeRemote(5);
    CHECK(client.publish() == 6);
    // (clock, origin) total order: equal clocks favor the host.
    CHECK(ClipClock::newer(5, ClipOrigin::Host, 5, ClipOrigin::Client));
    CHECK(!ClipClock::newer(5, ClipOrigin::Client, 5, ClipOrigin::Host));
    CHECK(ClipClock::newer(6, ClipOrigin::Client, 5, ClipOrigin::Host));
    CHECK(client.peerOrigin() == ClipOrigin::Host && host.peerOrigin() == ClipOrigin::Client);
}

static void testLargeFrameSerializeWindow() {
    // A 100-fragment key frame at ~2 ms per paced fragment needs ~200 ms to
    // serialize; the reassembler must not declare it lost after 20 ms.
    const auto data = makeData(100 * kMaxVideoPayload, 31);
    std::atomic<uint64_t> seq{1};
    const auto dgrams = packetize(9, FrameType::Key, data, seq);
    CHECK(dgrams.size() == 100);
    Reassembler r;
    std::vector<CompleteFrame> out;
    for (size_t i = 0; i < 10; ++i) {
        g_now += 2000;
        feed(r, dgrams[i], out);
    }
    r.expire(g_now + 100'000, 20'000);
    CHECK(r.lossEvents() == 0);
    CHECK(out.empty());
    r.expire(g_now + 3'000'000, 20'000);
    CHECK(r.lossEvents() == 1);
}

static void testHeartbeatAndSwitchMessages() {
    Ping pin{1234, 7, 11, 12};
    uint8_t buf[64];
    ByteWriter w(buf);
    write(w, pin);
    CHECK(w.ok());
    ByteReader r({buf, w.size()});
    CHECK(r.get<uint8_t>() == static_cast<uint8_t>(ControlType::Ping));
    const Ping pout = readPing(r);
    CHECK(r.ok() && r.rest().empty());
    CHECK(pout.clientTsUs == 1234 && pout.seq == 7 && pout.txRecords == 11 && pout.rxRecords == 12);

    Pong pong{1234, 5678, 7, 101, 99};
    ByteWriter w2(buf);
    write(w2, pong);
    CHECK(w2.ok());
    ByteReader r2({buf, w2.size()});
    CHECK(r2.get<uint8_t>() == static_cast<uint8_t>(ControlType::Pong));
    const Pong pout2 = readPong(r2);
    CHECK(r2.ok() && r2.rest().empty());
    CHECK(pout2.hostTsUs == 5678 && pout2.seq == 7 && pout2.hostTxRecords == 101 && pout2.hostRxRecords == 99);
    // Truncated heartbeat falls back to zeroed fields and reports failure.
    ByteReader shortPing({buf, 6});
    shortPing.get<uint8_t>();
    readPing(shortPing);
    CHECK(!shortPing.ok());

    SwitchPathMsg sw{0xAABBCCDDEEFF0011ull};
    ByteWriter w3(buf);
    write(w3, sw);
    CHECK(w3.ok());
    ByteReader r3({buf, w3.size()});
    CHECK(r3.get<uint8_t>() == static_cast<uint8_t>(ControlType::SwitchPath));
    CHECK(readSwitchPath(r3).nonce == sw.nonce);
    SwitchAckMsg ack{sw.nonce, kSwitchAccepted};
    ByteWriter w4(buf);
    write(w4, ack);
    CHECK(w4.ok());
    ByteReader r4({buf, w4.size()});
    CHECK(r4.get<uint8_t>() == static_cast<uint8_t>(ControlType::SwitchAck));
    const SwitchAckMsg aout = readSwitchAck(r4);
    CHECK(r4.ok() && aout.nonce == sw.nonce && aout.status == kSwitchAccepted);

    // Normal disconnect (0) and host-requested disconnect (1) are distinct
    // one-byte bodies; an empty or malformed body is rejected.
    ByteWriter normalBye(buf);
    write(normalBye, Bye{});
    CHECK(normalBye.size() == 2 && buf[0] == 11 && buf[1] == 0);
    ByteReader normalBody({buf + 1, 1});
    CHECK(readBye(normalBody).disconnectedByHost == false && normalBody.ok());
    ByteReader emptyBody({});
    CHECK(readBye(emptyBody).disconnectedByHost == false && !emptyBody.ok());
    ByteWriter localBye(buf);
    write(localBye, Bye{true});
    CHECK(localBye.size() == 2 && buf[0] == 11 && buf[1] == 1);
    ByteReader localBody({buf + 1, 1});
    CHECK(readBye(localBody).disconnectedByHost && localBody.ok());
    uint8_t badBye[] = {11, 2};
    ByteReader badValue({badBye + 1, 1});
    readBye(badValue);
    CHECK(!badValue.ok());
    uint8_t extraBye[] = {11, 0, 0};
    ByteReader extraBody({extraBye + 1, 2});
    readBye(extraBody);
    CHECK(!extraBody.ok());
}

static void testPathQuality() {
    const uint64_t t0 = 10'000'000;
    PathQuality q;
    CHECK(!q.usable(t0));
    q.notePingSent(1, t0);
    CHECK(q.notePong(1, 20'000, t0 + 20'000));
    CHECK(!q.notePong(1, 20'000, t0 + 40'000));  // duplicate answer
    q.notePingSent(2, t0 + 1'000'000);
    CHECK(q.notePong(2, 22'000, t0 + 1'022'000));
    CHECK(q.usable(t0 + 1'022'000));
    CHECK(q.srttUs() >= 20'000 && q.srttUs() < 23'000);
    CHECK(q.jitterUs() < 2'000);
    CHECK(q.score() > 900);

    // Latency and jitter lower the score.
    PathQuality slow;
    for (uint32_t i = 1; i <= 4; ++i) {
        slow.notePingSent(i, t0 + i * 1'000'000);
        CHECK(slow.notePong(i, 400'000 + (i % 2) * 100'000, t0 + i * 1'000'000 + 400'000));
    }
    CHECK(slow.usable(t0 + 4'400'000));
    CHECK(slow.score() < q.score() - 100);

    // Expired heartbeats become loss and make the path unusable.
    PathQuality lossy;
    lossy.notePingSent(1, t0);
    lossy.notePong(1, 20'000, t0 + 20'000);
    lossy.notePingSent(2, t0 + 1'000'000);
    lossy.notePong(2, 20'000, t0 + 1'020'000);
    for (uint32_t i = 3; i <= 10; ++i) {
        lossy.notePingSent(i, t0 + i * 1'000'000);
        lossy.tick(t0 + i * 1'000'000 + 2'000'000);
    }
    CHECK(lossy.pingLossPermille() > 400);
    CHECK(!lossy.usable(t0 + 12'000'000));

    // Media loss moves the estimate even when the heartbeat is healthy.
    PathQuality media;
    media.notePingSent(1, t0);
    media.notePong(1, 20'000, t0 + 20'000);
    media.notePingSent(2, t0 + 1'000'000);
    media.notePong(2, 20'000, t0 + 1'020'000);
    const int healthy = media.score();
    media.noteMediaLoss(100, 900);
    CHECK(media.lossPermille() >= 100);
    CHECK(media.score() < healthy - 100);

    // Directional record counters catch client->host loss a heartbeat misses.
    PathQuality oneWay;
    oneWay.notePingSent(1, t0);
    oneWay.notePong(1, 20'000, t0 + 20'000);
    oneWay.notePingSent(2, t0 + 1'000'000);
    oneWay.notePong(2, 20'000, t0 + 1'020'000);
    oneWay.noteCounters(100, 80, 100, 99);
    CHECK(oneWay.lossPermille() > 100);
    CHECK(oneWay.lossPermille() < 300);

    // Hysteresis: a small lead never switches, an unusable path is replaced.
    CHECK(!PathChoice::challengerWins(1000, 970, true));
    CHECK(PathChoice::challengerWins(1060, 1000, true));
    CHECK(PathChoice::challengerWins(10, 900, false));
    CHECK(rankedPathScore(900, true, false) > rankedPathScore(900, false, false));
    CHECK(rankedPathScore(900, false, false) > rankedPathScore(900, false, true));
}

static void testFecRecovery() {
    const auto data = makeData(4 * kMaxVideoPayload - 100, 21);  // exactly four fragments
    std::atomic<uint64_t> seq{1};
    std::vector<Datagram> dgrams;
    const bool ok = packetizeFrame(
        {77, FrameType::Key, Codec::Hevc, 1000}, data, 7, seq,
        [&](std::span<const uint8_t> d) { dgrams.emplace_back(d.begin(), d.end()); },
        /*fecGroupSize=*/4);
    CHECK(ok);
    CHECK(dgrams.size() == 5);  // four data fragments + one parity

    {
        Reassembler r;
        std::vector<CompleteFrame> out;
        g_now += 1000;
        for (const size_t i : {0, 1, 3, 4})  // fragment 2 is lost, parity repairs it
            feed(r, dgrams[i], out);
        CHECK(out.size() == 1);
        CHECK(out[0].frameId == 77);
        CHECK(out[0].data == data);
    }
    {
        // Two holes in one group exceed the parity's repair power.
        Reassembler r;
        std::vector<CompleteFrame> out;
        g_now += 1000;
        for (const size_t i : {0, 3, 4})
            feed(r, dgrams[i], out);
        CHECK(out.empty());
    }
    {
        // Without parity the same single loss strands the frame.
        std::atomic<uint64_t> seq2{1};
        std::vector<Datagram> plain;
        CHECK(packetizeFrame(
            {78, FrameType::Key, Codec::Hevc, 1000}, data, 7, seq2,
            [&](std::span<const uint8_t> d) { plain.emplace_back(d.begin(), d.end()); }, 0));
        CHECK(plain.size() == 4);
        Reassembler r;
        std::vector<CompleteFrame> out;
        g_now += 1000;
        for (const size_t i : {0, 1, 3})
            feed(r, plain[i], out);
        CHECK(out.empty());
    }
    {
        // A one-fragment frame gets a parity duplicate: losing the data
        // packet still recovers the frame instead of creating an unseen hole.
        const auto small = makeData(400, 9);
        std::atomic<uint64_t> seq3{5};
        std::vector<Datagram> pk;
        CHECK(packetizeFrame(
            {79, FrameType::Key, Codec::Hevc, 1000}, small, 7, seq3,
            [&](std::span<const uint8_t> d) { pk.emplace_back(d.begin(), d.end()); }, 2));
        CHECK(pk.size() == 2);
        Reassembler r;
        std::vector<CompleteFrame> out;
        g_now += 1000;
        feed(r, pk[1], out);  // data packet lost, parity carries the frame
        CHECK(out.size() == 1 && out.front().data == small);
    }
}

static void testPacedFrameWithParityDoesNotExpireEarly() {
    // Twenty data fragments (one lost in the middle) plus five parity
    // fragments paced at 1 ms. The old budget only counted missing data and
    // expired before the parity fragment covering the hole was sent.
    const auto data = makeData(20 * kMaxVideoPayload, 33);
    std::atomic<uint64_t> seq{1};
    std::vector<Datagram> pk;
    CHECK(packetizeFrame(
        {80, FrameType::Key, Codec::Hevc, 1000}, data, 7, seq,
        [&](std::span<const uint8_t> d) { pk.emplace_back(d.begin(), d.end()); }, 4));
    CHECK(pk.size() == 25);
    Reassembler r;
    std::vector<CompleteFrame> out;
    g_now = 5'000'000;
    for (size_t i = 0; i < pk.size(); ++i) {  // fragment 5's data packet is lost
        g_now += 1000;
        if (i != 5)
            feed(r, pk[i], out);
        r.expire(g_now, 20'000);
    }
    CHECK(out.size() == 1 && out.front().data == data && r.lossEvents() == 0);
}

static void testLateRetransmitDoesNotResurrectLostFrame() {
    Reassembler r;
    std::vector<CompleteFrame> out;
    std::atomic<uint64_t> seq{1};
    g_now = 6'000'000;
    feed(r, packetize(1, FrameType::Key, makeData(100, 1), seq).front(), out);
    const auto lost = packetize(2, FrameType::Delta, makeData(3 * kMaxVideoPayload, 2), seq);
    feed(r, lost[0], out);
    r.expire(g_now, 20'000);
    r.expire(g_now + 25'000, 20'000);
    CHECK(r.needKeyFrame() && r.lossEvents() == 1);
    // Late fragments of the abandoned frame must be ignored rather than
    // recreating a slot that expires again.
    feed(r, lost[1], out);
    feed(r, lost[2], out);
    CHECK(out.size() == 1 && r.lossEvents() == 1);
    const auto key = packetize(3, FrameType::Key, makeData(200, 3), seq);
    feed(r, key.front(), out);
    CHECK(out.size() == 2 && out.back().frameId == 3);
}

static void testFecGroupsAndReordering() {
    // Check the wire XOR against a byte-wise reference, independent of
    // recovery. Cover a singleton tail, short final group and short payload.
    for (uint16_t group : std::array<uint16_t, 5>{2, 4, 6, 10, 32}) {
        for (size_t tail : {0, 1, 2}) {
            const size_t count = group * 2 + tail;
            auto data = makeData((count - 1) * kMaxVideoPayload + 19, 73);
            std::atomic<uint64_t> seq{1};
            std::vector<Datagram> pk;
            CHECK(packetizeFrame(
                {1, FrameType::Key}, data, 7, seq, [&](auto d) { pk.emplace_back(d.begin(), d.end()); }, group));
            const size_t parityCount = (count + group - 1) / group;
            CHECK(pk.size() == count + parityCount);
            Reassembler rx;
            std::vector<CompleteFrame> out;
            for (size_t j = count; j < pk.size(); ++j) {
                ByteReader rd(pk[j]);
                readPacketHeader(rd);
                const auto h = readVideoHeader(rd);
                CHECK(isFecParity(h) && fecGroupSize(h) == group);
                CHECK(h.fragCount == pk.size() - count && h.fragIndex == j - count);
                const size_t start = (j - count) * group * kMaxVideoPayload;
                const size_t end = std::min(start + group * kMaxVideoPayload, data.size());
                const size_t parityLen = std::min<size_t>(kMaxVideoPayload, data.size() - start);
                std::vector<uint8_t> expected(parityLen, 0);
                for (size_t i = start; i < end; ++i)
                    expected[i % kMaxVideoPayload] ^= data[i];
                CHECK(std::ranges::equal(expected, rd.rest()));
                feed(rx, pk[j], out);  // parity before data, also duplicated
                feed(rx, pk[j], out);
            }
            for (size_t i = count; i-- > 0;) {
                // Lose one per protected group, including the trailing
                // singleton, whose parity is a duplicate of it.
                if (i % group == group - 1 || i == count - 1)
                    continue;
                feed(rx, pk[i], out);
            }
            CHECK(out.size() == 1 && out.front().data == data);
        }
    }
}

static void testNackBitmapBoundaries() {
    std::atomic<uint64_t> seq{0};
    const auto data = makeData(18 * kMaxVideoPayload + 1, 42);
    const auto pk = packetize(1, FrameType::Key, data, seq);
    Reassembler rx;
    std::vector<CompleteFrame> out;
    std::vector<NackRequest> requests;
    for (size_t i = 0; i <= 16; ++i)
        if (i != 0 && i != 7 && i != 8 && i != 15)
            feed(rx, pk[i], out);
    rx.collectNacks(g_now + 100, 0, requests);
    CHECK(requests.size() == 1 && requests[0].bitmap == Datagram({0x81, 0x81, 0}));
    requests.clear();
    for (int i : {8, 7, 0, 15, 15})
        feed(rx, pk[i], out);
    rx.collectNacks(g_now + 16'000, 0, requests);
    CHECK(requests.size() == 1 && requests[0].bitmap == Datagram({0, 0, 6}));
    feed(rx, pk[18], out);
    feed(rx, pk[17], out);
    CHECK(out.size() == 1 && out.front().data == data);
}

static void testMultiClientMediaAggregation() {
    // Empty and single-client cases preserve exact values.
    {
        const auto empty = aggregateMediaNeeds({});
        CHECK(empty.codecCaps == 0 && empty.capBitrateMbps == 0 && empty.capFps == 0);
        CHECK(empty.codecPref == kMediaCodecAuto && empty.chromaPref == kMediaChromaAuto);
    }
    {
        const ClientMediaNeed one{kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444 | kCodecCapHevcChroma444, 25,
                                  120, static_cast<uint8_t>(Codec::Hevc), kMediaChromaYuv444};
        const auto res = aggregateMediaNeeds({&one, 1});
        CHECK(res.codecCaps == one.codecCaps && res.capBitrateMbps == 25 && res.capFps == 120);
        CHECK(res.codecPref == static_cast<uint8_t>(Codec::Hevc) && res.chromaPref == kMediaChromaYuv444);
    }
    // Intersection of codec caps and minimum non-zero bitrate/fps ceilings.
    {
        const std::vector<ClientMediaNeed> clients = {
            {kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444 | kCodecCapHevcChroma444, 30, 120,
             static_cast<uint8_t>(Codec::Hevc), kMediaChromaYuv444},
            {kCodecCapH264, 0, 60, kMediaCodecAuto, kMediaChromaAuto},
        };
        const auto res = aggregateMediaNeeds(clients);
        CHECK(res.codecCaps == kCodecCapH264);
        CHECK(res.capBitrateMbps == 30);
        CHECK(res.capFps == 60);
        CHECK(res.codecPref == static_cast<uint8_t>(Codec::Hevc));
        CHECK(res.chromaPref == kMediaChromaYuv444);
    }
    // Conflicting codec preferences fall back to H.264; conflicting 4:4:4 vs 4:2:0 picks 4:2:0.
    {
        const std::vector<ClientMediaNeed> clients = {
            {kCodecCapH264 | kCodecCapHevc, 20, 60, static_cast<uint8_t>(Codec::Hevc), kMediaChromaYuv444},
            {kCodecCapH264 | kCodecCapHevc, 10, 30, static_cast<uint8_t>(Codec::H264), kMediaChromaYuv420},
        };
        const auto res = aggregateMediaNeeds(clients);
        CHECK(res.capBitrateMbps == 10 && res.capFps == 30);
        CHECK(res.codecPref == static_cast<uint8_t>(Codec::H264));
        CHECK(res.chromaPref == kMediaChromaYuv420);
    }
    // Unknown codecCaps (0) does not wipe out another client's known caps.
    {
        const std::vector<ClientMediaNeed> clients = {
            {0, 0, 0, kMediaCodecAuto, kMediaChromaGray},
            {kCodecCapH264 | kCodecCapHevc, 15, 0, kMediaCodecAuto, kMediaChromaAuto},
        };
        const auto res = aggregateMediaNeeds(clients);
        CHECK(res.codecCaps == (kCodecCapH264 | kCodecCapHevc));
        CHECK(res.capBitrateMbps == 15 && res.capFps == 0);
        CHECK(res.chromaPref == kMediaChromaGray);
        CHECK(!res.codecCapsConflict);
    }
    // Disjoint codec caps do not collapse to 0 ("unrestricted") and flag conflict.
    {
        const std::vector<ClientMediaNeed> clients = {
            {kCodecCapH264, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
            {kCodecCapHevc, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
        };
        const auto res = aggregateMediaNeeds(clients);
        CHECK(res.codecCaps == kCodecCapH264);
        CHECK(res.codecCapsConflict);
    }
    // The reserved old global 4:4:4 bit grants no support for either codec.
    {
        const uint8_t reserved444 = 1 << 2;
        const std::vector<ClientMediaNeed> clients = {
            {kCodecCapH264 | kCodecCapHevc | reserved444, 0, 0, kMediaCodecAuto, kMediaChromaYuv444},
            {kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
        };
        const auto res = aggregateMediaNeeds(clients);
        CHECK((res.codecCaps & (kCodecCapH264 | kCodecCapHevc)) == (kCodecCapH264 | kCodecCapHevc));
        CHECK(!res.codecCapsConflict);
        CHECK(!codecCapsSupport444(res.codecCaps, Codec::H264));
        CHECK(!codecCapsSupport444(res.codecCaps, Codec::Hevc));
        CHECK(!codecCapsSupport444(reserved444, Codec::H264));
        CHECK(!codecCapsSupport444(reserved444, Codec::Hevc));
    }
    // Two clients with per-codec claims keep both bits where they agree.
    {
        const std::vector<ClientMediaNeed> clients = {
            {kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444 | kCodecCapHevcChroma444, 0, 0, kMediaCodecAuto,
             kMediaChromaAuto},
            {kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
        };
        const auto res = aggregateMediaNeeds(clients);
        CHECK(codecCapsSupport444(res.codecCaps, Codec::H264));
        CHECK(!codecCapsSupport444(res.codecCaps, Codec::Hevc));
        CHECK(!res.codecCapsConflict);
    }
    // A client without any 4:4:4 claim clears both codec claims even when
    // another client advertises both per-codec bits.
    {
        const std::vector<ClientMediaNeed> clients = {
            {kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444 | kCodecCapHevcChroma444, 0, 0, kMediaCodecAuto,
             kMediaChromaYuv444},
            {kCodecCapH264 | kCodecCapHevc, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
        };
        const auto res = aggregateMediaNeeds(clients);
        CHECK(!codecCapsSupport444(res.codecCaps, Codec::H264));
        CHECK(!codecCapsSupport444(res.codecCaps, Codec::Hevc));
    }
    // Disjoint codec bits still conflict regardless of 4:4:4 claims.
    {
        const std::vector<ClientMediaNeed> clients = {
            {kCodecCapH264 | kCodecCapH264Chroma444, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
            {kCodecCapHevc | kCodecCapHevcChroma444, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
        };
        const auto res = aggregateMediaNeeds(clients);
        CHECK(res.codecCapsConflict);
        CHECK((res.codecCaps & (kCodecCapH264 | kCodecCapHevc)) == kCodecCapH264);
        CHECK(!codecCapsSupport444(res.codecCaps, Codec::H264));
        CHECK(!codecCapsSupport444(res.codecCaps, Codec::Hevc));
    }
}

static void testNewCodecProtocolCompat() {
    static_assert(static_cast<uint8_t>(Codec::H264) == 0 && static_cast<uint8_t>(Codec::Hevc) == 1);
    static_assert(static_cast<uint8_t>(Codec::Av1) == 2 && static_cast<uint8_t>(Codec::Vp9) == 3);
    static_assert(kCodecCapAv1 == 0x20 && kCodecCapVp9 == 0x40);
    // Legacy caps==0 keeps H.264/HEVC unrestricted but never implies AV1/VP9.
    CHECK(codecCapsAllowCodec(0, Codec::H264) && codecCapsAllowCodec(0, Codec::Hevc));
    CHECK(!codecCapsAllowCodec(0, Codec::Av1) && !codecCapsAllowCodec(0, Codec::Vp9));
    CHECK(codecCapsAllowCodec(kCodecCapAv1, Codec::Av1) && !codecCapsAllowCodec(kCodecCapAv1, Codec::Vp9));
    CHECK(codecCapsAllowCodec(kCodecCapVp9, Codec::Vp9) && !codecCapsAllowCodec(kCodecCapVp9, Codec::Av1));
    CHECK(!codecCapsAllowCodec(kCodecCapH264 | kCodecCapHevc, Codec::Av1));
    // 4:4:4 is never implied for the new codecs.
    CHECK(!codecCapsSupport444(0, Codec::Av1) && !codecCapsSupport444(0, Codec::Vp9));
    CHECK(!codecCapsSupport444(0xff, Codec::Av1) && !codecCapsSupport444(0xff, Codec::Vp9));
    CHECK(codecCapsSupport444(0, Codec::H264) && codecCapsSupport444(0, Codec::Hevc));

    // Video header codec byte round-trips values 2/3 without changing layout.
    {
        std::array<uint8_t, kVideoHeaderSize> bytes{};
        VideoHeader in{42, 1, 2, FrameType::Key, Codec::Av1, 0, 1234, 99};
        ByteWriter w(bytes);
        write(w, in);
        CHECK(w.ok() && w.size() == kVideoHeaderSize);
        CHECK(bytes[9] == static_cast<uint8_t>(Codec::Av1));
        ByteReader r(bytes);
        const VideoHeader out = readVideoHeader(r);
        CHECK(r.ok() && out.frameId == 42 && out.codec == Codec::Av1 && out.captureTsUs == 1234);
        in.codec = Codec::Vp9;
        ByteWriter w2(bytes);
        write(w2, in);
        ByteReader r2(bytes);
        const VideoHeader out2 = readVideoHeader(r2);
        CHECK(r2.ok() && out2.codec == Codec::Vp9);
    }
    // SessionConfig/MediaInfo carry new codec values and bits in their existing bytes.
    {
        uint8_t msg[32];
        SessionConfigMsg cfg{9, 20, 120, static_cast<uint8_t>(Codec::Vp9), kMediaChromaGray};
        const size_t n = buildSessionConfig(msg, cfg);
        SessionConfigMsg parsed;
        CHECK(n == 1 + kSessionConfigBodySize && parseSessionConfig({msg, n}, parsed));
        CHECK(parsed.codec == static_cast<uint8_t>(Codec::Vp9) && parsed.chroma == kMediaChromaGray);
        MediaInfoMsg info{kCodecCapH264 | kCodecCapHevc | kCodecCapAv1 | kCodecCapVp9,
                          kChromaCapYuv420 | kChromaCapGray,
                          144,
                          30,
                          30000,
                          7};
        const size_t mn = buildMediaInfo(msg, info);
        MediaInfoMsg parsedInfo;
        CHECK(mn == 1 + kMediaInfoBodySize && parseMediaInfo({msg, mn}, parsedInfo));
        CHECK(parsedInfo.codecCaps == info.codecCaps);
    }
    // Multi-client aggregation: single client values preserved; new codecs need
    // every client explicit, older caps==0 clients clear them.
    {
        const ClientMediaNeed one{kCodecCapH264 | kCodecCapHevc | kCodecCapAv1, 0, 0, static_cast<uint8_t>(Codec::Av1),
                                  kMediaChromaAuto};
        const auto single = aggregateMediaNeeds({&one, 1});
        CHECK(single.codecCaps == one.codecCaps && single.codecPref == static_cast<uint8_t>(Codec::Av1));
        const std::vector<ClientMediaNeed> both = {
            {kCodecCapH264 | kCodecCapHevc | kCodecCapAv1 | kCodecCapVp9, 0, 0, static_cast<uint8_t>(Codec::Av1),
             kMediaChromaAuto},
            {kCodecCapH264 | kCodecCapHevc | kCodecCapAv1 | kCodecCapVp9, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
        };
        const auto bothRes = aggregateMediaNeeds(both);
        CHECK((bothRes.codecCaps & (kCodecCapAv1 | kCodecCapVp9)) == (kCodecCapAv1 | kCodecCapVp9));
        CHECK(bothRes.codecPref == static_cast<uint8_t>(Codec::Av1));
        const std::vector<ClientMediaNeed> withLegacy = {
            {kCodecCapH264 | kCodecCapHevc | kCodecCapAv1 | kCodecCapVp9, 0, 0, static_cast<uint8_t>(Codec::Av1),
             kMediaChromaAuto},
            {0, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
        };
        const auto legacyRes = aggregateMediaNeeds(withLegacy);
        CHECK((legacyRes.codecCaps & (kCodecCapH264 | kCodecCapHevc)) == (kCodecCapH264 | kCodecCapHevc));
        CHECK((legacyRes.codecCaps & kCodecCapNewCodecs) == 0);
        const std::vector<ClientMediaNeed> withOldExplicit = {
            {kCodecCapH264 | kCodecCapHevc | kCodecCapAv1, 0, 0, static_cast<uint8_t>(Codec::Av1), kMediaChromaAuto},
            {kCodecCapH264 | kCodecCapHevc, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
        };
        const auto explicitRes = aggregateMediaNeeds(withOldExplicit);
        CHECK((explicitRes.codecCaps & (kCodecCapH264 | kCodecCapHevc)) == (kCodecCapH264 | kCodecCapHevc));
        CHECK((explicitRes.codecCaps & kCodecCapAv1) == 0);
        // A client omitting only AV1 clears AV1 but keeps VP9 if everyone has it.
        const std::vector<ClientMediaNeed> av1Missing = {
            {kCodecCapH264 | kCodecCapHevc | kCodecCapAv1 | kCodecCapVp9, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
            {kCodecCapH264 | kCodecCapHevc | kCodecCapVp9, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
        };
        const auto missingRes = aggregateMediaNeeds(av1Missing);
        CHECK((missingRes.codecCaps & kCodecCapAv1) == 0);
        CHECK((missingRes.codecCaps & kCodecCapVp9) == kCodecCapVp9);
        // Disjoint new-only clients do not collapse to 0 ("unrestricted").
        const std::vector<ClientMediaNeed> disjointNew = {
            {kCodecCapAv1, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
            {kCodecCapVp9, 0, 0, kMediaCodecAuto, kMediaChromaAuto},
        };
        const auto disjointRes = aggregateMediaNeeds(disjointNew);
        CHECK(disjointRes.codecCapsConflict);
        CHECK(disjointRes.codecCaps != 0);
    }
    // Resource policy: old signed policies leave new bits clear; explicit
    // policy bits gate MediaInfo capability advertisement.
    {
        ResourcePolicy p;
        const MediaInfoMsg info{kCodecCapH264 | kCodecCapHevc | kCodecCapAv1 | kCodecCapVp9, kChromaCapYuv420, 60, 0};
        const auto all = p.media(info, 0);
        CHECK((all.codecCaps & (kCodecCapAv1 | kCodecCapVp9)) == (kCodecCapAv1 | kCodecCapVp9));
        p.flags &= ~((1u << ResourcePolicy::Av1) | (1u << ResourcePolicy::Vp9));
        const auto restricted = p.media(info, 0);
        CHECK((restricted.codecCaps & kCodecCapNewCodecs) == 0);
        CHECK((restricted.codecCaps & (kCodecCapH264 | kCodecCapHevc)) == (kCodecCapH264 | kCodecCapHevc));
        // An old master's signed flags never set bits 27/28.
        ResourcePolicy old;
        old.flags &= (1u << 27) - 1;
        CHECK(!old.has(ResourcePolicy::Av1) && !old.has(ResourcePolicy::Vp9));
        CHECK((old.media(info, 0).codecCaps & kCodecCapNewCodecs) == 0);
        // A legacy client (caps==0) needs at least one legacy codec in policy.
        const MediaInfoMsg newOnly{kCodecCapAv1 | kCodecCapVp9, kChromaCapYuv420, 60, 0};
        ResourcePolicy allowNew;
        CHECK(!allowNew.clientCompatible(newOnly, 0, 0));
        CHECK(allowNew.clientCompatible(newOnly, 0, kCodecCapAv1));
        CHECK(allowNew.clientCompatible(info, 0, 0));
    }
}

static void testCodecCaps444() {
    CHECK(codecCapsSupport444(0, Codec::H264));
    CHECK(codecCapsSupport444(0, Codec::Hevc));
    const uint8_t reserved = 1 << 2;
    CHECK(!codecCapsSupport444(reserved, Codec::H264));
    CHECK(!codecCapsSupport444(reserved, Codec::Hevc));
    CHECK(codecCapsSupport444(kCodecCapH264Chroma444, Codec::H264));
    CHECK(!codecCapsSupport444(kCodecCapH264Chroma444, Codec::Hevc));
    CHECK(!codecCapsSupport444(kCodecCapHevcChroma444, Codec::H264));
    CHECK(codecCapsSupport444(kCodecCapHevcChroma444, Codec::Hevc));
    const uint8_t bothCodecs = kCodecCapH264 | kCodecCapHevc;
    CHECK(!codecCapsSupport444(bothCodecs, Codec::H264));
    CHECK(!codecCapsSupport444(bothCodecs, Codec::Hevc));
    CHECK(codecCapsSupport444(bothCodecs | kCodecCapH264Chroma444 | kCodecCapHevcChroma444, Codec::H264));
    CHECK(codecCapsSupport444(bothCodecs | kCodecCapH264Chroma444 | kCodecCapHevcChroma444, Codec::Hevc));
}

static void testRewritePacketSeq() {
    std::atomic<uint64_t> seq{1};
    const auto data = makeData(2500, 3);
    std::vector<Datagram> frags;
    CHECK(packetizeFrame(
        {9, FrameType::Key, Codec::Hevc, 12345}, data, 42, seq,
        [&](std::span<const uint8_t> d) { frags.emplace_back(d.begin(), d.end()); }, 2));
    CHECK(frags.size() >= 3);
    Datagram copy = frags[0];
    CHECK(rewritePacketSeq(copy, 0x0102030405060708ull));
    ByteReader r(copy);
    const PacketHeader ph = readPacketHeader(r);
    const VideoHeader vh = readVideoHeader(r);
    CHECK(r.ok());
    CHECK(ph.channel == Channel::Video && ph.session == 42 && ph.seq == 0x0102030405060708ull);
    CHECK(vh.frameId == 9 && vh.fragIndex == 0 && vh.type == FrameType::Key);
    // Short buffer rejected.
    uint8_t small[8] = {};
    CHECK(!rewritePacketSeq(small, 1));
}

static void testTcpProxy(bool socks5, const char* proxyHost = "127.0.0.1") {
    struct Proxy {
        uv_tcp_t peer{};
        uv_write_t writes[2]{};
        std::string input;
        std::string replies[2];
        bool socks5;
        int step = 0;
        char buffer[512];
    } proxy{.socks5 = socks5};

    uv_loop_t loop;
    CHECK(uv_loop_init(&loop) == 0);
    uv_tcp_t listener;
    uv_tcp_init(&loop, &listener);
    uv_tcp_init(&loop, &proxy.peer);
    listener.data = &proxy;
    proxy.peer.data = &proxy;
    sockaddr_in address;
    uv_ip4_addr("127.0.0.1", 0, &address);
    CHECK(uv_tcp_bind(&listener, reinterpret_cast<const sockaddr*>(&address), 0) == 0);
    CHECK(uv_listen(reinterpret_cast<uv_stream_t*>(&listener), 1, [](uv_stream_t* listener, int status) {
              CHECK(status == 0);
              if (status != 0)
                  return;
              auto& proxy = *static_cast<Proxy*>(listener->data);
              CHECK(uv_accept(listener, reinterpret_cast<uv_stream_t*>(&proxy.peer)) == 0);
              uv_read_start(
                  reinterpret_cast<uv_stream_t*>(&proxy.peer),
                  [](uv_handle_t* handle, size_t, uv_buf_t* buffer) {
                      auto& proxy = *static_cast<Proxy*>(handle->data);
                      *buffer = uv_buf_init(proxy.buffer, sizeof(proxy.buffer));
                  },
                  [](uv_stream_t* peer, ssize_t n, const uv_buf_t* buf) {
                      if (n <= 0)
                          return;
                      auto& proxy = *static_cast<Proxy*>(peer->data);
                      proxy.input.append(buf->base, static_cast<size_t>(n));
                      std::string expected;
                      if (!proxy.socks5) {
                          expected = "CONNECT master.invalid:47810 HTTP/1.1\r\nHost: master.invalid:47810\r\n\r\n";
                      } else if (proxy.step == 0) {
                          expected = std::string("\x05\x01\x00", 3);
                      } else {
                          expected = std::string("\x05\x01\x00\x03\x0e", 5) + "master.invalid" + "\xba\xc2";
                      }
                      if (proxy.input.size() < expected.size())
                          return;
                      CHECK(proxy.input == expected);
                      proxy.input.clear();
                      const int step = proxy.step++;
                      auto& response = proxy.replies[step];
                      if (proxy.socks5 && step == 0) {
                          response.assign("\x05\x00", 2);
                      } else {
                          uv_read_stop(peer);
                          response = proxy.socks5 ? std::string("\x05\x00\x00\x01\x7f\x00\x00\x01\x00\x00", 10)
                                                  : "HTTP/1.1 200 Connection Established\r\n\r\n";
                          const uint8_t body[] = {'h', 'e', 'y'};
                          uint8_t framed[sizeof(body) + kRecordLenSize];
                          const auto size = writeRecordFramed(framed, body);
                          response.append(reinterpret_cast<const char*>(framed), size);
                      }
                      auto reply = uv_buf_init(response.data(), static_cast<unsigned>(response.size()));
                      CHECK(uv_write(&proxy.writes[step], peer, &reply, 1, nullptr) == 0);
                  });
          }) == 0);
    int addressSize = sizeof(address);
    CHECK(uv_tcp_getsockname(&listener, reinterpret_cast<sockaddr*>(&address), &addressSize) == 0);

    TcpConn conn;
    std::atomic<int> stage = 0;
    CHECK(conn.start(
        {0, 47810}, [&] { stage = 1; },
        [&](const uint8_t* rec, size_t size) {
            stage = stage == 1 && size == 3 && std::memcmp(rec, "hey", 3) == 0 ? 2 : -1;
        },
        [] {}, 1500, {proxyHost, ntohs(address.sin_port), socks5}, "master.invalid"));
    const auto deadline = std::chrono::steady_clock::now() + std::chrono::seconds(3);
    while (stage >= 0 && stage < 2 && std::chrono::steady_clock::now() < deadline) {
        uv_run(&loop, UV_RUN_NOWAIT);
        std::this_thread::sleep_for(std::chrono::milliseconds(1));
    }
    CHECK(stage == 2);
    conn.close();
    uv_close(reinterpret_cast<uv_handle_t*>(&proxy.peer), nullptr);
    uv_close(reinterpret_cast<uv_handle_t*>(&listener), nullptr);
    uv_run(&loop, UV_RUN_DEFAULT);
    CHECK(uv_loop_close(&loop) == 0);
}

static void testSessionGrantWire() {
    static_assert(kGrantSize == 271);
    constexpr std::string_view golden =
        "524653470666687aadf862bd776c8fc18b8e9f8e20089714856ee233b3902a591d0d5f2925b7bd55c11b781b"
        "0ccc43aa6e57f9dadf0660e9d1d4e27e0979ee43a407d454ae000102030405060708090a0b0c0d0e0f313233"
        "343536373839630dcd2966c4336691125448bbb25b4ff412a49c732db2c8abc1b8581bd710dd101112131415"
        "161718191a1b1c1d1e1f0508070605040302011807060504030201202122232425262728292a2b2c2d2e2f30"
        "3132333435363738393a3b3c3d3e3f404142434445464748494a4b4c4d4e4f";
    SessionGrantBytes bytes{};
    const auto digit = [](char c) { return c <= '9' ? c - '0' : c - 'a' + 10; };
    for (size_t i = 0; i < golden.size() / 2; ++i)
        bytes[i] = static_cast<uint8_t>((digit(golden[2 * i]) << 4) | digit(golden[2 * i + 1]));
    SessionGrant grant;
    CHECK(parseSessionGrant(bytes, grant));
    CHECK(grant.issued == 0x0102030405060708ull && grant.expires == 0x0102030405060718ull);
    CHECK(std::memcmp(grant.device.data(), "123456789", 9) == 0);
    CHECK(grant.organization.front() == 0 && grant.organization.back() == 15);
    CHECK(grant.actor.front() == 16 && grant.actor.back() == 31);
    CHECK(grant.jti.front() == 32 && grant.jti.back() == 47);
    CHECK(grant.controller.front() == 48 && grant.controller.back() == 79);
    CHECK(grant.permissions == (kGrantView | kGrantClipboard));
    CHECK(grantAllow(grant.permissions) == (kCapClipToHost | kCapClipFromHost));
    CHECK(!parseSessionGrant(std::span(bytes).first(kGrantSignedSize), grant));
    bytes[142] = kGrantInput;
    CHECK(!parseSessionGrant(bytes, grant));
    bytes[142] = kGrantView;
    bytes[4] = static_cast<uint8_t>(kGrantVersion + 1);
    CHECK(!parseSessionGrant(bytes, grant));
    CHECK(kGrantVersion == 6 && kManagedProtocolVersion == 7 && kGrantHeader[4] == 6);
}

static void testGrantRevocation() {
    IdentityKey issuer, host;
    CHECK(generateIdentityKeyPair(issuer.pk, issuer.sk));
    CHECK(generateIdentityKeyPair(host.pk, host.sk));
    GrantBinding binding;
    std::copy_n(issuer.pk, 32, binding.issuerKey.begin());
    std::memcpy(binding.device.data(), "123456789", 9);
    relay::Jti id{}, result{};
    for (uint8_t i = 0; i < 16; ++i)
        id[i] = i;
    constexpr uint64_t ts = 0x0102030405060708ull;
    const auto active = relay::leaseRecord(relay::Type::GrantStatus, binding.device, id, true, ts, host.sk);
    const uint8_t expected[] = {'T', 'F', 'R', '3', 61, '1', '2', '3', '4', '5', '6', '7', '8', '9', 0, 1, 2, 3, 4, 5,
                                6,   7,   8,   9,   10, 11,  12,  13,  14,  15,  1,   8,   7,   6,   5, 4, 3, 2, 1};
    CHECK(active.size() == 103 && !std::memcmp(active.data(), expected, 39));
    CHECK(identityVerify(active.data() + 39, std::span(active).first(39), host.pk));
    auto revoke = relay::leaseRecord(relay::Type::RevokeGrant, binding.device, id, false, ts, issuer.sk);
    CHECK(revoke[4] == 62 && revoke[30] == 0);
    CHECK(relay::readRevocation(revoke, binding, ts + 30, result) && result == id);
    CHECK(relay::readRevocation(revoke, binding, ts - 30, result));
    CHECK(!relay::readRevocation(revoke, binding, ts + 31, result));
    CHECK(!relay::readRevocation(revoke, binding, ts - 31, result));
    CHECK(!relay::readRevocation(std::span(revoke).first(102), binding, ts, result));
    CHECK(!relay::readRevocation(relay::leaseRecord(relay::Type::GrantStatus, binding.device, id, false, ts, issuer.sk),
                                 binding, ts, result));
    CHECK(!relay::readRevocation(relay::leaseRecord(relay::Type::RevokeGrant, binding.device, id, true, ts, issuer.sk),
                                 binding, ts, result));
    CHECK(!relay::readRevocation(relay::leaseRecord(relay::Type::RevokeGrant, binding.device, id, false, ts, host.sk),
                                 binding, ts, result));
    binding.device[1] ^= 1;
    CHECK(!relay::readRevocation(revoke, binding, ts, result));
    binding.device[1] ^= 1;
    revoke[14] ^= 1;
    CHECK(!relay::readRevocation(revoke, binding, ts, result));
}

static void testResourcePolicyWire() {
    static_assert(ResourcePolicy::Size == 293 && relay::kResourcePolicyAckSize == 87);
    static_assert(static_cast<uint8_t>(relay::Type::ResourcePolicyAck) == 60);
    static_assert(relay::kFileBatchReportSignedSize == 56 && relay::kFileBatchReportSize == 120);
    static_assert(static_cast<uint8_t>(relay::Type::FileBatchReport) == 63);
    IdentityKey issuer, host;
    CHECK(generateIdentityKeyPair(issuer.pk, issuer.sk));
    CHECK(generateIdentityKeyPair(host.pk, host.sk));
    GrantBinding binding;
    std::copy_n(issuer.pk, 32, binding.issuerKey.begin());
    std::memcpy(binding.device.data(), "123456789", 9);
    binding.host = grantHash(host.pk);
    std::array<uint8_t, 293> bytes;
    bytes.fill(0xff);
    std::memcpy(bytes.data(), "RFP1123456789", 13);
    std::memcpy(bytes.data() + 13, host.pk, 32);
    writeLe64(bytes.data() + 45, 91);
    writeLe64(bytes.data() + 53, 100);
    writeLe64(bytes.data() + 61, 145);
    bytes[69] = 0xfbu;
    writeLe64(bytes.data() + 113, (uint64_t{24} << 32) | 750);
    writeLe64(bytes.data() + 181, 123456);
    const auto sign = [&] { CHECK(identitySign(bytes.data() + 229, std::span(bytes).first(229), issuer.sk)); };
    sign();
    ResourcePolicy p;
    CHECK(!p.install(bytes, binding, 99));
    CHECK(!p.install(bytes, binding, 145));
    CHECK(!p.install(std::span(bytes).first(292), binding, 110));
    auto wrong = binding;
    wrong.host[5] ^= 1;
    CHECK(!p.install(bytes, wrong, 110));
    wrong = binding;
    wrong.device[1] ^= 1;
    CHECK(!p.install(bytes, wrong, 110));
    CHECK(p.install(bytes, binding, 110) && p.install(bytes, binding, 111));
    int applications = 0;
    auto apply = [&](const ResourcePolicy&) {
        ++applications;
        return true;
    };
    CHECK(p.applyAuthenticated(bytes, binding, 111, 0, apply) == true);
    auto forged = bytes;
    forged.back() ^= 1;
    CHECK(!p.applyAuthenticated(forged, binding, 111, 0, apply).has_value());
    CHECK(applications == 1);
    CHECK(p.applyAuthenticated(bytes, binding, 111, 0, [](const auto&) { return false; }) == false);
    CHECK(p.serial == 91 && p.paths[2].video == 750 && p.paths[2].fps == 24);
    auto ack = ResourcePolicy::acknowledgement(bytes, host.sk, true);
    CHECK(std::memcmp(ack.data(),
                      "TFR3\x3c"
                      "123456789",
                      14) == 0);
    CHECK(relay::readLe64(ack.data() + 14) == 91 && ack[22] == 0);
    CHECK(identityVerify(ack.data() + 23, std::span(ack).first(23), host.pk));
    ack[22] = 1;
    CHECK(!identityVerify(ack.data() + 23, std::span(ack).first(23), host.pk));
    ack = ResourcePolicy::acknowledgement(bytes, host.sk, false);
    CHECK(ack[22] == 1 && identityVerify(ack.data() + 23, std::span(ack).first(23), host.pk));
    CHECK(p.limits[ResourcePolicy::FileBytes] == 123456 && !p.has(ResourcePolicy::Keyboard));
    bytes[113] ^= 1;
    CHECK(!p.install(bytes, binding, 112));
    sign();
    CHECK(!p.install(bytes, binding, 112)); // same serial, different limits
    bytes[45] = 90;
    sign();
    CHECK(!p.install(bytes, binding, 112));
    CHECK(p.serial == 91 && p.paths[2].video == 750);
    bytes[45] = 92;
    sign();
    CHECK(p.install(bytes, binding, 112) && p.serial == 92);
}

static void testFileBatchReplyWire() {
    static_assert(relay::kFileBatchReplySignedSize == 57 && relay::kFileBatchReplySize == 121);
    static_assert(static_cast<uint8_t>(relay::Type::FileBatchReply) == 64);
    IdentityKey issuer, other;
    CHECK(generateIdentityKeyPair(issuer.pk, issuer.sk));
    CHECK(generateIdentityKeyPair(other.pk, other.sk));
    std::array<uint8_t, relay::kFileBatchReplySize> reply{};
    std::memcpy(reply.data(), "TFR3\x40", 5);
    std::memcpy(reply.data() + 5, "123456789", 9);
    for (int i = 0; i < 16; ++i)
        reply[14 + i] = static_cast<uint8_t>(0xa0 + i);
    reply[30] = 1;  // download
    reply[31] = static_cast<uint8_t>(relay::FileBatchDecision::Accepted);
    reply[32] = static_cast<uint8_t>(relay::FileBatchReason::None);
    writeLe64(reply.data() + 33, 400);
    writeLe64(reply.data() + 41, 1000);
    writeLe64(reply.data() + 49, 1001);
    CHECK(identitySign(reply.data() + 57, std::span(reply).first(57), issuer.sk));
    relay::FileBatchReplyView view;
    CHECK(relay::readFileBatchReply(reply.data(), reply.size(), view));
    CHECK(std::memcmp(view.device, "123456789", 9) == 0);
    CHECK(view.batchId[0] == 0xa0 && view.batchId[15] == 0xaf);
    CHECK(view.direction == 1 && view.decision == 0 && view.reason == 0);
    CHECK(view.declared == 400 && view.reportTimestamp == 1000 && view.issued == 1001);
    CHECK(identityVerify(reply.data() + 57, std::span(reply).first(57), issuer.pk));
    CHECK(!identityVerify(reply.data() + 57, std::span(reply).first(57), other.pk));
    auto forged = reply;
    forged[33] ^= 1;  // declared changed: signature no longer covers it
    CHECK(!identityVerify(forged.data() + 57, std::span(forged).first(57), issuer.pk));
    auto bad = reply;
    bad[31] = 2;  // unknown decision
    CHECK(!relay::readFileBatchReply(bad.data(), bad.size(), view));
    bad = reply;
    bad[32] = 9;
    CHECK(!relay::readFileBatchReply(bad.data(), bad.size(), view));
    bad = reply;
    bad[14] ^= 1;  // batch binding is part of the parser fields
    relay::FileBatchReplyView moved;
    CHECK(relay::readFileBatchReply(bad.data(), bad.size(), moved));
    CHECK(std::memcmp(moved.batchId, reply.data() + 14, 16) != 0);
    CHECK(!identityVerify(bad.data() + 57, std::span(bad).first(57), issuer.pk));
}

static void testManagedOpenProof() {
    IdentityKey issuer, controller;
    CHECK(generateIdentityKeyPair(issuer.pk, issuer.sk));
    CHECK(generateIdentityKeyPair(controller.pk, controller.sk));
    GrantBinding binding;
    std::copy_n(issuer.pk, kIdentityPublicKeySize, binding.issuerKey.begin());
    binding.organization[0] = 42;
    std::memcpy(binding.device.data(), "123456789", binding.device.size());
    SessionGrantBytes bytes{};
    ByteWriter w(bytes);
    const std::array<uint8_t, 16> id{};
    w.put(kGrantHeader, grantHash(binding.issuerKey), binding.deployment, binding.organization, binding.device,
          binding.host, id, kGrantView, uint64_t{10}, uint64_t{30}, id);
    w.putBytes(controller.pk);
    CHECK(w.size() == kGrantSignedSize);
    CHECK(identitySign(bytes.data() + kGrantSignedSize, std::span(bytes).first(kGrantSignedSize), issuer.sk));
    SessionGrant grant;
    CHECK(validateSessionGrant(bytes, binding, 15, grant));
    CHECK(!validateSessionGrant(bytes, binding, 9, grant));
    CHECK(!validateSessionGrant(bytes, binding, 30, grant));
    auto wrong = binding;
    wrong.organization[0] ^= 1;
    CHECK(!validateSessionGrant(bytes, wrong, 15, grant));
    wrong = binding;
    wrong.device[0] = '9';
    CHECK(!validateSessionGrant(bytes, wrong, 15, grant));

    HandshakePublicKey clientKey{};
    KeyReply reply;
    reply.version = kManagedProtocolVersion;
    const auto handshake = grantHandshakeHash(clientKey, reply);
    SessionOpenMsg open{kCapsDefined, kCapsDefined, 73};
    GrantProof proof{};
    CHECK(signGrantProof(proof, bytes, open, handshake, controller.sk));
    std::array<uint8_t, kManagedOpenSize> wire{};
    CHECK(buildManagedOpen(wire, open, bytes, proof) == wire.size());
    SessionOpenMsg decoded;
    GrantProof decodedProof{};
    SessionGrantBytes decodedGrant{};
    CHECK(parseManagedOpen(wire, decoded, decodedGrant, decodedProof));
    CHECK(!parseSessionOpen(wire, decoded));
    CHECK(verifyGrantProof(decodedProof, decodedGrant, decoded, handshake, controller.pk));
    decoded.nonce++;
    CHECK(!verifyGrantProof(decodedProof, decodedGrant, decoded, handshake, controller.pk));
    reply.ciphertext[0] ^= 1;
    CHECK(!verifyGrantProof(proof, bytes, open, grantHandshakeHash(clientKey, reply), controller.pk));
    CHECK(!verifyGrantProof(proof, bytes, open, handshake, issuer.pk));
    bytes.back() ^= 1;
    CHECK(!validateSessionGrant(bytes, binding, 15, grant));

    CryptoKey shared{};
    SessionKeys client, host, legacy;
    CHECK(deriveManagedSessionKeys(client, shared, false));
    CHECK(deriveManagedSessionKeys(host, shared, true));
    CHECK(deriveClientSessionKeys(legacy, shared, "legacy"));
    CHECK(client.rx == host.tx && client.tx == host.rx && client.rx != client.tx);
    CHECK(client.rx != legacy.rx && client.tx != legacy.tx);
}

static void testUtf8Path() {
    const std::string name = "\xE4\xB8\xAD\xE6\x96\x87.txt";
    const std::filesystem::path nativeName = pathFromUtf8(name);
    CHECK(!nativeName.empty());
#ifdef _WIN32
    CHECK(nativeName.wstring() == L"\u4E2D\u6587.txt");
#endif
    CHECK(pathToUtf8(nativeName) == name);

    std::error_code ec;
    const auto dir = std::filesystem::temp_directory_path() / "remoteflash-utf8-path-test";
    std::filesystem::remove_all(dir, ec);
    std::filesystem::create_directories(dir, ec);
    CHECK(!ec);
    const std::string utf8Full = pathToUtf8(dir) + "/" + name;
    {
        std::ofstream out(pathFromUtf8(utf8Full), std::ios::binary);
        out << "x";
    }
    bool saw = false;
    for (const auto& entry : std::filesystem::directory_iterator(dir)) {
        if (pathToUtf8(entry.path().filename()) == name)
            saw = true;
    }
    CHECK(saw);
    std::filesystem::remove_all(dir, ec);

#ifdef _WIN32
    CHECK(pathFromUtf8(std::string("\xFF\xFE", 2)).empty());
#endif
    CHECK(lastPathComponent("C:\\a\\b.txt") == "b.txt");
    CHECK(lastPathComponent("/x/y/") == "y");
    CHECK(lastPathComponent("plain") == "plain");
    CHECK(lastPathComponent("").empty());
}

static void testHostStatusSoftwareRegression() {
    // Fixed tag and additive reliable transport: an endpoint that does not
    // know a tag still receives the intact message at the reliable layer and
    // ignores it in its application dispatch; HostStatus parsing stays strict
    // about its own tag and body length.
    CHECK(static_cast<uint8_t>(ReliableApp::HostStatus) == 24);
    {
        ReliableTx tx;
        ReliableRx rx;
        const uint8_t futureTag[] = {101, 1, 2, 3};
        const auto id = tx.queue(futureTag);
        CHECK(id.has_value());
        std::optional<std::vector<uint8_t>> delivered;
        tx.poll(1, 0, [&](uint32_t mid, uint16_t index, uint16_t count, std::span<const uint8_t> payload) {
            delivered = rx.onChunk(mid, index, count, payload, 2);
            return true;
        });
        CHECK(delivered && *delivered == std::vector<uint8_t>(futureTag, futureTag + sizeof(futureTag)));
        uint8_t statusBuf[kHostStatusBodySize + 4]{};
        HostStatusMsg status{7, 2500, 1024, 2048, 90}, parsed;
        CHECK(buildHostStatus(statusBuf, status) == kHostStatusBodySize + 1);
        statusBuf[0] = static_cast<uint8_t>(ReliableApp::HostInfo);
        CHECK(!parseHostStatus({statusBuf, kHostStatusBodySize + 1}, parsed));
        statusBuf[0] = static_cast<uint8_t>(ReliableApp::HostStatus);
        CHECK(parseHostStatus({statusBuf, kHostStatusBodySize + 1}, parsed));
        CHECK(!parseHostStatus({statusBuf, kHostStatusBodySize + 2}, parsed));
    }

    // Eligibility: activated encrypted sessions get status even in watch mode
    // (unmanaged or managed with a view-only grant), while managed lease expiry
    // and missing view permission stop it. Another session's state is independent.
    {
        HostStatusGate gate;
        CHECK(!gate.allowed(100));
        gate = {true, false, true, true, false, false, 0, 0};
        CHECK(gate.allowed(100));
        gate.active = false;
        CHECK(!gate.allowed(100));
        gate.active = true;
        gate.encrypted = false;
        CHECK(!gate.allowed(100));
        gate.encrypted = true;
        gate.dropped = true;
        CHECK(!gate.allowed(100));
        gate = {true, false, true, true, true, false, 0, 0};
        CHECK(!gate.allowed(100));
        gate = {true, false, true, true, true, true, kGrantView, 500};
        CHECK(gate.allowed(499));
        CHECK(!gate.allowed(500));  // lease deadline is exclusive
        gate.grantPermissions = kGrantInput;
        CHECK(!gate.allowed(499));
        gate.grantPermissions = kGrantView | kGrantInput;
        CHECK(gate.allowed(499));
        const HostStatusGate secondSession{true, false, true, true, true, true, kGrantView, 900};
        CHECK(gate.allowed(499) && secondSession.allowed(499));
        CHECK(!gate.allowed(500) && secondSession.allowed(500));
    }

    // Shared sampler cadence: one new revision per second, not more often.
    {
        HostStatusPoller poller;
        const HostStatusMsg sample{7, 2500, 1024, 2048, 90};
        CHECK(!poller.due(0));
        CHECK(poller.poll(10'000'000, 1, sample));
        CHECK(!poller.poll(10'020'000, 2, sample));
        CHECK(poller.revision == 1);
        CHECK(!poller.poll(10'999'999, 2, sample));
        CHECK(poller.poll(11'000'000, 2, sample));
        CHECK(poller.revision == 2);
    }

    // Continuous download fills the shared eight-message window. Status keeps
    // retrying on every housekeeping pass, takes a free slot before bulk
    // refills, updates once per second, and recovers with the newest sample
    // after being blocked across multiple seconds. Two sessions stay independent.
    {
        struct SessionState {
            ReliableTx tx;
            HostStatusDelivery delivery;
            std::vector<uint32_t> bulk;
        };
        SessionState a, b;
        const uint8_t bulkPayload[] = {static_cast<uint8_t>(ReliableApp::FileData), 0};
        auto fillBulk = [&](SessionState& session) {
            while (session.tx.inFlight() < 8) {
                const auto id = session.tx.queue(bulkPayload);
                CHECK(id.has_value());
                if (!id)
                    break;
                session.bulk.push_back(*id);
            }
        };
        auto ackBulk = [&](SessionState& session) {
            CHECK(!session.bulk.empty());
            if (session.bulk.empty())
                return;
            session.tx.onAck(session.bulk.front(), 1);
            session.bulk.erase(session.bulk.begin());
        };
        HostStatusPoller poller;
        const HostStatusMsg sample{7, 2500, 1024, 2048, 90};
        CHECK(poller.poll(10'000'000, 1, sample));
        fillBulk(a);
        fillBulk(b);
        CHECK(!queueHostStatus(a.delivery, a.tx, poller.revision, poller.sample));  // full window
        CHECK(!queueHostStatus(b.delivery, b.tx, poller.revision, poller.sample));
        CHECK(a.delivery.revision == 0 && b.delivery.revision == 0);
        // Next pass before the next second: no new sample, but a freed slot is
        // used by the retained revision immediately.
        CHECK(!poller.poll(10'020'000, 2, sample));
        ackBulk(a);
        CHECK(a.tx.inFlight() == 7);
        CHECK(queueHostStatus(a.delivery, a.tx, poller.revision, poller.sample));
        CHECK(a.tx.inFlight() == 8);
        CHECK(a.delivery.revision == 1 && a.delivery.messageId);
        CHECK(!queueHostStatus(a.delivery, a.tx, poller.revision, poller.sample));  // same sample
        CHECK(!queueHostStatus(b.delivery, b.tx, poller.revision, poller.sample));  // b still full
        // Status ACK frees one slot; bulk refills it on the next pass.
        a.tx.onAck(*a.delivery.messageId, 1);
        fillBulk(a);
        CHECK(a.tx.inFlight() == 8);
        // B becomes free and takes its own status independently.
        ackBulk(b);
        CHECK(queueHostStatus(b.delivery, b.tx, poller.revision, poller.sample));
        CHECK(b.delivery.revision == 1);
        // A stays full across rev 2, 3 and 4. Retaining revision 1 means once a
        // slot frees it sends the newest cached revision, not a stale one.
        CHECK(poller.poll(11'000'000, 2, sample));
        CHECK(!queueHostStatus(a.delivery, a.tx, poller.revision, poller.sample));
        CHECK(a.delivery.revision == 1);
        CHECK(poller.poll(12'000'000, 3, sample));
        CHECK(!queueHostStatus(a.delivery, a.tx, poller.revision, poller.sample));
        CHECK(a.delivery.revision == 1);
        CHECK(poller.poll(13'000'000, 4, sample));
        CHECK(!queueHostStatus(a.delivery, a.tx, poller.revision, poller.sample));
        CHECK(a.delivery.revision == 1);
        ackBulk(a);
        CHECK(queueHostStatus(a.delivery, a.tx, poller.revision, poller.sample));
        CHECK(a.tx.inFlight() == 8);
        CHECK(a.delivery.revision == 4);
        // B still has rev 1 unacknowledged. Even with its whole window free it
        // cannot queue a second status; after the ACK it takes rev 4 at once.
        for (const uint32_t id : b.bulk)
            b.tx.onAck(id, 1);
        b.bulk.clear();
        CHECK(b.tx.pending(*b.delivery.messageId));
        CHECK(!queueHostStatus(b.delivery, b.tx, poller.revision, poller.sample));
        CHECK(b.delivery.revision == 1);
        b.tx.onAck(*b.delivery.messageId, 1);
        CHECK(queueHostStatus(b.delivery, b.tx, poller.revision, poller.sample));
        CHECK(b.delivery.revision == 4);
        // Path switch / reconnect reset: a fresh epoch accepts revision 1 again.
        a.tx.reset();
        a.delivery = {};
        CHECK(queueHostStatus(a.delivery, a.tx, 1, sample));
    }

    // Client-side cache: local clock expiry and reset on reconnect/path change.
    {
        std::optional<HostStatusMsg> status;
        uint64_t receivedUs = 0;
        const HostStatusMsg sample{7, 2500, 1024, 2048, 3600};
        CHECK(!freshHostStatus(status, receivedUs, 100));
        storeHostStatus(status, receivedUs, sample, 100);
        CHECK(status && receivedUs == 100);
        const auto current = freshHostStatus(status, receivedUs, 5'000'099);
        CHECK(current && current->cpuBasisPoints == 2500 && current->memoryUsedBytes == 1024);
        CHECK(!freshHostStatus(status, receivedUs, 5'000'100));  // exactly five seconds old
        CHECK(!freshHostStatus(status, receivedUs, 99));         // clock moved backwards
        clearHostStatus(status, receivedUs);
        CHECK(!status && receivedUs == 0);
        CHECK(!freshHostStatus(status, receivedUs, 5'000'100));
        const HostStatusMsg next{3, 1200, 5, 10, 2};
        storeHostStatus(status, receivedUs, next, 1000);
        const auto refreshed = freshHostStatus(status, receivedUs, 1000);
        CHECK(refreshed && refreshed->cpuBasisPoints == 1200 && refreshed->memoryUsedBytes == 5);
    }
}

static void testClientCapsAndVerifyOrdering() {
    using namespace remoteflash;
    const uint32_t android = clientPlatformCaps(true, false);
    const uint32_t windows = clientPlatformCaps(false, true);
    const uint32_t linux = clientPlatformCaps(false, false);
    CHECK((android & kCapClipPng) != 0);
    CHECK((android & kCapClipHtml) != 0);
    CHECK((android & ((1u << 12) | (1u << 15))) == 0);
    CHECK((android & kCapClipFiles) == 0);
    CHECK((windows & kCapClipPng) != 0 && (windows & kCapClipFiles) != 0 && (windows & kCapClipHtml) != 0);
    CHECK((linux & kCapClipPng) != 0 && (linux & kCapClipFiles) == 0 && (linux & kCapClipHtml) == 0);
    CHECK(allowWithinCaps(android, kCapsDefined));
    CHECK(allowWithinCaps(windows, kCapsDefined));
    CHECK(allowWithinCaps(linux, kCapsDefined));

    // FileVerifyResult can arrive before the last chunk progress: remember
    // success independently and finish only when progress is also complete.
    UploadVerifyState verifiedEarly;
    verifiedEarly.hashSent = true;
    CHECK(verifiedEarly.onProgress(false) == UploadVerifyState::Action::Pending);
    CHECK(verifiedEarly.onResult(0) == UploadVerifyState::Action::Pending);
    CHECK(verifiedEarly.verifiedOk);
    CHECK(verifiedEarly.onProgress(true) == UploadVerifyState::Action::Finish);
    CHECK(!verifiedEarly.awaiting);

    // Normal order: chunks complete first, then the verification result.
    UploadVerifyState progressFirst;
    progressFirst.hashSent = true;
    CHECK(progressFirst.onProgress(true) == UploadVerifyState::Action::Pending);
    CHECK(progressFirst.awaiting);
    CHECK(progressFirst.onResult(0) == UploadVerifyState::Action::Finish);
    CHECK(!progressFirst.awaiting);
    // Mismatch fails regardless of order.
    UploadVerifyState mismatch;
    mismatch.hashSent = true;
    CHECK(mismatch.onProgress(true) == UploadVerifyState::Action::Pending);
    CHECK(mismatch.onResult(1) == UploadVerifyState::Action::Fail);
    // Clipboard staging uploads without a hash finish on progress without
    // waiting for a verification result.
    UploadVerifyState plain;
    CHECK(plain.onProgress(true) == UploadVerifyState::Action::Finish);
    // Reconnect resets the awaited result but keeps the hash flag.
    verifiedEarly.resetResult();
    CHECK(verifiedEarly.hashSent && !verifiedEarly.verifiedOk && !verifiedEarly.finished);

    // Host retry queue is bounded and coalesces repeated file results.
    VerifyResultQueue queue;
    for (uint32_t i = 0; i < 40; ++i)
        queue.push(i, 0);
    CHECK(queue.size() == VerifyResultQueue::kMax);
    CHECK(queue.front().fileId == 8);
    queue.push(8, 1);
    CHECK(queue.size() == VerifyResultQueue::kMax && queue.front().fileId == 8);
    CHECK(queue.front().status == 1);
    queue.pop_front();
    CHECK(queue.front().fileId == 9);
}

int main() {
    testClientCapsAndVerifyOrdering();
    testHeaderRoundTrip();
    testPacketizeSizes();
    testInOrder();
    testReorderedAndDuplicateFragments();
    testWaitsForKeyFrame();
    testLossThenRecovery();
    testDeadlineLossAndNacks();
    testLostVideoRepairGetsAnotherRoundTrip();
    testHighFpsVideoKeepsFramesDuringRepair();
    testRepairDeadlineAndConfirmedLoss();
    testSlowKeyFrameSurvivesSpeculativeDeadline();
    testExpireUsesPacerAwareStallBudget();
    testParityOnlyNackAndDeadline();
    testParityRecoveryProgressAndDuplicate();
    testInterleavedFrames();
    testNacksDoNotRaceSerialization();
    testRejectsMalformed();
    testMailbox();
    testReplayWindow();
    testCryptoRoundTrip();
    testSecureChannel();
    testFeedbackRoundTrip();
    testLargeFrameSerializeWindow();
    testHeartbeatAndSwitchMessages();
    testPathQuality();
    testFecRecovery();
    testFecGroupsAndReordering();
    testPacedFrameWithParityDoesNotExpireEarly();
    testLateRetransmitDoesNotResurrectLostFrame();
    testNackBitmapBoundaries();
    testCursorRoundTrip();
    testAdaptiveController();
    testHostEncodeOverloadController();
    testUdpLoopback();
    testUvSocket();
    testReliableSimpleRoundTrip();
    testReliableLossReorderDuplicate();
    testMediaInfoReliableOrder();
    testReliableCaps();
    testReliableTcpBackpressureRetry();
    testReliableRxBounds();
    testReliableRxIncomingCap();
    testNackParsing();
    testIdentitySignVerify();
    testNatProbeClassification();
    testForwarderHelloExtension();
    testKeyReplySignatureRoundTrip();
    testHelloRoundTrip();
    testCodecCaps444();
    testNewCodecProtocolCompat();
    testKnownHosts();
    testAuthLimiter();
    testRecordFraming();
    testTcpProxy(false);
    testTcpProxy(true);
    testTcpProxy(false, "localhost");
    testTfr3Wire();
    testSessionGrantWire();
    testGrantRevocation();
    testResourcePolicyWire();
    testFileBatchReplyWire();
    testManagedOpenProof();
    testV3AppMessages();
    testReconnectAndSecureAttentionWire();
    testHostStatusSoftwareRegression();
    testFileBrowserProtocol();
    testUtf8Path();
    testV3PointerAndProbe();
    testV3AuthzLedger();
    testV3HostSlot();
    testV3InputPipeline();
    testHidKeyboardMap();
    testClipVersionDecision();
    testV3ClipClock();
    testMultiClientMediaAggregation();
    testRewritePacketSeq();
    if (g_failures == 0)
        std::printf("all core tests passed\n");
    return g_failures == 0 ? 0 : 1;
}
