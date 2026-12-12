// Headless loopback probe for the shared session layer. It connects to a
// running host (IP mode or device-id mode through a master), waits for
// activation, consumes video frames and then reports a network change. Not
// part of ctest: it needs a host process and a desktop.
#include <atomic>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <thread>

#include "stream_client.h"

using namespace remoteflash;

namespace {

double nowMs() {
    using namespace std::chrono;
    return duration<double, std::milli>(steady_clock::now().time_since_epoch()).count();
}

const char* pathName(int kind) {
    switch (kind) {
    case 0: return "relay-udp";
    case 1: return "direct-udp";
    case 2: return "tcp";
    default: return "none";
    }
}

const char* stageName(int stage) {
    switch (stage) {
    case kConnectIdle: return "idle";
    case kConnectResolving: return "resolving";
    case kConnectRendezvous: return "rendezvous";
    case kConnectProbing: return "probing";
    case kConnectHandshaking: return "handshaking";
    case kConnectActivating: return "activating";
    case kConnectActive: return "active";
    case kConnectFailed: return "failed";
    default: return "unknown";
    }
}

}  // namespace

int main(int argc, char** argv) {
    const char* host = argc > 1 ? argv[1] : "127.0.0.1";
    const int port = argc > 2 ? std::atoi(argv[2]) : 47800;
    const char* password = argc > 3 ? argv[3] : "123456";
    const char* relay = argc > 4 ? argv[4] : "";
    const char* id = argc > 5 ? argv[5] : "";
    const bool forceRelay = argc > 6 && std::atoi(argv[6]) != 0;

    StreamClient client;
    if (!client.start(host, static_cast<uint16_t>(port), password, relay, id, forceRelay)) {
        std::printf("PROBE FAIL start\n");
        return 1;
    }
    // Test hook for the client-driven media requirement: "bitrate,fps,codec,chroma"
    // with 0 caps and -1 for "host picks"; chroma 0/1/2 = 4:2:0/4:4:4/gray.
    if (const char* cfg = std::getenv("PROBE_MEDIA")) {
        int bitrate = 0, fps = 0, codec = -1, chroma = -1;
        std::sscanf(cfg, "%d,%d,%d,%d", &bitrate, &fps, &codec, &chroma);
        client.setSessionConfig(bitrate > 0 ? static_cast<uint32_t>(bitrate) : 0, fps > 0 ? fps : 0,
                                codec < 0 ? kMediaCodecAuto : static_cast<uint8_t>(codec),
                                chroma < 0 ? kMediaChromaAuto : static_cast<uint8_t>(chroma + 1));
        std::printf("PROBE media requirement %d Mbps, %d fps, codec %d, chroma %d\n", bitrate, fps, codec, chroma);
    }

    std::atomic<bool> running{true};
    std::atomic<uint64_t> consumed{0};
    std::thread consumer([&] {
        CompleteFrame frame;
        while (running.load()) {
            if (client.popCompressedFrame(frame, 100))
                consumed.fetch_add(1);
        }
    });

    const double started = nowMs();
    // Test hook: hold the first-contact prompt open longer than the host's
    // 15 s unauthenticated-path TTL to exercise the re-handshake path.
    const long delayAcceptMs = [] {
        const char* v = std::getenv("PROBE_DELAY_ACCEPT_MS");
        return v ? std::atol(v) : 0L;
    }();
    bool activated = false;
    bool acceptedHostKey = false;
    int lastStage = -1;
    while (nowMs() - started < 15000 + delayAcceptMs) {
        // Direct mode asks for the fingerprint on first contact. This probe is
        // headless, so it trusts (and pins) whatever the host presents.
        if (!acceptedHostKey && client.hostKeyPrompt()) {
            if (delayAcceptMs > 0 && nowMs() - started < delayAcceptMs) {
                std::this_thread::sleep_for(std::chrono::milliseconds(100));
                continue;
            }
            std::printf("PROBE host-key-accept\n");
            client.respondHostKey(true);
            acceptedHostKey = true;
        }
        if (client.stats.activated.load()) {
            activated = true;
            break;
        }
        const int stage = client.stats.connectStage.load();
        if (stage != lastStage) {
            std::printf("stage=%s at %.0f ms\n", stageName(stage), nowMs() - started);
            lastStage = stage;
        }
        std::this_thread::sleep_for(std::chrono::milliseconds(50));
    }
    std::printf("activation=%d ms=%.0f path=%s quality=%d rttMs=%.2f loss=%u jitterMs=%.2f stage=%s\n",
                activated ? 1 : 0, nowMs() - started, pathName(client.stats.pathKind.load()),
                client.stats.qualityScore.load(), client.stats.rttUs.load() / 1000.0,
                client.stats.pathLossPermille.load(), client.stats.jitterUs.load() / 1000.0,
                stageName(client.stats.connectStage.load()));

    // Watch path transitions for six seconds: in relay mode the punched
    // direct candidate should win once it has a stable lead.
    const long watchMs = [] {
        const char* v = std::getenv("PROBE_WATCH_MS");
        return v ? std::atol(v) : 6000L;
    }();
    int lastKind = client.stats.pathKind.load();
    const uint64_t startFrames = consumed.load();
    const double watchStart = nowMs();
    while (nowMs() - watchStart < watchMs) {
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
        const int kind = client.stats.pathKind.load();
        if (kind != lastKind) {
            std::printf("path-change at %.0f ms: %s -> %s (quality %d, loss %u)\n", nowMs() - started,
                        pathName(lastKind), pathName(kind), client.stats.qualityScore.load(),
                        client.stats.pathLossPermille.load());
            lastKind = kind;
        }
    }
    const uint64_t frames = consumed.load();
    std::printf("watchFrames=%llu watchElapsedMs=%.3f\n", static_cast<unsigned long long>(frames - startFrames),
                nowMs() - watchStart);
    std::printf(
        "steady path=%s frames=%llu lossEvents=%llu lostPackets=%llu nacks=%llu backlogDrops=%llu rttMs=%.2f "
        "quality=%d\n",
        pathName(lastKind), static_cast<unsigned long long>(frames),
        static_cast<unsigned long long>(client.stats.lossEvents.load()),
        static_cast<unsigned long long>(client.stats.packetsLost.load()),
        static_cast<unsigned long long>(client.stats.nacksSent.load()),
        static_cast<unsigned long long>(client.stats.backlogDrops.load()), client.stats.rttUs.load() / 1000.0,
        client.stats.qualityScore.load());

    if (!std::getenv("PROBE_NO_CHANGE"))
        client.notifyNetworkChanged();
    const double changeStart = nowMs();
    int afterKind = lastKind;
    while (nowMs() - changeStart < 4000) {
        std::this_thread::sleep_for(std::chrono::milliseconds(100));
        const int kind = client.stats.pathKind.load();
        if (kind != afterKind) {
            std::printf("after-change path %s -> %s at %.0f ms\n", pathName(afterKind), pathName(kind),
                        nowMs() - changeStart);
            afterKind = kind;
        }
    }
    const bool stillActive = client.stats.activated.load();
    std::printf("after-change activated=%d path=%s quality=%d frames=%llu\n", stillActive ? 1 : 0, pathName(afterKind),
                client.stats.qualityScore.load(), static_cast<unsigned long long>(client.stats.framesDecoded.load()));

    running = false;
    std::printf("stopping consumer\n");
    consumer.join();
    std::printf("stopping client\n");
    client.stop();
    std::printf("stopped\n");
    const bool ok = activated && stillActive && frames > 0;
    std::printf("PROBE %s\n", ok ? "PASS" : "FAIL");
    return ok ? 0 : 1;
}
