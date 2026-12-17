#include "mediacodec_decoder.h"

#include <android/log.h>
#include <cstring>

#define LOG_TAG "rf_decode"
#define LOGE(...) __android_log_print(ANDROID_LOG_ERROR, LOG_TAG, __VA_ARGS__)
#define LOGW(...) __android_log_print(ANDROID_LOG_WARN, LOG_TAG, __VA_ARGS__)

namespace remoteflash {

bool MediaCodecDecoder::init(Codec codec, sps::Dimensions size, ANativeWindow* window) {
    close();
    const char* mime = nullptr;
    switch (codec) {
    case Codec::H264: mime = "video/avc"; break;
    case Codec::Hevc: mime = "video/hevc"; break;
    case Codec::Av1: mime = "video/av01"; break;
    case Codec::Vp9: mime = "video/vp09"; break;
    }
    if (!mime) {
        LOGE("unsupported codec %d", static_cast<int>(codec));
        return false;
    }
    codec_ = AMediaCodec_createDecoderByType(mime);
    if (!codec_) {
        LOGE("no decoder for %s", mime);
        return false;
    }
    AMediaFormat* format = AMediaFormat_new();
    AMediaFormat_setString(format, AMEDIAFORMAT_KEY_MIME, mime);
    AMediaFormat_setInt32(format, AMEDIAFORMAT_KEY_WIDTH, size.width);
    AMediaFormat_setInt32(format, AMEDIAFORMAT_KEY_HEIGHT, size.height);
    // Low-latency decode is the whole point of this application.
    // NOTE: this flag was removed once as a discrimination test on the
    // emulator; the green-shift artifact persisted without it, and desktop
    // client verification proved the stream carries correct chroma - the
    // artifact is the emulator software codec under arm64 translation,
    // not this pipeline. Reconfirm colors on real hardware.
    AMediaFormat_setInt32(format, "low-latency", 1);
    const media_status_t st = AMediaCodec_configure(codec_, format, window, nullptr, 0);
    AMediaFormat_delete(format);
    if (st != AMEDIA_OK) {
        LOGE("configure failed: %d", st);
        close();
        return false;
    }
    if (AMediaCodec_start(codec_) != AMEDIA_OK) {
        LOGE("start failed");
        close();
        return false;
    }
    codecType_ = codec;
    configuredSize_ = size;
    width_ = height_ = 0;
    pending_ = 0;
    return true;
}

void MediaCodecDecoder::close() {
    if (codec_) {
        AMediaCodec_stop(codec_);
        AMediaCodec_delete(codec_);
        codec_ = nullptr;
    }
    configuredSize_ = {};
    width_ = height_ = 0;
    pending_ = 0;
}

MediaCodecDecoder::FeedResult MediaCodecDecoder::decode(const CompleteFrame& in,
                                                        const std::function<void(uint64_t)>& onOutput) {
    if (!codec_ || in.data.empty())
        return FeedResult::Fatal;

    // Feed the whole frame as one input buffer. A backed-up codec means the
    // decoder is slower than the stream; the frame is dropped (breaking the
    // reference chain, so the caller resyncs on the next key frame) rather
    // than queued, because queueing would trade correctness for latency.
    // The codec stays as-is: resetting it here would discard all in-flight
    // state and guarantee the same timeout on the very next frame, which is
    // exactly the reset loop this design avoids.
    const ssize_t idx = AMediaCodec_dequeueInputBuffer(codec_, 3000);
    if (idx == AMEDIACODEC_INFO_TRY_AGAIN_LATER)
        return FeedResult::Behind;
    if (idx < 0) {
        LOGE("dequeueInputBuffer failed: %zd", idx);
        return FeedResult::Fatal;
    }
    size_t cap = 0;
    uint8_t* buf = AMediaCodec_getInputBuffer(codec_, static_cast<size_t>(idx), &cap);
    if (!buf || cap < in.data.size()) {
        LOGE("input buffer too small: %zu < %zu", cap, in.data.size());
        return FeedResult::Fatal;
    }
    std::memcpy(buf, in.data.data(), in.data.size());
    const media_status_t st = AMediaCodec_queueInputBuffer(codec_, static_cast<size_t>(idx), 0, in.data.size(),
                                                           static_cast<int64_t>(in.captureTsUs), 0);
    if (st != AMEDIA_OK) {
        LOGE("queueInputBuffer failed: %d", st);
        return FeedResult::Fatal;
    }
    ++pending_;
    if (!drain(onOutput))
        return FeedResult::Fatal;
    return FeedResult::Fed;
}

bool MediaCodecDecoder::drain(const std::function<void(uint64_t)>& onOutput) {
    for (;;) {
        AMediaCodecBufferInfo info;
        const ssize_t out = AMediaCodec_dequeueOutputBuffer(codec_, &info, 0);
        if (out == AMEDIACODEC_INFO_TRY_AGAIN_LATER)
            return true;
        if (out == AMEDIACODEC_INFO_OUTPUT_FORMAT_CHANGED) {
            AMediaFormat* fmt = AMediaCodec_getOutputFormat(codec_);
            if (fmt) {
                AMediaFormat_getInt32(fmt, AMEDIAFORMAT_KEY_WIDTH, &width_);
                AMediaFormat_getInt32(fmt, AMEDIAFORMAT_KEY_HEIGHT, &height_);
                AMediaFormat_delete(fmt);
            }
            continue;
        }
        if (out < 0) {
            LOGE("dequeueOutputBuffer failed: %zd", out);
            return false;
        }  // other transient infos (e.g. output buffers changed)
        // Rendering to the configured surface: no buffer data ever leaves
        // the GPU. The timestamp round-trips the capture clock.
        AMediaCodec_releaseOutputBuffer(codec_, static_cast<size_t>(out), true);
        if (pending_ > 0)
            --pending_;
        if (onOutput)
            onOutput(static_cast<uint64_t>(info.presentationTimeUs));
    }
}

}  // namespace remoteflash
