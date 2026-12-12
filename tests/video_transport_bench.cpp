// Build the remoteflash_video_bench target in release mode. No capture, codec,
// pacing or I/O. Times include the actual packetizer and reassembler.
#include <algorithm>
#include <array>
#include <chrono>
#include <cstdio>
#include <cstdlib>

#include "host_network_impl.h"
#include "remoteflash/reassembler.h"

namespace {

template <class Fn>
void measure(const char* name, int frames, Fn run) {
    using Clock = std::chrono::steady_clock;
    std::array<double, 7> samples;
    run();
    for (auto& sample : samples) {
        const auto start = Clock::now();
        run();
        sample = std::chrono::duration<double, std::micro>(Clock::now() - start).count() / frames;
    }
    std::sort(samples.begin(), samples.end());
    std::printf("%-32s %9.2f us/frame (median)\n", name, samples[samples.size() / 2]);
}

void video(size_t fragments, uint16_t group) {
    const int frames = static_cast<int>(16384 / fragments);
    std::vector<uint8_t> data(fragments * kMaxVideoPayload - 13);
    for (size_t i = 0; i < data.size(); ++i)
        data[i] = static_cast<uint8_t>(i * 17 + i / 137);
    std::printf("\n%zu bytes, %zu fragments, FEC group %u\n", data.size(), fragments, group);
    std::atomic<uint64_t> seq{0};
    const FrameInfo info{1, FrameType::Key, Codec::H264, 1000};
    std::vector<std::vector<uint8_t>> packets;
    packetizeFrame(info, data, 1, seq, [&](auto d) { packets.emplace_back(d.begin(), d.end()); }, group);
    size_t checksum = 0;
    measure("host packetize", frames, [&] {
        for (int i = 0; i < frames; ++i)
            packetizeFrame(info, data, 1, seq, [&](auto d) { checksum += d.back(); }, group);
    });
    std::printf("checksum %zu\n", checksum);
    measure(group ? "client recover 10% data loss" : "client assemble no loss", frames, [&] {
        Reassembler rx;
        std::vector<CompleteFrame> out;
        for (int i = 0; i < frames; ++i) {
            out.clear();
            for (size_t j = 0; j < packets.size(); ++j) {
                if (group && j < fragments && j % 10 == 0)
                    continue;
                ByteReader r(packets[j]);
                readPacketHeader(r);
                auto h = readVideoHeader(r);
                h.frameId = static_cast<uint32_t>(i);
                rx.push(h, r.rest(), 1000 + j, out);
            }
            if (out.size() != 1 || out.front().data != data)
                std::abort();
        }
    });
}

// Inspect an in-progress key frame at the session's 2 ms housekeeping
// cadence, with one new fragment per millisecond and no loss.
void pacedKeyFrame() {
    constexpr uint16_t fragments = 1024;
    constexpr int frames = 32;
    const std::array<uint8_t, kMaxVideoPayload> payload{};
    VideoHeader h{0, 0, fragments, FrameType::Key, Codec::H264, 0, 0, fragments * kMaxVideoPayload};
    measure("client paced frame + NACK checks", frames, [&] {
        Reassembler rx;
        std::vector<NackRequest> requests;
        std::vector<CompleteFrame> out;
        for (h.frameId = 1; h.frameId <= frames; ++h.frameId) {
            out.clear();
            for (h.fragIndex = 0; h.fragIndex < fragments; ++h.fragIndex) {
                const uint64_t now = (h.frameId * fragments + h.fragIndex) * 1000ull;
                rx.push(h, payload, now, out);
                if (h.fragIndex % 2)
                    rx.collectNacks(now, 0, requests);
            }
            if (!requests.empty() || out.size() != 1)
                std::abort();
        }
    });
}

// 5 seconds at 120 fps compressed into a CPU-only run. Four successive
// requests per frame. Includes caching, cooldown checks and encryption.
void retransmissions() {
    constexpr int frames = 600;
    UvSocket socket;
    std::vector<uint8_t> data(32 * kMaxVideoPayload);
    std::atomic<uint64_t> seq{1};
    measure("host cache + 4 single-hole NACKs", frames, [&] {
        SendStore store;
        decltype(HostSession::nackedAtUs) history;
        for (uint32_t id = 1; id <= frames; ++id) {
            store.push({id}, data);
            for (size_t i = 0; i < 4; ++i) {
                std::array<uint8_t, 4> bitmap{};
                bitmap[i] = 1;
                if (store.retransmit(id, 32, bitmap, {}, socket, 1, seq, {}, history) != 1)
                    std::abort();
            }
        }
    });
}

}  // namespace

int main() {
    video(32, 0);
    video(32, 4);
    video(1024, 4);
    pacedKeyFrame();
    retransmissions();
}
