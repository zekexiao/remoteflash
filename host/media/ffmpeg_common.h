#pragma once

#include <algorithm>
#include <memory>
#include <utility>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/opt.h>
}

#include "media.h"
#include "remoteflash/log.h"
#include "remoteflash/os.h"

namespace remoteflash::media::ffmpeg {

inline void logAvError(const char* what, int err) {
    char buf[AV_ERROR_MAX_STRING_SIZE] = {};
    av_strerror(err, buf, sizeof(buf));
    remoteflash::log::error("encoder: %s: %s\n", what, buf);
}

class Frame final : public media::Frame {
public:
    Frame() = default;
    ~Frame() override { av_frame_free(&frame_); }
    Frame(const Frame&) = delete;
    Frame& operator=(const Frame&) = delete;

    AVFrame* get() const { return frame_; }
    void* nativeHandle() noexcept override {
#ifdef RF_OS_WINDOWS
        return frame_ && frame_->hw_frames_ctx ? frame_->data[0] : nullptr;
#else
        return frame_;
#endif
    }
    bool cpuPlanes(PlaneView* planes, int count) noexcept override {
        if (!frame_ || frame_->hw_frames_ctx)
            return false;
        for (int i = 0; i < count && i < AV_NUM_DATA_POINTERS; ++i)
            planes[i] = {frame_->data[i], frame_->linesize[i]};
        return true;
    }

private:
    AVFrame* frame_ = av_frame_alloc();
};

inline FramePtr acquireCpuFrame(AVPixelFormat format, int width, int height) {
    auto frame = std::make_unique<Frame>();
    AVFrame* f = frame->get();
    if (!f)
        return {};
    f->format = format;
    f->width = width;
    f->height = height;
    if (av_frame_get_buffer(f, 0) < 0)
        return {};
    return frame;
}

inline void configureBitrate(AVCodecContext* ctx, int64_t bitrate, int fps) {
    ctx->bit_rate = bitrate;
    ctx->rc_max_rate = bitrate;
    ctx->rc_buffer_size = static_cast<int>(bitrate * 2 / std::max(1, fps));
}

inline void configureVideo(AVCodecContext* ctx, const EncoderConfig& cfg, AVPixelFormat format, int gop) {
    ctx->width = cfg.width;
    ctx->height = cfg.height;
    ctx->time_base = {1, cfg.fps};
    ctx->framerate = {cfg.fps, 1};
    ctx->pix_fmt = format;
    configureBitrate(ctx, cfg.bitrate, cfg.fps);
    ctx->gop_size = ctx->keyint_min = gop;
    ctx->max_b_frames = 0;
    ctx->flags |= AV_CODEC_FLAG_LOW_DELAY;
    ctx->color_range = AVCOL_RANGE_MPEG;
    ctx->colorspace = AVCOL_SPC_BT709;
    ctx->color_primaries = AVCOL_PRI_BT709;
    ctx->color_trc = AVCOL_TRC_BT709;
}

inline void configureNvenc(void* p) {
    av_opt_set(p, "preset", "p1", 0);
    av_opt_set(p, "tune", "ull", 0);
    av_opt_set(p, "rc", "cbr", 0);
    av_opt_set(p, "zerolatency", "1", 0);
    av_opt_set(p, "delay", "0", 0);
    av_opt_set(p, "forced-idr", "1", 0);
}

// Low-latency options shared by the software AV1 (libaom) and VP9 (libvpx)
// encoders on Windows and Linux and by the codec regression test.
inline void configureSoftwareEncoder(void* p, Codec codec) {
    if (codec == Codec::Av1) {
        av_opt_set(p, "usage", "realtime", 0);
        av_opt_set_int(p, "cpu-used", 8, 0);
        av_opt_set_int(p, "row-mt", 1, 0);
        av_opt_set_int(p, "lag-in-frames", 0, 0);
    } else if (codec == Codec::Vp9) {
        av_opt_set(p, "deadline", "realtime", 0);
        av_opt_set_int(p, "cpu-used", 8, 0);
        av_opt_set_int(p, "row-mt", 1, 0);
        av_opt_set_int(p, "lag-in-frames", 0, 0);
        av_opt_set_int(p, "error-resilient", 1, 0);
    }
}

inline void setFrameTiming(AVFrame* frame, int64_t pts, bool forceKey) {
    frame->pts = pts;
    frame->pict_type = forceKey ? AV_PICTURE_TYPE_I : AV_PICTURE_TYPE_NONE;
#ifdef AV_FRAME_FLAG_KEY
    if (forceKey)
        frame->flags |= AV_FRAME_FLAG_KEY;
    else
        frame->flags &= ~AV_FRAME_FLAG_KEY;
#else
    frame->key_frame = forceKey ? 1 : 0;
#endif
}

template <typename Emit>
bool drain(AVCodecContext* ctx, AVPacket* pkt, Emit emit) {
    for (;;) {
        const int err = avcodec_receive_packet(ctx, pkt);
        if (err == AVERROR(EAGAIN) || err == AVERROR_EOF)
            return true;
        if (err < 0) {
            logAvError("receive_packet", err);
            return false;
        }
        emit(std::span<const uint8_t>{pkt->data, static_cast<size_t>(pkt->size)}, (pkt->flags & AV_PKT_FLAG_KEY) != 0,
             pkt->pts);
        av_packet_unref(pkt);
    }
}

}  // namespace remoteflash::media::ffmpeg
