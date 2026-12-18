#include <algorithm>
#include <atomic>
#include <charconv>
#include <chrono>
#include <condition_variable>
#include <cstdio>
#include <cstdlib>
#include <cstring>
#include <cwchar>
#include <deque>
#include <fstream>
#include <memory>
#include <mutex>
#include <optional>
#include <string>
#include <string_view>
#include <thread>
#include <unordered_map>
#include <utility>
#include <vector>

#include "clipboard_sync.h"
#include "desktop.h"
#include "device_id.h"
#include "host_network.h"
#include "remoteflash/os.h"
#ifdef RF_OS_WINDOWS
#include "virtual_display.h"
#endif
#include "input_backend.h"
#include "input_inject.h"
#include "passwords.h"
#include "media/media.h"
#include "media/media_backend.h"
#include "media_negotiation.h"
#include "monitor_list.h"
#include "platform.h"
#ifdef RF_OS_WINDOWS
#include "utf8_conv.h"
#endif
#include "remoteflash/known_hosts.h"
#include "state_dir.h"

#include <iostream>
#include "shared_state.h"
#include "service_protocol.h"
#include "video_send_queue.h"
#include "remoteflash/log.h"
#include "remoteflash/adaptive.h"
#include "remoteflash/clock.h"
#include "remoteflash/encoder_overload.h"
#include "remoteflash/crypto.h"
#include "remoteflash/packetizer.h"
#include "remoteflash/protocol.h"
#include "remoteflash/relay_protocol.h"
#include "remoteflash/relay_auth.h"
#include "remoteflash/uv_socket.h"

using namespace remoteflash;
using namespace remoteflash::media;

HostSharedState g_shared;

namespace {

using remoteflash::host_platform::sleepMs;

struct Options : service::HostConfig {
    Codec selectedCodec = Codec::Hevc;
    ChromaMode selectedChroma = ChromaMode::Yuv420;
    std::string password;
    std::string permanentPassword;
    std::string tempPasswordOverride;
    std::string accountCert;
    std::string id;
    std::string stateDir;
    bool initIdentity = false;
    // Developer console mode launches a non-SYSTEM host inside an already
    // restricted state directory; the host must not harden it again or the
    // invoking user loses write access to identity.key.
    bool noHardenState = false;
    // Launched by the installed service: keyless Ctrl+Alt+Del requests are
    // relayed to the service process, which alone can call SendSAS.
    bool serviceSas = false;
};

bool parseArgs(int argc, char** argv, Options& o) {
    const auto validate = [&](std::string_view key, std::string_view value) {
        if (value == "auto")
            return true;
        if (key == "--chroma")
            return parseChromaMode(value, o.selectedChroma);
        if (key == "--codec") {
            if (!service::validCodec(value))
                return false;
            if (value == "h264")
                o.selectedCodec = Codec::H264;
            else if (value == "hevc")
                o.selectedCodec = Codec::Hevc;
            else if (value == "av1")
                o.selectedCodec = Codec::Av1;
            else
                o.selectedCodec = Codec::Vp9;
        }
        return true;
    };
    for (int i = 1; i < argc; ++i) {
        if (service::readHostArg(o, argc, argv, i, validate))
            continue;
        const std::string_view a = argv[i];
        const char* v = i + 1 < argc ? argv[i + 1] : nullptr;
        if (a == "--password" && v)
            o.password = argv[++i];
        else if (a == "--permanent-password" && v)
            o.permanentPassword = argv[++i];
        else if (a == service::kTempPasswordArg && v)
            o.tempPasswordOverride = argv[++i];
        else if (a == "--account-cert" && v)
            o.accountCert = argv[++i];
        else if (a == "--id" && v)
            o.id = argv[++i];
        else if (a == service::kStateDirArg && v)
            o.stateDir = argv[++i];
        else if (a == "--init-identity")
            o.initIdentity = true;
        else if (a == "--no-harden-state")
            o.noHardenState = true;
        else if (a == "--service-sas")
            o.serviceSas = true;
        else
            return false;
    }
    if (o.initIdentity)
        return true;
    o.port = static_cast<uint16_t>(o.port);
    // The portable control center passes the deployment access key through the
    // environment so it never appears in a process command line (WMI, Task
    // Manager). An explicit --relay-key still wins; the service and the tests
    // keep using it.
    if (o.relayKey.empty()) {
        if (const char* env = std::getenv("REMOTEFLASH_HOST_RELAY_KEY"))
            o.relayKey = env;
    }
    if (!o.password.empty()) {
        if (o.password.size() != 6)
            return false;
        for (char c : o.password)
            if (!(c >= '0' && c <= '9') && !(c >= 'a' && c <= 'z'))
                return false;
    }
    if (!o.id.empty()) {
        if (o.id.size() != remoteflash::relay::kIdSize || !remoteflash::relay::validId(o.id.c_str()))
            return false;
    }
    if (!o.tempPasswordOverride.empty() && o.tempPasswordOverride != "after-use" && o.tempPasswordOverride != "daily")
        return false;
    if (o.forceRelay && o.relay.empty())
        return false;
    if ((!o.relayKey.empty() || !o.accountCert.empty()) && o.relay.empty())
        return false;
    if ((o.serverMode == "direct-ip" || o.serverMode == "forward") && !o.accountCert.empty())
        return false;
    return service::validHostRates(o.fps, o.bitrateMbps) && o.port != 0 && service::validServerMode(o);
}

// No --bitrate given: the host advertises no fixed ceiling to the client, but
// the adaptive controller still needs a finite bound so a LAN path cannot ramp
// without limit.
constexpr uint64_t kAutoBitrateCeiling = 100'000'000;

// Waits until `deadlineUs` without a spin loop. Waits under a millisecond are
// not worth sleeping for: the send pacer keeps a deadline accumulator, so
// skipping one still preserves the average rate and at most releases a
// millisecond worth of datagrams back to back. Longer waits use a high
// resolution waitable timer, falling back to Sleep() (the process already
// raised the timer resolution for the capture path).
void waitUntilUs(uint64_t deadlineUs) {
    const uint64_t now = nowUs();
    if (deadlineUs <= now || deadlineUs - now < 1000)
        return;
    const uint64_t waitUs = deadlineUs - now;
#ifdef RF_OS_WINDOWS
    static const HANDLE timer =
        CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
    if (timer) {
        LARGE_INTEGER due;
        due.QuadPart = -static_cast<LONGLONG>(waitUs) * 10;  // relative, 100 ns units
        if (SetWaitableTimer(timer, &due, 0, nullptr, nullptr, FALSE)) {
            WaitForSingleObject(timer, INFINITE);
            return;
        }
    }
    Sleep(static_cast<DWORD>((waitUs + 999) / 1000));
#else
    std::this_thread::sleep_for(std::chrono::microseconds(waitUs));
#endif
}

struct HostPipeline {
    struct SessionAdapt {
        AdaptiveController adaptive;
        uint64_t seenFeedbackSeq = 0;
        uint64_t hostBytesSinceFeedback = 0;
        uint64_t hostBytesStartUs = 0;
        uint16_t fecGroupSize = 0;
        unsigned fecWeakerWindows = 0;
        // Bounded host_feedback logging state (classification transitions are
        // immediate; repeated action-only windows are rate-limited).
        bool feedbackLogged = false;
        bool loggedCongested = false;
        bool loggedSevere = false;
        bool loggedQueueing = false;
        bool loggedSevereQueueing = false;
        bool loggedRepeatedFrameLoss = false;
        uint64_t loggedBitrate = 0;
        int loggedFps = 0;
        uint64_t lastFeedbackLogUs = 0;
        unsigned pendingAdaptActions = 0;
        explicit SessionAdapt(const AdaptiveConfig& cfg) : adaptive(cfg) {
            loggedBitrate = adaptive.bitrate();
            loggedFps = adaptive.fps();
        }
    };

    const Options& opt;
    UvSocket& sock;
    ClientState& state;
    SendStore& store;
    const uint16_t session;
    std::unique_ptr<FrameSource> capture;
    std::unique_ptr<PixelConverter> converter;
    std::unique_ptr<VideoEncoder> encoder;
    FramePtr lastFrame;
    bool pipelineReady = false;
    remoteflash::host::KeyFrameRequest keyRequest;
    // Set when a 4:4:4 pipeline failed to open at runtime, so the requirement
    // resolver stops asking for it instead of rebuilding forever.
    bool chroma444Unavailable = false;
    // kCodecCap* bits of AV1/VP9 encoders that failed to open at runtime; the
    // resolver then falls back to another legal codec (typically HEVC/H.264).
    uint8_t codecUnavailableMask = 0;
    // Key frame production cooldown. A stalled client re-asks constantly; each
    // key frame is tens of times larger than a delta frame, so answering every
    // request floods the exact link whose congestion caused the stall - a
    // self-sustaining collapse. Requests inside the cooldown stay pending and
    // are served once it expires instead of requesting a key they dropped.
    uint64_t lastEncoderReinitUs = 0;
    bool hadClient = false;
    uint32_t nextFrameId = 0;
    // Written by the sender thread, read by the capture loop for the lost-tail
    // heal heuristic. lastSentFrame stores the frame id + 1 so 0 can mean
    // "nothing sent yet".
    std::atomic<uint32_t> lastSentFrame{0};
    std::atomic<uint64_t> lastSendUsAtomic{0};
    uint64_t lastHealUs = 0, nextCaptureUs = 0;
    EncoderCaps encoderCaps;
#ifdef RF_OS_WINDOWS
    HostVirtualDisplay virtualDisplay;
    int originalIndex = opt.monitor;
    std::wstring originalMonitor = capture->format().monitorId;
    unsigned automaticRestores = 0;
    bool relinquishSettings = false;
#endif
    int currentMonitorIndex = opt.monitor;
    uint64_t captureGeneration = 0;
    uint64_t policyGeneration = 0;
    ResourcePolicy restrictions;
    ResourcePolicy::Path ceiling;
    const int hostMaxFps;
    const uint64_t maxBitrate;
    AdaptiveConfig adaptiveCfg;
    std::unordered_map<uint64_t, SessionAdapt> sessionAdapt;
    ClientMediaNeed aggregatedMedia;
    bool loggedCodecConflict = false;
    uint8_t loggedConflictCodecCaps = 0;
    uint64_t targetBitrate;
    int targetFps;
    uint16_t fecGroupSize = 0;  // 0 = no parity; data fragments per parity group
    uint64_t frameIntervalUs;
    EncoderConfig encoderCfg;
    DetailRefresh detailRefresh;
    std::vector<RegionOfInterest> lastRoi;
    uint64_t detailRefreshTs = 0;
    bool roiEnabled = false;
    bool damageTracked = false;
    uint64_t encoderBitrate = 0;
    int encoderFps = 0;

    // Cumulative capture-loop stage counters. Snapshots feed the overload
    // guard and the per-second diagnostic log; the sender thread's paced
    // capture->sent time is intentionally not part of these stage metrics.
    struct MediaWorkTotals {
        uint64_t acquireUs = 0, acquireCount = 0;
        uint64_t convertUs = 0, convertCount = 0;
        uint64_t submitUs = 0, submitCount = 0;
        uint64_t encodeLatencyUs = 0, encodeCount = 0;
        uint64_t pollUs = 0, pollCount = 0;
        uint64_t poolMisses = 0;
        uint64_t senderBackpressureUs = 0;
        uint64_t encoderSaturationUs = 0;

