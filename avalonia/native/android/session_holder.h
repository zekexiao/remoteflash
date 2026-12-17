// Shared session holder for the Avalonia Android head. One holder per
// connection: the session runs its own libuv network thread, the decode loop
// here feeds reassembled frames into MediaCodec configured onto the
// ANativeWindow - compressed bytes in, pixels on screen, nothing ever copied
// through the CPU.
//
// The JNI shim in rf_ffi.cpp supplies the surface.
#pragma once

#include <android/log.h>
#include <android/native_window.h>

#include <atomic>
#include <deque>
#include <mutex>
#include <thread>
#include <utility>

#include "decode_loop.h"
#include "mediacodec_decoder.h"
#include "remoteflash/clock.h"
#include "rf_ffi_session.h"

#define RF_LOG_TAG "rf_ffi"
#define RF_LOGI(...) __android_log_print(ANDROID_LOG_INFO, RF_LOG_TAG, __VA_ARGS__)

struct __attribute__((visibility("hidden"))) SessionHolder final : FfiSession {
    std::thread decodeThread;
    std::atomic<bool> decodeRun{false};
    std::mutex windowMutex;
    ANativeWindow* window = nullptr;  // reference held; null when no surface
    uint64_t windowGen = 0;           // guarded by windowMutex; bumped on every setWindow

    ~SessionHolder() override {
        stopDecode();
        client.stop();
        setWindow(nullptr);
    }

    void onStarted() override { startDecode(); }
    void onStopping() override { stopDecode(); }
    void setAndroidSurface(void* jniEnv, void* surface) override;

    void decodeLoop() {
        remoteflash::MediaCodecDecoder decoder;
        ANativeWindow* own = nullptr;  // this thread's own reference to the current surface
        uint64_t seenGen = 0;
        auto& stats = client.stats;
        bool awaitingKey = false;  // reference chain broken; skip until key frame
        uint64_t lastFeedUs = 0;
        std::deque<std::pair<uint64_t, uint64_t>> feedTimes;  // captureTsUs, feedUs

        auto onOutput = [&](uint64_t captureTsUs) {
            const uint64_t t1 = remoteflash::nowUs();
            ++stats.framesDecoded;
            while (!feedTimes.empty()) {
                const auto front = feedTimes.front();
                feedTimes.pop_front();
                if (front.first == captureTsUs) {
                    stats.decodeTimeUs += t1 - front.second;
                    break;
                }
            }
            const uint64_t latencyUs = remoteflash::recordDecodedLatency(client, t1, captureTsUs);
            ++stats.framesRendered;  // released to the surface == rendered here
            stats.renderLatencyUs += latencyUs;
        };

        while (decodeRun) {
            // Surface ownership: the decode thread holds its own reference,
            // so a surface swap on the UI thread cannot yank the window the
            // codec is configured onto. The generation counter - not the
            // pointer - decides, because a recreated surface may reuse the
            // same address.
            ANativeWindow* fresh = nullptr;
            bool changed = false;
            {
                std::lock_guard lk(windowMutex);
                if (windowGen != seenGen) {
                    seenGen = windowGen;
                    fresh = window;
                    if (fresh)
                        ANativeWindow_acquire(fresh);
                    changed = true;
                }
            }
            if (changed) {
                decoder.close();
                feedTimes.clear();
                awaitingKey = false;
                if (own)
                    ANativeWindow_release(own);
                own = fresh;
            }

            // While output is still owed, poll briefly and drain: the last
            // frame of a static screen must not wait for the next input.
            const uint64_t now = remoteflash::nowUs();
            const int timeoutMs = decoder.ready() && decoder.pending() > 0 && (now - lastFeedUs) < 200'000 ? 2 : 50;
            remoteflash::CompleteFrame in;
            if (!client.popCompressedFrame(in, timeoutMs)) {
                if (decoder.ready()) {
                    decoder.drain(onOutput);
                    if (decoder.width() > 0) {
                        stats.videoWidth = decoder.width();
                        stats.videoHeight = decoder.height();
                    }
                }
                continue;
            }

            if (!own)
                continue;  // no surface yet; the stream restarts on a key frame

            const auto size =
                in.type == remoteflash::FrameType::Key ? remoteflash::sps::dimensions(in.codec, in.data) : std::nullopt;
            if (!decoder.ready() || decoder.codec() != in.codec || (size && *size != decoder.configuredSize())) {
                if (!size || !decoder.init(in.codec, *size, own)) {
                    client.requestKeyFrame();
                    continue;
                }
                feedTimes.clear();
                awaitingKey = false;
                client.setDecoderInfo("MediaCodec", remoteflash::codecDisplayName(in.codec));
                RF_LOGI("decoder initialized for codec %d at %dx%d", static_cast<int>(in.codec), size->width,
                        size->height);
            }

            if (awaitingKey && in.type != remoteflash::FrameType::Key)
                continue;

            const auto result = decoder.decode(in, onOutput);
            using FeedResult = remoteflash::MediaCodecDecoder::FeedResult;
            if (result == FeedResult::Fatal) {
                decoder.close();
                feedTimes.clear();
                awaitingKey = false;
                client.requestKeyFrame();
                continue;
            }
            if (result == FeedResult::Behind) {
                // Decoder is slower than the stream. Dropping broke the
                // reference chain, so skip everything until a key frame -
                // but leave the codec alone: what is already inside still
                // decodes and displays, and a reset would only guarantee the
                // same starvation on the next frame.
                if (!awaitingKey || in.type == remoteflash::FrameType::Key)
                    client.requestKeyFrame();
                awaitingKey = true;
                continue;
            }
            awaitingKey = false;
            lastFeedUs = remoteflash::nowUs();
            feedTimes.push_back({in.captureTsUs, lastFeedUs});
            while (feedTimes.size() > 64)
                feedTimes.pop_front();
            if (decoder.width() > 0) {
                stats.videoWidth = decoder.width();
                stats.videoHeight = decoder.height();
            }
        }
        decoder.close();
        if (own)
            ANativeWindow_release(own);
    }

    void startDecode() {
        stopDecode();
        decodeRun = true;
        decodeThread = std::thread(&SessionHolder::decodeLoop, this);
    }

    void stopDecode() {
        if (!decodeRun.exchange(false))
            return;
        if (decodeThread.joinable())
            decodeThread.join();
    }

    void setWindow(ANativeWindow* win) {
        std::lock_guard lk(windowMutex);
        if (window)
            ANativeWindow_release(window);
        window = win;
        ++windowGen;
    }
};