        static MediaWorkTotals between(const MediaWorkTotals& now, const MediaWorkTotals& before) {
            MediaWorkTotals d;
            d.acquireUs = now.acquireUs - before.acquireUs;
            d.acquireCount = now.acquireCount - before.acquireCount;
            d.convertUs = now.convertUs - before.convertUs;
            d.convertCount = now.convertCount - before.convertCount;
            d.submitUs = now.submitUs - before.submitUs;
            d.submitCount = now.submitCount - before.submitCount;
            d.encodeLatencyUs = now.encodeLatencyUs - before.encodeLatencyUs;
            d.encodeCount = now.encodeCount - before.encodeCount;
            d.pollUs = now.pollUs - before.pollUs;
            d.pollCount = now.pollCount - before.pollCount;
            d.poolMisses = now.poolMisses - before.poolMisses;
            d.senderBackpressureUs = now.senderBackpressureUs - before.senderBackpressureUs;
            d.encoderSaturationUs = now.encoderSaturationUs - before.encoderSaturationUs;
            return d;
        }
    };
    MediaWorkTotals mediaTotals;
    MediaWorkTotals lastLoadTotals;
    MediaWorkTotals lastLogTotals;
    uint64_t lastLoadSampleUs = nowUs();
    static constexpr uint64_t kOverloadWindowUs = 500'000;
    static constexpr uint64_t kFeedbackActionLogIntervalUs = 2'000'000;
    int baseTargetFps;
    HostEncodeOverloadController encodeOverload;

    uint64_t statFrames = 0, statBytes = 0, statStartUs = nowUs();
    // Cross-thread counters: the sender thread adds, the capture loop reads
    // and resets once a second.
    std::atomic<uint64_t> statDrops{0};
    // Sender-side capture->sent time includes queueing and pacing and is only
    // a transport diagnostic; host overload uses mediaTotals above.
    std::atomic<uint64_t> statCaptureToSentUs{0};
    std::atomic<uint64_t> statSendFailures{0};

    // Encoded frames handed to the sender thread, which paces the fragments
    // onto the wire. Pacing used to run inline in drainEncoder: serializing
    // one frame takes bits/(1.25 x bitrate), longer than the frame interval
    // at high frame rates, so the capture loop spent most of its time asleep
    // in the pacer instead of capturing - capping throughput far below what
    // the encoder and the link can do.
    struct PendingFrame {
        uint64_t policyGeneration = 0;
        uint64_t generation = 0;
        FrameInfo info;
        SharedEncodedFrame data;
        std::vector<VideoTarget> targets;
        uint16_t fecGroupSize = 0;
        uint64_t paceRate = 0;
        uint64_t enqueuedUs = 0;
    };
    std::mutex sendM;
    std::condition_variable sendCv;
    remoteflash::host::VideoSendQueue<PendingFrame> sendQueue;
    std::atomic<bool> sendStop{false};
    std::thread sender;

    static AdaptiveConfig makeAdaptiveConfig(uint64_t maxBitrate, int maxFps) {
        AdaptiveConfig adaptiveCfg;
        adaptiveCfg.minBitrate = std::min(adaptiveCfg.minBitrate, maxBitrate);
        adaptiveCfg.maxBitrate = maxBitrate;
        adaptiveCfg.initialBitrate = std::min<uint64_t>(maxBitrate, 8'000'000);
        adaptiveCfg.maxFps = maxFps;
        adaptiveCfg.minFps = std::min(30, maxFps);
        return adaptiveCfg;
    }

    static HostEncodeOverloadConfig makeOverloadConfig(int maxFps) {
        HostEncodeOverloadConfig cfg;
        cfg.maxFps = maxFps;
        cfg.minFps = std::min(30, maxFps);
        return cfg;
    }

    HostPipeline(const Options& options, std::unique_ptr<FrameSource> capture_,
                 std::unique_ptr<PixelConverter> converter_, std::unique_ptr<VideoEncoder> encoder_, UvSocket& sock_,
                 ClientState& state_, SendStore& store_, uint16_t session_, EncoderCaps caps, int maxFps)
        : opt(options),
          sock(sock_),
          state(state_),
          store(store_),
          session(session_),
          capture(std::move(capture_)),
          converter(std::move(converter_)),
          encoder(std::move(encoder_)),
          encoderCaps(caps),
          hostMaxFps(maxFps),
          maxBitrate(opt.bitrateMbps > 0 ? static_cast<uint64_t>(opt.bitrateMbps) * 1'000'000 : kAutoBitrateCeiling),
          adaptiveCfg(makeAdaptiveConfig(maxBitrate, maxFps)),
          targetBitrate(opt.adaptive ? adaptiveCfg.initialBitrate : maxBitrate),
          targetFps(hostMaxFps),
          frameIntervalUs(1'000'000 / static_cast<uint64_t>(targetFps)),
          baseTargetFps(hostMaxFps),
          encodeOverload(makeOverloadConfig(maxFps)) {}

    void resetEncodeOverload(const char* reason) {
        const bool wasActive = encodeOverload.overloaded() || encodeOverload.fpsCap() != 0;
        encodeOverload.reset();
        lastLoadTotals = mediaTotals;
        lastLoadSampleUs = nowUs();
        if (baseTargetFps > 0 && targetFps != baseTargetFps) {
            targetFps = baseTargetFps;
            frameIntervalUs = 1'000'000 / static_cast<uint64_t>(targetFps);
            nextCaptureUs = 0;
        }
        if (wasActive) {
            remoteflash::log::info("encoder_overload state=reset reason=%s fps_cap=0 target_fps=%d\n", reason,
                                   targetFps);
        }
    }

    void applyEncodeOverloadCap() {
        const int base = baseTargetFps > 0 ? baseTargetFps : targetFps;
        const int capped = encodeOverload.applyFps(base);
        if (capped <= 0 || capped == targetFps)
            return;
        const int oldFps = targetFps;
        targetFps = capped;
        frameIntervalUs = 1'000'000 / static_cast<uint64_t>(targetFps);
        nextCaptureUs = 0;
        remoteflash::log::info("media target: %.1f Mbps @ %d -> %d fps (host overload %s)\n",
                               static_cast<double>(targetBitrate) / 1e6, oldFps, targetFps,
                               encodeOverload.fpsCap() != 0 ? "cap" : "cleared");
    }

    void sampleEncodeOverload(uint64_t now) {
        if (now < lastLoadSampleUs || now - lastLoadSampleUs < kOverloadWindowUs)
            return;
        const uint64_t windowUs = now - lastLoadSampleUs;
        lastLoadSampleUs = now;
        const MediaWorkTotals d = MediaWorkTotals::between(mediaTotals, lastLoadTotals);
        lastLoadTotals = mediaTotals;

        HostEncodeLoadSample sample;
        sample.windowUs = windowUs;
        sample.targetFps = targetFps;
        sample.submittedFrames =
            static_cast<uint32_t>(std::min<uint64_t>(d.submitCount, static_cast<uint64_t>(UINT32_MAX)));
        sample.encodedFrames =
            static_cast<uint32_t>(std::min<uint64_t>(d.encodeCount, static_cast<uint64_t>(UINT32_MAX)));
        sample.poolMisses = static_cast<uint32_t>(std::min<uint64_t>(d.poolMisses, static_cast<uint64_t>(UINT32_MAX)));
        sample.convertUs = d.convertUs;
        sample.submitUs = d.submitUs;
        sample.encodeLatencyUs = d.encodeLatencyUs;
        sample.senderBackpressureUs = d.senderBackpressureUs;
        sample.encoderSaturationUs = d.encoderSaturationUs;
        const int base = baseTargetFps > 0 ? baseTargetFps : targetFps;
        const auto update = encodeOverload.observe(sample, base);
        if (update.changed) {
            const double acquireMs = d.acquireCount ? static_cast<double>(d.acquireUs) / 1000.0 / d.acquireCount : 0.0;
            const double convertMs = d.convertCount ? static_cast<double>(d.convertUs) / 1000.0 / d.convertCount : 0.0;
            const double submitMs = d.submitCount ? static_cast<double>(d.submitUs) / 1000.0 / d.submitCount : 0.0;
            const double encodeMs =
                d.encodeCount ? static_cast<double>(d.encodeLatencyUs) / 1000.0 / d.encodeCount : 0.0;
            remoteflash::log::info(
                "encoder_overload state=%s verdict=%s fps_cap=%d base_fps=%d target_fps=%d active_frames=%llu "
                "encoded_frames=%llu pool_misses=%llu sender_backpressure_ms=%.1f encoder_saturation_ms=%.1f "
                "acquire_ms=%.2f convert_ms=%.2f submit_ms=%.2f encode_ms=%.2f\n",
                update.overloaded ? "on" : "off", hostEncodeWindowName(update.window), update.fpsCap, base,
                sample.targetFps,
                static_cast<unsigned long long>(static_cast<uint64_t>(sample.submittedFrames) + sample.poolMisses),
                static_cast<unsigned long long>(sample.encodedFrames),
                static_cast<unsigned long long>(sample.poolMisses),
                static_cast<double>(sample.senderBackpressureUs) / 1000.0,
                static_cast<double>(sample.encoderSaturationUs) / 1000.0, acquireMs, convertMs, submitMs, encodeMs);
            if (update.capChanged)
                applyEncodeOverloadCap();
        }
    }

    void discardDisplayFrames() {
        nextCaptureUs = 0;
        lastSentFrame.store(0);
        {
            std::lock_guard lk(sendM);
            sendQueue.clear();
            sendQueue.markChainBroken();
        }
        keyRequest.request(true);
        std::lock_guard lk(store.m);
        store.frames = {};
        store.next = 0;
    }

    void publishCurrentMonitor() {
        if (!capture)
            return;
        const auto format = capture->format();
        std::lock_guard lk(state.m);
        auto& current = state.currentMonitor;
        current.known = true;
        current.index = currentMonitorIndex;
        current.name = format.monitorName.empty() ? format.description : format.monitorName;
#ifdef RF_OS_WINDOWS
        current.monitorId = format.monitorId;
#endif
    }

    // Switches capture to another enumerated display. On failure the previous
    // capture is kept (the pipeline rebuilds it next iteration) and no monitor
    // baseline is changed.
    bool selectMonitor(int index, std::string_view expectedName = {}, std::string_view expectedId = {}) {
        if (index < 0)
            return false;
        followInputDesktopNow();
        auto source = createMediaBackend().capture;
        if (!source->initialize({index}))
            return false;
        const auto& targetFormat = source->format();
        if (targetFormat.width <= 0 || targetFormat.height <= 0)
            return false;
        std::string actualId;
#ifdef RF_OS_WINDOWS
        actualId = wideToUtf8(targetFormat.monitorId);
#endif
        if (!host::monitorSelectionMatches(index, targetFormat.monitorIndex, expectedName, targetFormat.monitorName,
                                           expectedId, actualId)) {
            remoteflash::log::warn("capture: monitor %d identity mismatch (expected index/name/id)\n", index);
            return false;
        }
        return installCaptureSource(std::move(source), index);
    }

    bool installCaptureSource(std::unique_ptr<FrameSource> source, int index) {
        pipelineReady = false;
        resetEncoder();
        resetEncodeOverload("capture");
        auto previous = std::move(capture);
        const auto previousCaps = encoderCaps;
        capture = std::move(source);
        encoderCaps = probeEncoderCaps(capture->format().vendorId);
        chroma444Unavailable = false;
        if (ensurePipeline()) {
            currentMonitorIndex = index;
            publishCurrentMonitor();
            return true;
        }
        resetEncoder();
        capture = std::move(previous);
        encoderCaps = previousCaps;
        return false;
    }

    bool processMonitorSwitch() {
        MonitorSwitchRequestMsg request;
        bool revoked = false;
        int previousIndex = 0;
        std::string expectedName, expectedId;
        {
            std::lock_guard lk(state.m);
            auto& m = state.monitor;
            if (!m.request || m.result)
                return false;
            request = *m.request;
            revoked = m.revoked;
            previousIndex = currentMonitorIndex;
            expectedName = m.targetName;
            expectedId = m.targetId;
        }
        if (revoked) {
            std::lock_guard lk(state.m);
            auto& m = state.monitor;
            if (m.request && !m.result)
                m.result = MonitorSwitchResultMsg{request.requestId, MonitorSwitchStatus::Denied};
            return true;
        }
        std::string previousName, previousId;
        if (capture) {
#ifdef RF_OS_WINDOWS
            previousId = wideToUtf8(capture->format().monitorId);
#else
            previousName = capture->format().monitorName;
#endif
        }
        discardDisplayFrames();
        followInputDesktopNow();
        const bool switched = selectMonitor(request.index, expectedName, expectedId);
        if (switched) {
            bool revokedNow = false;
            {
                std::lock_guard lk(state.m);
                auto& m = state.monitor;
                revokedNow = m.revoked || !m.request || m.request->requestId != request.requestId;
                if (!revokedNow) {
#ifdef RF_OS_WINDOWS
                    originalIndex = request.index;
                    if (capture)
                        originalMonitor = capture->format().monitorId;
#endif
                    m.bounds = capture ? capture->format().bounds : remoteflash::media::DisplayBounds{};
                    if (!m.result)
                        m.result = MonitorSwitchResultMsg{request.requestId, MonitorSwitchStatus::Ok};
                }
            }
            if (revokedNow) {
                // Permission was revoked or the owner vanished while the OS
                // rebuild was running: restore the previous display when known.
                bool restored = true;
                if (previousIndex >= 0 && previousIndex != request.index) {
                    restored = selectMonitor(previousIndex, previousName, previousId);
                    if (!restored)
                        remoteflash::log::warn("monitor switch revoked; could not restore previous display\n");
                }
                std::lock_guard lk(state.m);
                auto& m = state.monitor;
                if (!restored && capture) {
#ifdef RF_OS_WINDOWS
                    originalIndex = request.index;
                    originalMonitor = capture->format().monitorId;
#endif
                }
                if (!m.result)
                    m.result = MonitorSwitchResultMsg{request.requestId, MonitorSwitchStatus::Denied};
            }
            return true;
        }
        std::lock_guard lk(state.m);
        auto& m = state.monitor;
        if (!m.result)
            m.result = MonitorSwitchResultMsg{request.requestId, MonitorSwitchStatus::Failed};
        return true;
    }

#ifdef RF_OS_WINDOWS
    bool selectDisplay(int index, bool added) {
        if (index < 0)
            return false;
        followInputDesktopNow();
        auto source = createMediaBackend().capture;
        if (!source->initialize({index}))
            return false;
        // Topology can change between driver enumeration and D3D creation.
        // Recheck the index against the driver's baseline before publishing.
        int confirmed = -1;
        if (added) {
            if (virtualDisplay.add(originalIndex, confirmed) != VirtualDisplayStatus::Ok)
                return false;
        } else {
            confirmed = virtualDisplay.originalOutput();
        }
        const auto& id = source->format().monitorId;
        const bool original = _wcsicmp(id.c_str(), originalMonitor.c_str()) == 0;
        if (confirmed != index || id.empty() || (added ? original : !original))
            return false;
        return installCaptureSource(std::move(source), index);
    }

    // Driver configuration and capture can recover independently. A changed
    // display count must not prevent returning to the known original output.
    VirtualDisplayStatus restoreDisplay(bool revoked, bool& recovering) {
        using Status = VirtualDisplayStatus;
        constexpr unsigned maxAutomaticRestores = 3;
        auto status = Status::Ok;
        int index = -1;
        if (virtualDisplay.pending() && !relinquishSettings && (!recovering || revoked)) {
            status = virtualDisplay.restore(index);
            if (revoked)
                ++automaticRestores;
            if (status == Status::Conflict || (automaticRestores >= maxAutomaticRestores && virtualDisplay.pending()))
                relinquishSettings = true;
        }
        if (index < 0)
            index = virtualDisplay.originalOutput();
        recovering = index < 0;
        if (!recovering) {
            const bool stillOriginal =
                capture && _wcsicmp(capture->format().monitorId.c_str(), originalMonitor.c_str()) == 0;
            if (!stillOriginal || !ensurePipeline())
                recovering = !selectDisplay(index, false);
        }
        if (!recovering) {
            originalIndex = index;
            currentMonitorIndex = index;
            publishCurrentMonitor();
            if (relinquishSettings) {
                remoteflash::log::warn("original display recovered, leaving driver settings unchanged\n");
                virtualDisplay.abandon();
                status = Status::Conflict;
            }
            if (!virtualDisplay.pending()) {
                automaticRestores = 0;
                relinquishSettings = false;
            }
        }
        // Pending is the client's invitation to retry Add. On restore it
        // would create another display after the count was already changed.
        if (relinquishSettings || (status == Status::Pending && !virtualDisplay.pending()))
            return Status::Conflict;
        if (status == Status::Pending || (status == Status::Ok && (recovering || virtualDisplay.pending())))
            return Status::Failed;
        return status;
    }

    // Runs even without clients. Never hold the network lock over driver,
    // desktop or encoder calls. The request stays reserved until acknowledged.
    bool processDisplay() {
        VirtualDisplayRequestMsg request;
        bool revoked, switched, recovering;
        {
            std::lock_guard lk(state.m);
            const auto& d = state.display;
            if (!d.request || d.result)
                return false;
            request = *d.request;
            revoked = d.revoked;
            switched = d.switched;
            recovering = d.recovering;
        }
        discardDisplayFrames();
        followInputDesktopNow();
        int index = -1;
        const bool add = !revoked && request.action == VirtualDisplayAction::Add;
        auto status = VirtualDisplayStatus::Ok;
        const bool wasPending = virtualDisplay.pending();
        if (add && originalMonitor.empty()) {
            status = VirtualDisplayStatus::Failed;
        } else if (add) {
            status = virtualDisplay.add(originalIndex, index);
            if (status == VirtualDisplayStatus::Ok && virtualDisplay.pending()) {
                switched = selectDisplay(index, true);
                if (!switched)
                    status = VirtualDisplayStatus::Failed;
            } else if (status == VirtualDisplayStatus::Conflict && virtualDisplay.pending()) {
                relinquishSettings = true;
                status = restoreDisplay(false, recovering);
            }
        } else if (wasPending || recovering) {
            // Never resume a virtual source after a restore attempt, even if
            // the driver cannot yet confirm which index is the original one.
            if (switched) {
                pipelineReady = false;
                resetEncoder();
                capture.reset();
                switched = false;
            }
            status = restoreDisplay(revoked, recovering);
        }
        if (capture && pipelineReady)
            capture->requestRefresh();
        std::lock_guard lk(state.m);
        auto& d = state.display;
        d.switched = switched;
        d.ready = capture != nullptr;
        d.recovering = recovering || (!d.ready && !virtualDisplay.pending());
        if (d.ready)
            d.bounds = capture->format().bounds;
        d.active = virtualDisplay.pending();
        d.result = VirtualDisplayResultMsg{request.requestId, status, d.active};
        return true;
    }
#endif

    void run() {
        std::vector<VideoTarget> targets;
        sender = std::thread([this] { senderRun(); });
        while (g_shared.run) {
#ifdef RF_OS_WINDOWS
            if (processDisplay())
                continue;
#endif
            if (processMonitorSwitch())
                continue;
            if (!snapshotSessions(targets))
                continue;
            updateTargets(targets);
            if (!adaptEncoder() || !ensurePipeline()) {
                continue;
            }
            captureAndSubmit();
            drainEncoder(targets);
            sampleEncodeOverload(nowUs());
            printStats();
        }
        sendStop.store(true);
        sendCv.notify_one();
        sender.join();
#ifdef RF_OS_WINDOWS
        if (virtualDisplay.pending() && !relinquishSettings) {
            discardDisplayFrames();
            resetEncoder();
            capture.reset();
            followInputDesktopNow();
            int ignored = -1;
            if (virtualDisplay.restore(ignored) != VirtualDisplayStatus::Ok)
                remoteflash::log::warn("could not restore virtual display on shutdown\n");
        }
#endif
    }

    void senderRun() {
        uint64_t nextSendUs = 0, generation = 0;
        uint64_t displayGeneration = 0;
        for (;;) {
            PendingFrame pf;
            bool haveFrame = false, requestKey = false;
            std::vector<uint32_t> droppedIds;
            {
                std::unique_lock lk(sendM);
                sendCv.wait(lk, [&] { return sendStop.load(std::memory_order_relaxed) || !sendQueue.empty(); });
                if (sendStop.load(std::memory_order_relaxed) || sendQueue.empty())
                    return;
                auto popped = sendQueue.pop(nowUs());
                haveFrame = popped.frame.has_value();
                if (haveFrame)
                    pf = std::move(*popped.frame);
                requestKey = popped.requestKey;
                droppedIds = std::move(popped.droppedIds);
            }
            if (!droppedIds.empty()) {
                store.discardFrames(droppedIds);
                statDrops.fetch_add(droppedIds.size(), std::memory_order_relaxed);
            }
            if (requestKey)
                requestKeyFrame();
            if (!haveFrame)
                continue;
            const bool key = pf.info.type == FrameType::Key;
            if (pf.policyGeneration != state.policyGeneration.load()) {
                if (key) {
                    std::lock_guard lk(sendM);
                    sendQueue.finishFrame(true, false, nowUs());
                }
                store.discardFrame(pf.info.frameId);
                statDrops.fetch_add(1, std::memory_order_relaxed);
                continue;
            }
            if (generation != pf.policyGeneration) {
                generation = pf.policyGeneration;
                nextSendUs = 0;
            }
            const uint64_t currentDisplayGeneration = state.displayGeneration.load();
            if (displayGeneration != currentDisplayGeneration) {
                displayGeneration = currentDisplayGeneration;
                nextSendUs = 0;
            }
            const TransmitResult result = transmitFrame(pf, nextSendUs);
            const bool completed = result == TransmitResult::Completed;
            if (result == TransmitResult::Failed) {
                store.discardFrame(pf.info.frameId);
                statDrops.fetch_add(1, std::memory_order_relaxed);
                std::vector<uint32_t> waiting;
                {
                    std::lock_guard lk(sendM);
                    if (key)
                        sendQueue.finishFrame(true, false, nowUs());
                    waiting = sendQueue.abandonChain();
                }
                if (!waiting.empty()) {
                    store.discardFrames(waiting);
                    statDrops.fetch_add(waiting.size(), std::memory_order_relaxed);
                }
                // A frame that could not be packetized never reached the
                // client; deltas depending on it cannot be decoded, so restart
                // the chain from a new key instead of stalling forever.
                requestKeyFrame();
                continue;
            }
            if (!completed) {
                store.discardFrame(pf.info.frameId);
                statDrops.fetch_add(1, std::memory_order_relaxed);
            }
            if (key) {
                std::lock_guard lk(sendM);
                sendQueue.finishFrame(true, completed, nowUs());
            }
        }
    }

    void requestKeyFrame() {
        std::lock_guard lk(state.m);
        state.keyRequested = true;
    }

    bool chainBroken() {
        std::lock_guard lk(sendM);
        return sendQueue.chainBroken();
    }

    bool outstandingKey() {
        std::lock_guard lk(sendM);
        return sendQueue.outstandingKey();
    }

    bool snapshotSessions(std::vector<VideoTarget>& targets) {
        targets.clear();
        {
            std::unique_lock lk(state.m);
#ifdef RF_OS_WINDOWS
            const auto& d = state.display;
            if (d.request || (d.revoked && d.switched) || !d.ready) {
                lk.unlock();
                sleepMs(5);
                return false;
            }
#endif
            if (state.monitor.request || state.monitor.result) {
                lk.unlock();
                sleepMs(5);
                return false;
            }
            captureGeneration = state.displayGeneration.load();
            const uint64_t now = nowUs();
            const auto generation = state.policyGeneration.load();
            if (generation != policyGeneration) {
                policyGeneration = generation;
                pipelineReady = false;
                sessionAdapt.clear();
                resetEncodeOverload("policy");
                nextCaptureUs = 0;
                keyRequest.request(true);
                std::lock_guard qlk(sendM);
                sendQueue.markChainBroken();
            }
            for (const auto& t : state.targets) {
#ifdef RF_OS_WINDOWS
                if (d.owner && d.owner != t.sessionId)
                    continue;
#endif
                if (t.encrypted && t.sink.valid() && t.videoSeq)
                    targets.push_back(t);
            }
            if (targets.empty()) {
                hadClient = false;
                loggedCodecConflict = false;
                loggedConflictCodecCaps = 0;
            } else {
                hadClient = true;
                if (std::exchange(state.keyRequested, false))
                    keyRequest.request();
                // Heal a lost tail frame: the screen went static, yet a Hello
                // sent after our last frame says some client never got it.
                const uint32_t sentPlusOne = lastSentFrame.load(std::memory_order_relaxed);
                if (sentPlusOne && now - lastHealUs > 500'000) {
                    const uint64_t sentUs = lastSendUsAtomic.load(std::memory_order_relaxed);
                    for (const auto& t : targets) {
                        if (t.lastFrameId != sentPlusOne - 1 && t.lastHelloUs > sentUs + 50'000) {
                            keyRequest.request();
                            lastHealUs = now;
                            break;
                        }
                    }
                }
            }
        }
        if (!hadClient || targets.empty()) {
            sessionAdapt.clear();
            detailRefresh.reset();
            resetEncodeOverload("no-clients");
            sleepMs(20);
            return false;
        }
        if (targets.size() == 1) {
            aggregatedMedia = targets.front().media;
        } else {
            std::vector<ClientMediaNeed> needs;
            needs.reserve(targets.size());
            for (const auto& t : targets)
                needs.push_back(t.media);
            aggregatedMedia = aggregateMediaNeeds(needs);
        }
        // Multiple clients without a common codec cannot all receive video:
        // the resolver keeps one supported codec and per-target filtering
        // skips clients that did not advertise it. Log only the transition so
        // a persistent disagreement does not flood the log every loop.
        if (aggregatedMedia.codecCapsConflict != loggedCodecConflict ||
            (aggregatedMedia.codecCapsConflict && aggregatedMedia.codecCaps != loggedConflictCodecCaps)) {
            loggedCodecConflict = aggregatedMedia.codecCapsConflict;
            loggedConflictCodecCaps = aggregatedMedia.codecCaps;
            if (loggedCodecConflict) {
                remoteflash::log::warn(
                    "media: %zu active clients have no common codec mask (0x%x); per-target filtering skips "
                    "unsupported clients\n",
                    targets.size(), static_cast<unsigned>(aggregatedMedia.codecCaps));
            } else {
                remoteflash::log::info("media: active clients share codec mask 0x%x (%zu clients)\n",
                                       static_cast<unsigned>(aggregatedMedia.codecCaps), targets.size());
            }
        }
        return true;
    }

    void updateTargets(const std::vector<VideoTarget>& targets) {
        // Drop adaptive state for sessions that have disconnected.
        for (auto it = sessionAdapt.begin(); it != sessionAdapt.end();) {
            const uint64_t sid = it->first;
            const bool alive =
                std::any_of(targets.begin(), targets.end(), [sid](const VideoTarget& t) { return t.sessionId == sid; });
            if (!alive)
                it = sessionAdapt.erase(it);
            else
                ++it;
        }

        ceiling = {};
        restrictions.flags = UINT32_MAX;
        for (const auto& t : targets) {
            ceiling.video = std::min(ceiling.video, t.ceiling.video);
            ceiling.fps = std::min(ceiling.fps, t.ceiling.fps);
            ceiling.width = std::min(ceiling.width, t.ceiling.width);
            ceiling.height = std::min(ceiling.height, t.ceiling.height);
            restrictions.flags &= t.policyFlags;
        }
        uint64_t wantBitrate = std::min(maxBitrate, uint64_t{ceiling.video} * 1000);
        int wantFps = static_cast<int>(std::min<uint32_t>(hostMaxFps, ceiling.fps));
        adaptiveCfg = makeAdaptiveConfig(wantBitrate, wantFps);
        uint16_t strongestFec = 0;

        for (const auto& t : targets) {
            if (pipelineReady && !codecCapsAllowCodec(t.media.codecCaps, encoderCfg.codec))
                continue;
            auto [it, inserted] = sessionAdapt.try_emplace(t.sessionId, adaptiveCfg);
            SessionAdapt& sa = it->second;
            if (opt.adaptive && t.feedbackSeq != sa.seenFeedbackSeq) {
                sa.seenFeedbackSeq = t.feedbackSeq;
                Feedback sample = t.feedback;
                const uint64_t reportedTotal = static_cast<uint64_t>(sample.packetsReceived) + sample.packetsLost;
                bool silenceLoss = false;
                if (reportedTotal < 10 && sample.rttUs != 0 && sa.hostBytesSinceFeedback > 100'000) {
                    // A static screen and a blackholed video path both look like
                    // "no packets" on the client. The host knows whether it actually
                    // emitted video; if it did, treat the silence as severe loss.
                    // Feedback reflects client state one RTT ago, so keep bytes
                    // accumulating until at least a full RTT plus margin has passed;
                    // high RTT alone can otherwise race the first feedback with video
                    // still in flight.
                    const uint64_t rttUs = sample.rttUs;
                    const uint64_t bytesAgeUs = sa.hostBytesStartUs ? nowUs() - sa.hostBytesStartUs : 0;
                    if (bytesAgeUs > rttUs + 100'000) {
                        sample.packetsReceived = static_cast<uint32_t>(reportedTotal);
                        sample.packetsLost = static_cast<uint32_t>(reportedTotal + 100);
                        silenceLoss = true;
                    }
                }
                if (reportedTotal >= 10 || silenceLoss || sa.hostBytesSinceFeedback <= 100'000) {
                    sa.hostBytesSinceFeedback = 0;
                    sa.hostBytesStartUs = 0;
                }
                const uint64_t feedbackNow = nowUs();
                const AdaptiveUpdate decision = sa.adaptive.update(sample, feedbackNow);
                const bool adaptiveAction = decision.bitrateChanged || decision.fpsChanged;
                const bool classChanged = !sa.feedbackLogged || decision.congested != sa.loggedCongested ||
                                          decision.severe != sa.loggedSevere ||
                                          decision.queueing != sa.loggedQueueing ||
                                          decision.severeQueueing != sa.loggedSevereQueueing ||
                                          decision.repeatedFrameLoss != sa.loggedRepeatedFrameLoss || silenceLoss;
                bool emitFeedback = false;
                if (decision.sampled) {
                    if (classChanged || decision.fpsChanged) {
                        emitFeedback = true;
                    } else if (adaptiveAction) {
                        if (feedbackNow - sa.lastFeedbackLogUs >= kFeedbackActionLogIntervalUs)
                            emitFeedback = true;
                        else
                            ++sa.pendingAdaptActions;
                    }
                }
                if (emitFeedback) {
                    // The client-reported latency is an aggregate
                    // capture->decoded end-to-end value; it can include client
                    // decode preemption and is not by itself a bandwidth
                    // conclusion. Log its raw value, the one-way RTT baseline
                    // and the explicit queueing excess separately.
                    const uint64_t rawTotal =
                        static_cast<uint64_t>(t.feedback.packetsReceived) + t.feedback.packetsLost;
                    const double rawLossPermille =
                        rawTotal ? static_cast<double>(t.feedback.packetsLost) * 1000.0 / rawTotal : 0.0;
                    const double decisionLossPermille = decision.lossRatio * 1000.0;
                    const double oneWayMs = static_cast<double>(decision.oneWayUs) / 1000.0;
                    const double queueingMs = decision.latencyValid && decision.latencyUs > decision.oneWayUs
                                                  ? static_cast<double>(decision.latencyUs - decision.oneWayUs) / 1000.0
                                                  : 0.0;
                    std::string reasons;
                    const auto addReason = [&](const char* token) {
                        if (!reasons.empty())
                            reasons.push_back('|');
                        reasons += token;
                    };
                    if (silenceLoss)
                        addReason("silence_loss");
                    if (decision.lossRatio > 0.20)
                        addReason("severe_packet_loss");
                    else if (decision.lossRatio > 0.08)
                        addReason("packet_loss");
                    if (decision.repeatedFrameLoss)
                        addReason("repeated_frame_loss");
                    if (decision.severeQueueing)
                        addReason("severe_queueing");
                    else if (decision.queueing)
                        addReason("queueing_delay");
                    if (decision.bitrateIncreased || decision.fpsIncreased)
                        addReason("stable_growth");
                    if (reasons.empty())
                        reasons = decision.congested ? "congested" : "clean";
                    const unsigned actions = (adaptiveAction ? 1u : 0u) + sa.pendingAdaptActions;
                    sa.pendingAdaptActions = 0;
                    remoteflash::log::info(
                        "event=host_feedback session=%llu window_ms=%u fb_packets_rx=%u fb_packets_lost=%u "
                        "fb_frames_lost=%u fb_loss_permille=%.1f fb_rtt_ms=%.1f fb_e2e_capture_to_decoded_ms=%.1f "
                        "fb_latency_valid=%d decision_loss_permille=%.1f rtt_ms=%.1f one_way_ms=%.1f "
                        "queueing_ms=%.1f reasons=%s congested=%d severe=%d silence_loss=%d "
                        "from_bitrate_mbps=%.1f to_bitrate_mbps=%.1f from_fps=%d to_fps=%d actions=%u\n",
                        static_cast<unsigned long long>(t.sessionId), t.feedback.windowMs, t.feedback.packetsReceived,
                        t.feedback.packetsLost, t.feedback.framesLost, rawLossPermille,
                        static_cast<double>(t.feedback.rttUs) / 1000.0,
                        static_cast<double>(t.feedback.latencyUs) / 1000.0, t.feedback.latencyUs != 0 ? 1 : 0,
                        decisionLossPermille, static_cast<double>(decision.rttUs) / 1000.0, oneWayMs, queueingMs,
                        reasons.c_str(), decision.congested ? 1 : 0, decision.severe ? 1 : 0, silenceLoss ? 1 : 0,
                        static_cast<double>(sa.loggedBitrate) / 1e6, static_cast<double>(decision.bitrate) / 1e6,
                        sa.loggedFps, decision.fps, actions);
                    sa.feedbackLogged = true;
                    sa.loggedCongested = decision.congested;
                    sa.loggedSevere = decision.severe;
                    sa.loggedQueueing = decision.queueing;
                    sa.loggedSevereQueueing = decision.severeQueueing;
                    sa.loggedRepeatedFrameLoss = decision.repeatedFrameLoss;
                    sa.loggedBitrate = decision.bitrate;
                    sa.loggedFps = decision.fps;
                    sa.lastFeedbackLogUs = feedbackNow;
                }
                // FEC level follows the downlink loss the client reports. Parity
                // repairs isolated loss without waiting the retransmit RTT, which
                // is what latency-sensitive input on a lossy link needs.
                const uint64_t reported = static_cast<uint64_t>(sample.packetsReceived) + sample.packetsLost;
                const uint32_t permille =
                    reported ? static_cast<uint32_t>(static_cast<uint64_t>(sample.packetsLost) * 1000 / reported) : 0;
                const uint16_t oldFec = sa.fecGroupSize;
                const char* fecTrigger = "";
                const uint16_t targetFec = permille >= 100 ? 4 : permille >= 40 ? 6 : permille >= 10 ? 10 : 0;
                // Raising protection reacts immediately; weakening it waits
                // for a few clean windows so one 0-loss sample at a low steady
                // loss rate does not toggle FEC off and back on every second.
                const bool stronger = targetFec != 0 && (sa.fecGroupSize == 0 || targetFec < sa.fecGroupSize);
                if (stronger) {
                    sa.fecGroupSize = targetFec;
                    sa.fecWeakerWindows = 0;
                    fecTrigger = "feedback_loss";
                } else if (targetFec != sa.fecGroupSize) {
                    if (++sa.fecWeakerWindows >= 4) {
                        sa.fecGroupSize = targetFec;
                        sa.fecWeakerWindows = 0;
                        fecTrigger = "clean_windows";
                    }
                } else {
                    sa.fecWeakerWindows = 0;
                }
                if (sa.fecGroupSize != oldFec) {
                    remoteflash::log::info(
                        "event=host_fec session=%llu from_group=%u to_group=%u loss_permille=%u window_ms=%u "
                        "trigger=%s\n",
                        static_cast<unsigned long long>(t.sessionId), oldFec, sa.fecGroupSize, permille,
                        sample.windowMs, fecTrigger);
                }
            }
            if (opt.adaptive) {
                wantBitrate = std::min(wantBitrate, sa.adaptive.bitrate());
                wantFps = std::min(wantFps, sa.adaptive.fps());
                if (sa.fecGroupSize != 0 && (strongestFec == 0 || sa.fecGroupSize < strongestFec))
                    strongestFec = sa.fecGroupSize;
            }
        }
        if (strongestFec != fecGroupSize) {
            const uint16_t oldFec = fecGroupSize;
            fecGroupSize = strongestFec;
            remoteflash::log::info("media fec group size: %s -> %s\n", oldFec ? std::to_string(oldFec).c_str() : "off",
                                   fecGroupSize ? std::to_string(fecGroupSize).c_str() : "off");
        }

        // Client requirements are ceilings, never floors: take the tightest
        // ceiling across all active clients so no client is overwhelmed.
        const uint32_t capMbps = aggregatedMedia.capBitrateMbps;
        const int capFps = aggregatedMedia.capFps;
        const int fpsCeiling = capFps > 0 ? std::min(hostMaxFps, capFps) : hostMaxFps;
        const uint64_t newBitrate = std::min(wantBitrate, bitrateCeiling());
        const int wantedFps = std::min(wantFps, fpsCeiling);
        baseTargetFps = wantedFps;
        // Host encoder overload is an additional runtime ceiling over the
        // existing client/policy aggregation; it never changes those inputs.
        const int newFps = encodeOverload.applyFps(wantedFps);
        if (newBitrate != targetBitrate || newFps != targetFps) {
            const uint64_t oldBitrate = targetBitrate;
            const int oldFps = targetFps;
            targetBitrate = newBitrate;
            if (targetFps != newFps)
                nextCaptureUs = 0;
            targetFps = newFps;
            frameIntervalUs = 1'000'000 / static_cast<uint64_t>(targetFps);
            remoteflash::log::info(
                "media target: %.1f -> %.1f Mbps @ %d -> %d fps (client ceiling %u Mbps / %d fps, %zu clients)\n",
                static_cast<double>(oldBitrate) / 1e6, static_cast<double>(targetBitrate) / 1e6, oldFps, targetFps,
                capMbps, capFps, targets.size());
        }
    }

    uint64_t bitrateCeiling() const {
        const uint32_t capMbps = aggregatedMedia.capBitrateMbps;
        const uint64_t cap = capMbps ? uint64_t{capMbps} * 1'000'000 : maxBitrate;
        return std::min({maxBitrate, cap, uint64_t{ceiling.video} * 1000});
    }

    bool keyRequestBypassesCooldown() const {
#ifdef RF_OS_WINDOWS
        return keyRequest.forced();
#else
        return false;
#endif
    }

    bool consumeKeyRequest(uint64_t ts) {
        // A pending request that is inside the cooldown (or waiting for an
        // outstanding key) stays pending so a static screen can retry on its
        // 50 ms capture timeout after the cooldown expires.
        return keyRequest.consume(ts, lastEncoderReinitUs, outstandingKey(), keyRequestBypassesCooldown());
    }

    bool keyRequestReady(uint64_t ts) {
        if (!keyRequest.pending())
            return false;
        const bool outstanding = outstandingKey();
        return keyRequest.ready(ts, lastEncoderReinitUs, outstanding, keyRequestBypassesCooldown());
    }

    struct DeltaGate {
        bool canEncode = true;
        bool senderBackpressure = false;
        bool encoderSaturation = false;
    };

    // Keep encoder submissions bounded by the queue plus frames already in the
    // encoder, so an in-flight key that serializes slowly cannot let waiting
    // deltas overflow the queue and drop an encoded delta (which would break
    // the dependency chain and request another key). The blocked state is
    // attributed separately: sendQueue and inFlight share the pending budget,
    // and a dominating encoder side is encoder saturation, not network/sender
    // backpressure.
    DeltaGate deltaGate() {
        std::lock_guard lk(sendM);
        constexpr size_t limit = remoteflash::host::kMaxPendingVideoFrames;
        const size_t queued = sendQueue.size();
        const size_t inEncoder = static_cast<size_t>(std::max(0, encoder->inFlight()));
        DeltaGate gate;
        // A stuck encoder must still reach its own submit failure/rebuild path
        // instead of being throttled forever here.
        if (inEncoder >= limit)
            gate.canEncode = queued < limit;
        else
            gate.canEncode = queued + inEncoder < limit;
        if (!gate.canEncode) {
            const bool senderFull = queued >= limit;
            const bool encoderFull = inEncoder >= limit;
            if (senderFull || encoderFull) {
                gate.senderBackpressure = senderFull;
                gate.encoderSaturation = encoderFull;
            } else {
                gate.senderBackpressure = queued >= inEncoder;
                gate.encoderSaturation = inEncoder >= queued;
            }
        }
        return gate;
    }

    void resetEncoder() {
        lastFrame.reset();
        lastRoi.clear();
        detailRefresh.encoderReopened();
        detailRefreshTs = 0;
        encoder->close();
        converter->reset();
    }

    bool openEncoder(EncoderConfig cfg) {
        const auto& source = capture->format();
        const auto size = ceiling.scaledSize(source.width, source.height);
        cfg.width = size.first;
        cfg.height = size.second;
        if (!cfg.width || !cfg.height)
            return false;
        cfg.bitrate = static_cast<int64_t>(targetBitrate);
        cfg.fps = targetFps;
        for (int attempt = 0; attempt < 3; ++attempt) {
            if (!mediaRequirement(cfg.codec, cfg.chroma))
                return false;
            const auto initialize = [&] {
                if (!converter->initialize(*capture, cfg.width, cfg.height, cfg.fps, cfg.chroma) ||
                    !encoder->initialize(*capture, cfg))
                    return false;
                // Feed the converter the encoder's actual input layout: AV1
                // may have tried a vendor encoder and fallen back to libaom.
                if (!converter->prepareForEncoder(encoder->usesCpuFrames(), cfg.chroma)) {
                    encoder->close();
                    converter->reset();
                    return false;
                }
                return true;
            };
            bool ok = initialize();
            if (!ok && cfg.chroma == ChromaMode::Yuv444 && restrictions.has(ResourcePolicy::Chroma420)) {
                // Either the GPU cannot produce AYUV or the installed encoder has
                // no 4:4:4 profile. Keep sharing instead of failing.
                remoteflash::log::warn("4:4:4 is not available on this GPU, falling back to 4:2:0\n");
                chroma444Unavailable = true;
                cfg.chroma = ChromaMode::Yuv420;
                ok = initialize();
            }
            if (!ok) {
                // AV1/VP9 are optional runtime backends. If opening the chosen
                // encoder fails (unsupported GPU, missing runtime library),
                // retry resolution without it so HEVC/H.264 continues instead
                // of rebuilding forever.
                if (!isLegacyCodec(cfg.codec) && !(codecUnavailableMask & codecCapBit(cfg.codec))) {
                    codecUnavailableMask |= codecCapBit(cfg.codec);
                    remoteflash::log::warn("encoder for %s failed to open, falling back to another codec\n",
                                           codecDisplayName(cfg.codec));
                    encoder->close();
                    converter->reset();
                    continue;
                }
                return false;
            }
            roiEnabled = encoder->supportsRegionOfInterest() && !std::getenv("REMOTEFLASH_DISABLE_ROI");
            damageTracked = capture->setDamageTracking(roiEnabled);
            encoderCfg = cfg;
            encoderBitrate = targetBitrate;
            encoderFps = targetFps;
            lastEncoderReinitUs = nowUs();
            keyRequest.request();
            capture->requestRefresh();
            {
                std::lock_guard lk(state.m);
                const std::string cap = capture->captureMethod();
                const std::string enc = encoder->name();
                if (state.hostInfo.capture != cap || state.hostInfo.encoder != enc) {
                    state.hostInfo.capture = cap;
                    state.hostInfo.encoder = enc;
                    ++state.hostInfoRev;
                }
            }
            return true;
        }
        return false;
    }

    bool reinitEncoder() {
        resetEncoder();
        if (!openEncoder(encoderCfg))
            return false;
        remoteflash::log::info("encoder updated: %.1f Mbps @ %d fps, %s %s\n", static_cast<double>(targetBitrate) / 1e6,
                               targetFps, encoder->name().c_str(), chromaModeName(encoderCfg.chroma));
        return true;
    }

    bool mediaRequirement(Codec& codec, ChromaMode& chroma) {
        remoteflash::host::MediaNegotiationPolicy policy;
        policy.allowH264 = restrictions.has(ResourcePolicy::H264);
        policy.allowHevc = restrictions.has(ResourcePolicy::Hevc);
        policy.allowAv1 = restrictions.has(ResourcePolicy::Av1);
        policy.allowVp9 = restrictions.has(ResourcePolicy::Vp9);
        policy.allowChroma420 = restrictions.has(ResourcePolicy::Chroma420);
        policy.allowChroma444 = !chroma444Unavailable && restrictions.has(ResourcePolicy::Chroma444);
        auto effectiveCaps = encoderCaps;
        effectiveCaps.codecs = static_cast<uint8_t>(effectiveCaps.codecs & ~codecUnavailableMask);
        const auto requirement = remoteflash::host::resolveMediaRequirement(
            opt.codec != "auto", opt.selectedCodec, opt.chroma != "auto", opt.selectedChroma, effectiveCaps,
            aggregatedMedia.codecCaps, aggregatedMedia.codecPref, aggregatedMedia.chromaPref, policy);
        if (!requirement)
            return false;
        codec = requirement->codec;
        chroma = requirement->chroma;
        return true;
    }

    bool adaptEncoder() {
        if (pipelineReady) {
            Codec wantCodec;
            ChromaMode wantChroma;
            if (!mediaRequirement(wantCodec, wantChroma)) {
                remoteflash::log::error("no compatible media requirement for the active clients/policy\n");
                resetEncoder();
                pipelineReady = false;
                return false;
            }
            if (wantCodec != encoderCfg.codec || wantChroma != encoderCfg.chroma) {
                remoteflash::log::info("client media requirement changed (%s %s -> %s %s), reopening the encoder\n",
                                       codecDisplayName(encoderCfg.codec), chromaModeName(encoderCfg.chroma),
                                       codecDisplayName(wantCodec), chromaModeName(wantChroma));
                resetEncodeOverload("encoder-config");
                // Never leave queued or retransmittable frames of the old
                // codec around for the new stream; the reopened encoder emits
                // a fresh key frame for the new requirement.
                discardDisplayFrames();
                if (!reinitEncoder()) {
                    remoteflash::log::error("encoder requirement change failed, rebuilding the pipeline\n");
                    pipelineReady = false;
                    return false;
                }
                return true;
            }
        }
        if (pipelineReady && (targetBitrate != encoderBitrate || targetFps != encoderFps)) {
            const uint64_t now = nowUs();
            if (targetBitrate != encoderBitrate && encoder->setBitrate(static_cast<int64_t>(targetBitrate))) {
                // NVENC reconfigures in place (and emits IDR itself), avoiding
                // the keyframe churn of a full encoder reopen.
                if (encoder->runtimeBitrateMayForceKey())
                    detailRefresh.bitrateChangeMayForceKey(now);
                encoderBitrate = targetBitrate;
                lastEncoderReinitUs = now;
                remoteflash::log::info("encoder bitrate adapted: %.1f Mbps\n",
                                       static_cast<double>(targetBitrate) / 1e6);
            }
            const bool significant =
                targetFps != encoderFps || needsEncoderBitrateReopen(targetBitrate, encoderBitrate);
            const bool downward = targetBitrate < encoderBitrate || targetFps < encoderFps;
            const uint64_t sinceReinit = now - lastEncoderReinitUs;
            // Reopening an AMF encoder forces a large keyframe and drops the
            // in-flight delta chain. A downward bitrate or frame-rate change
            // must not wait while the old encoder keeps feeding an overloaded
            // host/link (the pacer otherwise uses max(target, encoderBitrate)).
            // Upward changes stay batched so target growth cannot jump several
            // steps past the encoder's configured bitrate at once.
            const bool due = downward || sinceReinit > 6'000'000;
            if (significant && due && !reinitEncoder()) {
                remoteflash::log::error("encoder adaptation failed, rebuilding the pipeline\n");
                pipelineReady = false;
                return false;
            }
        }

        return true;
    }

    bool ensurePipeline() {
        if (!pipelineReady) {
            resetEncoder();
            resetEncodeOverload("pipeline");
            // A desktop switch (lock screen, UAC) invalidates the duplication
            // object; the thread must be attached to the new input desktop
            // before it can duplicate it. Failures keep the old desktop for a
            // per-user host, which is the pre-service behaviour.
            followInputDesktopNow();
            if (!capture->restart()) {
                sleepMs(200);
                return false;
            }
            EncoderConfig cfg;
            const CaptureFormat& captureFormat = capture->format();
            cfg.vendorId = captureFormat.vendorId;
            if (!openEncoder(cfg)) {
                remoteflash::log::error("failed to set up the encode pipeline, retrying\n");
                if (policyGeneration && !state.captureRecoveryUntilUs.load())
                    state.mediaFailedGeneration.store(policyGeneration);
                sleepMs(1000);
                return false;
            }
#ifdef RF_OS_WINDOWS
            {
                std::lock_guard lk(state.m);
                state.updatedBounds = captureFormat.bounds;
            }
#endif
            remoteflash::log::event("state", "streaming");
            remoteflash::log::info("streaming %dx%d @ %d fps, %.1f Mbps (host ceiling %.1f Mbps), %s %s %s\n",
                                   encoderCfg.width, encoderCfg.height, encoderCfg.fps,
                                   static_cast<double>(targetBitrate) / 1e6, static_cast<double>(maxBitrate) / 1e6,
                                   encoder->name().c_str(), codecDisplayName(encoderCfg.codec),
                                   chromaModeName(encoderCfg.chroma));
            pipelineReady = true;
        }

        return true;
    }

    // Capture-loop side of frame emission: assign the frame id, keep the
    // retransmit copy, account the bytes and hand the frame to the sender
    // thread. Never blocks on pacing, so capture/encode stay the only work
    // priced into the frame interval.
    void sendPacket(std::span<const uint8_t> data, bool key, uint64_t captureTsUs, bool stillRefresh,
                    const std::vector<VideoTarget>& targets) {
        const uint32_t id = nextFrameId++;
        const FrameInfo info{id, key ? FrameType::Key : FrameType::Delta, encoderCfg.codec, captureTsUs};
        const uint64_t enqueuedUs = nowUs();
        bool admitted = key, queued = false, requestKey = false;
        std::vector<uint32_t> droppedIds;
        // A dropped delta invalidates every delta after it, so once the sender
        // has broken the dependency chain there is no point queueing anything
        // until a key frame restarts it. Also reject stale/full deltas before
        // copying their payload into the retransmit store.
        if (!key) {
            {
                std::lock_guard lk(sendM);
                auto result = sendQueue.admitDelta(enqueuedUs);
                admitted = result.queued;
                requestKey = result.requestKey;
                droppedIds = std::move(result.droppedIds);
            }
        }
        if (!droppedIds.empty()) {
            store.discardFrames(droppedIds);
            statDrops.fetch_add(droppedIds.size(), std::memory_order_relaxed);
            droppedIds.clear();
        }
        if (!admitted) {
            statDrops.fetch_add(1, std::memory_order_relaxed);
            if (requestKey)
                requestKeyFrame();
            return;
        }
        auto owned = std::make_shared<std::vector<uint8_t>>(data.begin(), data.end());
        {
            std::lock_guard lk(state.m);
            if (policyGeneration != state.policyGeneration.load())
                return;
            store.pushOwned(info, owned);
        }
        PendingFrame pf;
        pf.generation = captureGeneration;
        pf.policyGeneration = policyGeneration;
        pf.info = info;
        pf.data = owned;
        pf.targets = targets;
        pf.fecGroupSize = fecGroupSize;
        pf.paceRate = stillRefresh
                          ? std::min(targetBitrate, bitrateCeiling())
                          : std::min(std::max(targetBitrate, encoderBitrate) * 5 / 4, uint64_t{ceiling.video} * 1000);
        pf.enqueuedUs = enqueuedUs;
        {
            std::lock_guard lk(sendM);
            if (key) {
                auto result = sendQueue.pushKey(std::move(pf), enqueuedUs);
                queued = result.queued;
                requestKey = result.requestKey;
                droppedIds = std::move(result.droppedIds);
            } else {
                // The sender may have broken the chain while this frame was
                // being prepared; pushAdmittedDelta rechecks under the same lock.
                queued = sendQueue.pushAdmittedDelta(std::move(pf));
            }
        }
        if (!droppedIds.empty()) {
            store.discardFrames(droppedIds);
            statDrops.fetch_add(droppedIds.size(), std::memory_order_relaxed);
        }
        if (!queued) {
            store.discardFrame(id);
            statDrops.fetch_add(1, std::memory_order_relaxed);
            if (requestKey)
                requestKeyFrame();
            return;
        }
        if (key)
            keyRequest.produced(nowUs());
        ++statFrames;
        statBytes += data.size();
        for (const auto& t : targets) {
            if (!codecCapsAllowCodec(t.media.codecCaps, encoderCfg.codec))
                continue;
            if (auto it = sessionAdapt.find(t.sessionId); it != sessionAdapt.end()) {
                auto& sa = it->second;
                if (sa.hostBytesSinceFeedback == 0)
                    sa.hostBytesStartUs = enqueuedUs;
                sa.hostBytesSinceFeedback += data.size();
            }
        }
        sendCv.notify_one();
    }

    enum class TransmitResult { Completed, Aborted, Failed };

    // Sender-thread side: pace the fragments over the frame interval instead
    // of bursting the whole frame into the socket at once - bursts overflow
    // the queues of anything slower than a LAN switch. Aborted covers
    // generation changes and shutdown; Failed is a real packetize failure
    // that must break the dependent chain and request a new key.
    TransmitResult transmitFrame(PendingFrame& pf, uint64_t& nextSendUs) {
        // An idle sender must not bank bandwidth for the next frame.
        nextSendUs = std::max(nextSendUs, nowUs());
        std::atomic<uint64_t> templateSeq{0};
        bool aborted = false;
        const auto abortedByGeneration = [&] {
            if (pf.policyGeneration != state.policyGeneration.load())
                return true;
            if (pf.generation != state.displayGeneration.load())
                return true;
            return false;
        };
        const bool packetized = packetizeFrame(
            pf.info, {pf.data->data(), pf.data->size()}, session, templateSeq,
            [&](std::span<uint8_t> d) {
                if (aborted)
                    return;
                if (sendStop.load(std::memory_order_relaxed) || abortedByGeneration()) {
                    aborted = true;
                    return;
                }
                const uint64_t intervalUs =
                    static_cast<uint64_t>(d.size() + kAeadTagSize) * 8 * 1'000'000 / pf.paceRate;
                while (nextSendUs > nowUs() + 10'000) {
                    if (sendStop.load(std::memory_order_relaxed) || abortedByGeneration()) {
                        aborted = true;
                        return;
                    }
                    sleepMs(5);
                }
                waitUntilUs(nextSendUs);
                if (sendStop.load(std::memory_order_relaxed) || abortedByGeneration()) {
                    aborted = true;
                    return;
                }
                for (const auto& t : pf.targets) {
                    if (!codecCapsAllowCodec(t.media.codecCaps, pf.info.codec))
                        continue;
                    while (!t.budget->reserve(d.size() + kAeadTagSize, nowUs())) {
                        if (sendStop.load(std::memory_order_relaxed) || abortedByGeneration()) {
                            aborted = true;
                            return;
                        }
                        sleepMs(1);
                    }
                    if (abortedByGeneration()) {
                        aborted = true;
                        return;
                    }
                    const uint64_t seq = t.videoSeq->fetch_add(1, std::memory_order_relaxed);
                    rewritePacketSeq(d, seq);
                    uint8_t encrypted[kMaxDatagram];
                    const size_t encryptedLen = encryptDatagram(encrypted, d, t.txKey);
                    if (!encryptedLen) {
                        statSendFailures.fetch_add(1, std::memory_order_relaxed);
                        continue;
                    }
                    if (!sendVideoDatagram(t.sink, sock, {encrypted, encryptedLen})) {
                        statSendFailures.fetch_add(1, std::memory_order_relaxed);
                        // A backpressured TCP queue means this frame cannot complete;
                        // resync from a key frame once the queue drains.
                        requestKeyFrame();
                    }
                }
                // Charge the interval from the scheduled send. Timer overshoot
                // and encryption time already consumed part of that interval.
                nextSendUs = std::max(nowUs(), nextSendUs + intervalUs);
            },
            pf.fecGroupSize);
        if (aborted || sendStop.load(std::memory_order_relaxed) || abortedByGeneration())
            return TransmitResult::Aborted;
        if (!packetized)
            return TransmitResult::Failed;
        lastSentFrame.store(pf.info.frameId + 1, std::memory_order_relaxed);
        const uint64_t doneUs = nowUs();
        lastSendUsAtomic.store(doneUs, std::memory_order_relaxed);
        statCaptureToSentUs.fetch_add(doneUs - pf.info.captureTsUs, std::memory_order_relaxed);
        return TransmitResult::Completed;
    }

    void captureAndSubmit() {
        // Never wait for the encoder: submit frames as they are captured and
        // collect finished packets in between, at most 1 ms after they are ready.
        const bool busy = encoder->inFlight() > 0;
        if (nowUs() + 1000 < nextCaptureUs) {
            sleepMs(1);
            return;
        }
        bool waitForDelta = false;
        DeltaGate gate;
        if (!keyRequestReady(nowUs())) {
            gate = deltaGate();
            waitForDelta = !gate.canEncode;
        }
        if (waitForDelta) {
            // The paced sender or the shared pending budget is saturated (for
            // example behind a long key frame or an encoder backpressure
            // window). Leave the desktop capture pending instead of acquiring
            // and dropping it, so the latest image is encoded once the queue
            // drains. Record real elapsed wait duration and its attribution
            // (not loop iterations, which busy polling would distort).
            const uint64_t waitStartUs = nowUs();
            sleepMs(1);
            const uint64_t waitedUs = nowUs() - waitStartUs;
            if (gate.senderBackpressure)
                mediaTotals.senderBackpressureUs += waitedUs;
            if (gate.encoderSaturation)
                mediaTotals.encoderSaturationUs += waitedUs;
            return;
        }
        {
            FramePtr desktop;
            // Capture coalesces updates: however long we were busy, the next
            // acquire returns only the newest desktop image.
            const uint64_t acquireStartUs = nowUs();
            switch (capture->acquire(busy ? 1 : 50, desktop)) {
            case CaptureStatus::Captured: {
                const uint64_t ts = nowUs();
                mediaTotals.acquireUs += ts - acquireStartUs;
                ++mediaTotals.acquireCount;
                // Follow a fixed cadence instead of adding wake-up jitter to
                // every interval. Re-anchor after idle or a missed frame.
                if (ts >= nextCaptureUs + frameIntervalUs)
                    nextCaptureUs = ts;
                nextCaptureUs += frameIntervalUs;
                FramePtr frame = encoder->acquireFrame();
                if (!frame) {
                    // The encoder still holds every texture in its pool. One
                    // dropped desktop image costs a frame; rebuilding would
                    // cost a key frame and a capture restart.
                    desktop.reset();
                    capture->release();
                    detailRefresh.reset();
                    ++mediaTotals.poolMisses;
                    statDrops.fetch_add(1, std::memory_order_relaxed);
                    break;
                }
                const uint64_t convertStartUs = nowUs();
                const bool ok = converter->convert(*desktop, *frame);
                const uint64_t convertEndUs = nowUs();
                mediaTotals.convertUs += convertEndUs - convertStartUs;
                ++mediaTotals.convertCount;
                if (ok) {
                    const auto damage = capture->damageRects();
                    detailRefresh.captured(ts, !damageTracked || !damage.empty());
                    if (damageTracked) {
                        const auto& source = capture->format();
                        lastRoi =
                            makeDesktopRoi(damage, source.width, source.height, encoderCfg.width, encoderCfg.height);
                    }
                }
                desktop.reset();
                capture->release();
                if (!ok || !submitCaptured(*frame, consumeKeyRequest(ts), ts)) {
                    remoteflash::log::error("convert/encode failed, rebuilding the pipeline\n");
                    pipelineReady = false;
                    break;
                }
                lastFrame = std::move(frame);
                break;
            }
            case CaptureStatus::Timeout:
                // Static screen: a key frame request is served from the last image.
                if (keyRequest.pending() && lastFrame && !busy) {
                    // Throttled requests produce nothing here: resubmitting the
                    // same image as a delta frame would be a pointless encode.
                    const uint64_t ts = nowUs();
                    if (consumeKeyRequest(ts)) {
                        detailRefresh.reset();
                        const uint64_t submitStartUs = nowUs();
                        const bool submitted = encoder->submit(*lastFrame, true, ts);
                        mediaTotals.submitUs += nowUs() - submitStartUs;
                        ++mediaTotals.submitCount;
                        if (!submitted)
                            pipelineReady = false;
                    }
                } else if (lastFrame && !busy && !keyRequest.pending() &&
                           canRefreshAtBitrate(targetBitrate, encoderBitrate, bitrateCeiling()) &&
                           lastSentFrame.load() == nextFrameId && !chainBroken()) {
                    const uint64_t ts = nowUs();
                    if (detailRefresh.take(ts, true)) {
                        const uint64_t submitStartUs = nowUs();
                        const bool submitted =
                            roiEnabled
                                ? encoder->submitWithRoi(*lastFrame, false, ts,
                                                         makeStillRoi(lastRoi, encoderCfg.width, encoderCfg.height))
                                : encoder->submit(*lastFrame, false, ts);
                        mediaTotals.submitUs += nowUs() - submitStartUs;
                        ++mediaTotals.submitCount;
                        if (submitted) {
                            nextCaptureUs = ts + frameIntervalUs;
                            detailRefreshTs = ts;
                        } else {
                            pipelineReady = false;
                        }
                    }
                }
                break;
            case CaptureStatus::DeviceLost:
            case CaptureStatus::Error:
                state.captureLost(nowUs());
                pipelineReady = false;
                break;
            }
        }
    }

    bool submitCaptured(Frame& frame, bool forceKey, uint64_t ts) {
        const uint64_t submitStartUs = nowUs();
        const bool submitted =
            roiEnabled ? encoder->submitWithRoi(frame, forceKey, ts, lastRoi) : encoder->submit(frame, forceKey, ts);
        mediaTotals.submitUs += nowUs() - submitStartUs;
        ++mediaTotals.submitCount;
        return submitted;
    }

    void drainEncoder(const std::vector<VideoTarget>& targets) {
        const auto onPacket = [&](std::span<const uint8_t> data, bool key, uint64_t captureTsUs) {
            const uint64_t emittedUs = nowUs();
            if (captureTsUs && emittedUs >= captureTsUs) {
                mediaTotals.encodeLatencyUs += emittedUs - captureTsUs;
                ++mediaTotals.encodeCount;
            }
            const bool stillRefresh = detailRefreshTs && captureTsUs == detailRefreshTs;
            if (stillRefresh) {
                remoteflash::log::info("encoder: still detail refresh encoded (%s, %zu bytes)\n", key ? "key" : "delta",
                                       data.size());
                detailRefreshTs = 0;
            }
            if (key && !data.empty()) {
                detailRefresh.encodedKey(captureTsUs);
                if (policyGeneration)
                    state.encodedKey(policyGeneration);
            }
            sendPacket(data, key, captureTsUs, stillRefresh, targets);
        };
        if (pipelineReady) {
            const uint64_t pollStartUs = nowUs();
            const bool polled = encoder->poll(onPacket);
            mediaTotals.pollUs += nowUs() - pollStartUs;
            ++mediaTotals.pollCount;
            if (!polled)
                pipelineReady = false;
        }
    }

    void printStats() {
        if (const uint64_t now = nowUs(); now - statStartUs >= 1'000'000) {
            const uint64_t captureToSentUs = statCaptureToSentUs.exchange(0, std::memory_order_relaxed);
            const uint64_t sendFailures = statSendFailures.exchange(0, std::memory_order_relaxed);
            const uint64_t drops = statDrops.exchange(0, std::memory_order_relaxed);
            const MediaWorkTotals d = MediaWorkTotals::between(mediaTotals, lastLogTotals);
            lastLogTotals = mediaTotals;
            if (statFrames) {
                const double secs = static_cast<double>(now - statStartUs) / 1e6;
                const double acquireMs =
                    d.acquireCount ? static_cast<double>(d.acquireUs) / 1000.0 / d.acquireCount : 0.0;
                const double convertMs =
                    d.convertCount ? static_cast<double>(d.convertUs) / 1000.0 / d.convertCount : 0.0;
                const double submitMs = d.submitCount ? static_cast<double>(d.submitUs) / 1000.0 / d.submitCount : 0.0;
                const double encodeMs =
                    d.encodeCount ? static_cast<double>(d.encodeLatencyUs) / 1000.0 / d.encodeCount : 0.0;
                const int cap = encodeOverload.fpsCap();
                remoteflash::log::info(
                    "fps %.1f  %.1f Mbps  adapt %.1f Mbps @ %d fps  capture %.2f ms  convert %.2f ms  submit %.2f ms  "
                    "encode %.2f ms  capture->sent %.2f ms  in-flight %d  pool miss %llu  sender_bp_ms %.1f  "
                    "encoder_sat_ms %.1f  overload %s cap %d  send failures %llu  drop %llu  rtx %llu unk %llu  "
                    "inp mov/btn/key %llu/%llu/%llu\n",
                    static_cast<double>(statFrames) / secs, static_cast<double>(statBytes) * 8 / 1e6 / secs,
                    static_cast<double>(targetBitrate) / 1e6, targetFps, acquireMs, convertMs, submitMs, encodeMs,
                    static_cast<double>(captureToSentUs) / 1000.0 / static_cast<double>(statFrames),
                    encoder->inFlight(), static_cast<unsigned long long>(d.poolMisses),
                    static_cast<double>(d.senderBackpressureUs) / 1000.0,
                    static_cast<double>(d.encoderSaturationUs) / 1000.0, encodeOverload.overloaded() ? "on" : "off",
                    cap, static_cast<unsigned long long>(sendFailures), static_cast<unsigned long long>(drops),
                    static_cast<unsigned long long>(store.retransmits.exchange(0)),
                    static_cast<unsigned long long>(store.nacksUnknownFrame.exchange(0)),
                    static_cast<unsigned long long>(g_inpMoves.exchange(0)),
                    static_cast<unsigned long long>(g_inpButtons.exchange(0)),
                    static_cast<unsigned long long>(g_inpKeys.exchange(0)));
            }
            statFrames = statBytes = 0;
            statStartUs = now;
        }
    }
};

}  // namespace

int main(int argc, char** argv) {
    Options opt;
    if (!parseArgs(argc, argv, opt)) {
        remoteflash::log::error(
            "usage: remoteflash_host [--port N] [--fps N] [--bitrate Mbps] [--codec hevc|h264|av1|vp9] [--monitor N] "
            "[--password xxxxxx] [--permanent-password pw] [--temp-password-mode after-use|daily] [--id 9digits] "
            "[--relay host[:port]] [--relay-key key] [--account-cert file] [--state-dir dir] [--force-relay] "
            "[--server-mode direct-ip|forward|enterprise] [--issuer-key hex] [--deployment-id id] "
            "[--no-adaptive] [--no-harden-state] [--service-sas]\n"
            "       remoteflash_host --init-identity [--state-dir dir] [--no-harden-state]\n");
        return 2;
    }
    std::setvbuf(stdout, nullptr, _IONBF, 0);
    std::filesystem::path logDir;
    if (!opt.stateDir.empty()) {
        // Service mode: persistent state lives in a machine-wide directory the
        // service has already restricted to SYSTEM + Administrators. The host
        // runs as SYSTEM, so it must not rely on a per-user %APPDATA%.
        remoteflash::state::setDir(opt.stateDir);
        if (!opt.noHardenState)
            remoteflash::state::hardenAcl(remoteflash::state::dir());
        logDir = std::filesystem::path(opt.stateDir) / "logs";
    }
    if (opt.initIdentity) {
        const auto directory = remoteflash::state::dir();
        remoteflash::state::restrictToOwner(directory);
        HostIdentity identity;
        const bool ok = cryptoInit() && loadOrCreateIdentityKey(identity.pk, identity.sk);
        remoteflash::state::restrictToOwner(directory);
        return ok ? 0 : 1;
    }
    remoteflash::log::initWithRetention("host", logDir, 31);
    input_backend::setSecureAttentionRelay(opt.serviceSas);
#ifdef RF_OS_WINDOWS
    remoteflash::log::info("secure attention: %s\n",
                           input_backend::secureAttentionAvailable() ? "available" : "unavailable");
#endif
#ifndef RF_OS_WINDOWS
    // After log::init so the logs directory it creates is covered too.
    remoteflash::state::restrictToOwner(remoteflash::state::dir());
#endif
    remoteflash::host_platform::initProcess(g_shared.run);

    if (!cryptoInit()) {
        remoteflash::log::error("libsodium initialization failed\n");
        return 1;
    }
    Passwords passwords;
    const bool passwordless = opt.serverMode == "enterprise";
    if (!passwordless) {
        passwords.init(opt.password);
        if (opt.tempPasswordOverride == "after-use")
            passwords.setTempPasswordMode(Passwords::TempPasswordMode::AfterUse);
        else if (opt.tempPasswordOverride == "daily")
            passwords.setTempPasswordMode(Passwords::TempPasswordMode::Daily);
        passwords.setPermanent(opt.permanentPassword);
        for (const auto& p : passwords.validPasswords()) {
            if (p.isTemp) {
                remoteflash::log::consoleOnly("access password: %s", p.value.c_str());
                remoteflash::log::event("password", p.value.c_str());
            }
        }
    }
    // The control center talks to us over stdin: "rotate" hands out a fresh
    // temporary password, "permanent <password>" sets or clears the permanent
    // one live, and "tempmode after-use|daily" switches the expiration policy.
    std::jthread stdinThread([&passwords, passwordless](std::stop_token stop) {
        if (!remoteflash::host_platform::stdinIsPipe())
            return;
        auto handleLine = [&passwords, passwordless](std::string line) {
            if (!line.empty() && line.back() == '\r')
                line.pop_back();
            if (line == "quit") {
                g_shared.run = false;
            } else if (line.starts_with("disconnect ")) {
                uint64_t id = 0;
                const auto end = line.data() + line.size();
                const auto [ptr, error] = std::from_chars(line.data() + 11, end, id);
                if (error == std::errc{} && ptr == end && id) {
                    std::lock_guard lk(g_shared.disconnectMutex);
                    auto& requests = g_shared.disconnectRequests;
                    if (requests.size() < 32)
                        requests.push_back(id);
                }
            } else if (line.starts_with("permission ")) {
                remoteflash::service::HostPermissionCommand request;
                if (remoteflash::service::parsePermissionCommand(line, request)) {
                    std::lock_guard lk(g_shared.permissionMutex);
                    auto& requests = g_shared.permissionRequests;
                    // Absolute per-group commands are idempotent: under a burst
                    // keep the newest commands (and thus the final states) rather
                    // than dropping them behind an old backlog.
                    if (requests.size() >= 64)
                        requests.erase(requests.begin());
                    requests.push_back(request);
                }
            } else if (passwordless) {
                return;
            } else if (line == "rotate") {
                if (const std::string rotated = passwords.rotateTemp(); !rotated.empty()) {
                    remoteflash::log::consoleOnly("access password: %s", rotated.c_str());
                    remoteflash::log::event("password", rotated.c_str());
                }
            } else if (line.rfind("permanent ", 0) == 0) {
                passwords.setPermanent(line.substr(10));
            } else if (line == "permanent") {
                passwords.setPermanent("");
            } else if (line == "tempmode after-use" || line == "tempmode daily") {
                const auto mode = line == "tempmode daily" ? Passwords::TempPasswordMode::Daily
                                                           : Passwords::TempPasswordMode::AfterUse;
                passwords.setTempPasswordMode(mode);
                remoteflash::log::info("temporary password mode: %s\n",
                                       mode == Passwords::TempPasswordMode::Daily ? "daily" : "after-use");
            }
        };
        std::string pending;
        while (!stop.stop_requested() && g_shared.run) {
            char buffer[512];
            const int count = remoteflash::host_platform::readStdin(buffer, sizeof(buffer), 10);
            if (count < 0)
                break;
            if (count == 0)
                continue;
            service::consumeLines(pending, {buffer, static_cast<size_t>(count)}, handleLine);
        }
        g_shared.run = false;  // parent-owned stdin closed: the owner died
    });

    std::string deviceId = opt.id;
    if (deviceId.empty()) {
        // An account-enrolled device carries the control-plane assigned id in
        // account.id; it must win over a locally generated id.
        std::ifstream idFile(remoteflash::state::file("account.id"));
        std::string accountId;
        if (idFile && std::getline(idFile, accountId)) {
            while (!accountId.empty() && (accountId.back() == '\r' || accountId.back() == '\n'))
                accountId.pop_back();
            if (accountId.size() == remoteflash::relay::kIdSize && remoteflash::relay::validId(accountId.c_str()))
                deviceId = accountId;
        }
    }
    if (deviceId.empty())
        deviceId = loadOrCreateDeviceId();
    remoteflash::log::info("device id: %s\n", deviceId.c_str());
    remoteflash::log::event("device-id", deviceId.c_str());

    HostIdentity identity;
    identity.valid = loadOrCreateIdentityKey(identity.pk, identity.sk);
    if (!identity.valid) {
        // Both modes authenticate the host to the client now: relay mode through
        // the master, direct mode through the fingerprint the client pins on
        // first contact. Without a key neither can complete.
        remoteflash::log::error("a persistent host identity key is required for handshake authentication\n");
        return 1;
    }
    // The control center shows this so a direct-mode client can compare the
    // fingerprint it is about to pin.
    remoteflash::log::event("host-fingerprint",
                            remoteflash::hexKey(identity.pk, remoteflash::kIdentityPublicKeySize).c_str());

    std::vector<uint8_t> accountCert;
    std::optional<GrantBinding> managed;
    std::string certPath = opt.accountCert.empty() ? remoteflash::state::file("account.cert") : opt.accountCert;
    if (!certPath.empty() && opt.serverMode == "enterprise") {
        std::ifstream in(certPath, std::ios::binary);
        accountCert.assign(std::istreambuf_iterator<char>(in), std::istreambuf_iterator<char>());
        if (accountCert.empty() && !std::filesystem::exists(certPath)) {
            accountCert.clear();  // no enrollment yet
        } else {
            remoteflash::relay::DeviceCertFields cert;
            if (accountCert.size() != remoteflash::relay::kDeviceCertSize ||
                !remoteflash::relay::decodeDeviceCert(accountCert.data(), accountCert.size(), cert)) {
                remoteflash::log::error("account certificate %s is malformed\n", certPath.c_str());
                return 1;
            }
            if (std::memcmp(cert.deviceId, deviceId.data(), remoteflash::relay::kIdSize) != 0) {
                remoteflash::log::error("account certificate is for device %.*s, not %s\n",
                                        static_cast<int>(remoteflash::relay::kIdSize), cert.deviceId, deviceId.c_str());
                return 1;
            }
            if (!identity.valid || std::memcmp(cert.hostKey, identity.pk, sizeof(cert.hostKey)) != 0) {
                remoteflash::log::error("account certificate is bound to a different host identity\n");
                return 1;
            }
            if (opt.serverMode == "enterprise") {
                std::array<uint8_t, crypto_sign_PUBLICKEYBYTES> issuer{};
                const auto now = remoteflash::relay::authNowSec();
                if (sodium_hex2bin(issuer.data(), issuer.size(), opt.issuerKey.data(), opt.issuerKey.size(), nullptr,
                                   nullptr, nullptr) != 0 ||
                    cert.issuedAt > now || cert.notAfter <= now ||
                    crypto_sign_verify_detached(accountCert.data() + remoteflash::relay::kDeviceCertSignedSize,
                                                accountCert.data(), remoteflash::relay::kDeviceCertSignedSize,
                                                issuer.data()) != 0) {
                    remoteflash::log::error("enterprise certificate is expired or has an unrecognized issuer\n");
                    return 1;
                }
                managed.emplace();
                managed->issuerKey = issuer;
                managed->deployment =
                    grantHash({reinterpret_cast<const uint8_t*>(opt.deploymentId.data()), opt.deploymentId.size()});
                std::copy_n(cert.tenantId, managed->organization.size(), managed->organization.begin());
                std::copy_n(cert.deviceId, managed->device.size(), managed->device.begin());
                managed->host = grantHash(identity.pk);
            }
        }
    }
    if (opt.serverMode == "enterprise" && accountCert.empty()) {
        remoteflash::log::error("enterprise sharing requires an enrolled device certificate\n");
        return 1;
    }

    auto media = createMediaBackend();
    if (!media.capture->initialize({opt.monitor}))
        return 1;
    const CaptureFormat format = media.capture->format();
    const int hostMaxFps = opt.fps > 0 ? opt.fps : (format.refreshHz > 0 ? format.refreshHz : 60);
    const EncoderCaps encoderCaps = probeEncoderCaps(format.vendorId);
    MediaInfoMsg mediaInfo;
    mediaInfo.codecCaps = encoderCaps.codecs;
    mediaInfo.chromaCaps = kChromaCapYuv420 | (encoderCaps.chroma444 ? kChromaCapYuv444 : 0) |
                           (encoderCaps.chromaGray ? kChromaCapGray : 0);
    mediaInfo.maxFps = static_cast<uint16_t>(std::min(hostMaxFps, 1000));
    mediaInfo.maxBitrateMbps = static_cast<uint16_t>(std::min(opt.bitrateMbps, 65535));
    mediaInfo.maxVideoKbps = static_cast<uint32_t>(opt.bitrateMbps) * 1000;
    remoteflash::log::info("capturing %s (%dx%d @ %d Hz)\n", format.description.c_str(), format.width, format.height,
                           format.refreshHz);
    remoteflash::log::info(
        "encoder caps: %s%s%s%s, 444 %s, gray %s\n", (encoderCaps.codecs & kCodecCapH264) ? "h264 " : "",
        (encoderCaps.codecs & kCodecCapHevc) ? "hevc " : "", (encoderCaps.codecs & kCodecCapAv1) ? "av1 " : "",
        (encoderCaps.codecs & kCodecCapVp9) ? "vp9 " : "", encoderCaps.chroma444 ? "yes" : "no",
        encoderCaps.chromaGray ? "yes" : "no");
    remoteflash::log::event("state", "capturing");

    UvSocket sock;

    std::optional<Endpoint> relayEp;
    if (!opt.relay.empty()) {
        std::string relayHost = opt.relay;
        uint16_t relayPort =
            opt.serverMode == "forward" ? remoteflash::relay::kDefaultForwarderPort : remoteflash::relay::kDefaultPort;
        if (const auto colon = relayHost.rfind(':'); colon != std::string::npos) {
            relayPort = static_cast<uint16_t>(std::atoi(relayHost.c_str() + colon + 1));
            relayHost.resize(colon);
        }
        relayEp = Endpoint::resolve(relayHost, relayPort);
        if (!relayEp) {
            remoteflash::log::error("cannot resolve rendezvous server %s\n", opt.relay.c_str());
            return 1;
        }
        remoteflash::log::info("registering with rendezvous server %s every 10s\n", relayEp->toString().c_str());
        remoteflash::log::event("relay", "registering");
    }

    ClientState state;
    {
        std::lock_guard lk(state.m);
#ifdef REMOTEFLASH_VERSION
        state.hostInfo.version = REMOTEFLASH_VERSION;
#endif
        state.hostInfo.capture = media.capture->captureMethod();
        state.hostInfo.hostIp = Endpoint::localIpFor(relayEp.value_or(Endpoint{}));
        state.hostInfoRev = 1;
        state.currentMonitor.known = true;
        state.currentMonitor.index = opt.monitor;
        state.currentMonitor.name = format.monitorName.empty() ? format.description : format.monitorName;
#ifdef RF_OS_WINDOWS
        state.currentMonitor.monitorId = format.monitorId;
#endif
    }
    SendStore store;
    ClipboardState clipState;
    std::thread clipThread(clipboardThread, std::ref(clipState));
    // A fresh session id per run tells the client that frame ids restarted.
    const uint16_t session = static_cast<uint16_t>(nowUs() | 1);
    const DisplayBounds monitorRect = media.capture->format().bounds;
    std::thread net(networkThread, std::ref(sock), static_cast<uint16_t>(opt.port), std::ref(state), std::ref(store),
                    session, monitorRect, std::ref(passwords), relayEp, deviceId, opt.forceRelay, std::ref(clipState),
                    std::cref(identity), opt.relayKey, std::move(accountCert), mediaInfo, managed);

    HostPipeline pipeline(opt, std::move(media.capture), std::move(media.converter), std::move(media.encoder), sock,
                          state, store, session, encoderCaps, hostMaxFps);
    pipeline.run();

    pipeline.lastFrame.reset();
    g_shared.run = false;
    net.join();
    clipThread.join();
    remoteflash::host_platform::shutdownProcess();
    return 0;
}
