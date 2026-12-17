#include "ffmpeg_encoder.h"

#include <algorithm>
#include <climits>
#include <string_view>
#include <utility>
#include <vector>

#include <d3d11.h>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/frame.h>
#include <libavutil/hwcontext.h>
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/opt.h>
}

#include "dxgi_frame_source.h"
#include "ffmpeg_common.h"
#include "remoteflash/clock.h"
#include "remoteflash/log.h"

namespace remoteflash::media::windows {

using ffmpeg::logAvError;

namespace {

constexpr unsigned kVendorAmd = 0x1002;
constexpr unsigned kVendorNvidia = 0x10DE;

// Encoders with a NULL list do not declare a restriction; let avcodec_open2
// have the final word.
bool acceptsPixelFormat(const AVCodec* codec, AVPixelFormat format) {
    if (!codec->pix_fmts)
        return true;
    for (const AVPixelFormat* p = codec->pix_fmts; *p != AV_PIX_FMT_NONE; ++p)
        if (*p == format)
            return true;
    return false;
}

}  // namespace

FfmpegEncoder::~FfmpegEncoder() {
    close();
}

void FfmpegEncoder::close() {
    avcodec_free_context(&ctx_);
    av_packet_free(&pkt_);
    av_buffer_unref(&hwFrames_);
    av_buffer_unref(&hwDevice_);
    pts_ = 0;
    timestampHead_ = 0;
    timestampCount_ = 0;
    warnedTimestampMismatch_ = false;
    cpuFrames_ = false;
    cpuFormat_ = AV_PIX_FMT_YUV420P;
    width_ = height_ = 0;
}

namespace {

struct EncoderCandidate {
    const char* name;
    bool software;  // CPU YUV420P/YUV444P frames instead of D3D11 textures
};

std::vector<EncoderCandidate> candidatesFor(Codec codec, unsigned vendorId, ChromaMode chroma) {
    std::vector<EncoderCandidate> out;
    if (isLegacyCodec(codec)) {
        const bool hevc = codec == Codec::Hevc;
        const bool software = chroma == ChromaMode::Yuv444;
        if (vendorId == kVendorAmd)
            out.push_back({hevc ? "hevc_amf" : "h264_amf", software});
        else if (vendorId == kVendorNvidia)
            out.push_back({hevc ? "hevc_nvenc" : "h264_nvenc", software});
        else {
            out.push_back({hevc ? "hevc_amf" : "h264_amf", software});
            out.push_back({hevc ? "hevc_nvenc" : "h264_nvenc", software});
        }
        return out;
    }
    // AV1/VP9 are 8-bit 4:2:0 first (including neutral-chroma Gray).
    if (chroma == ChromaMode::Yuv444)
        return out;
    if (codec == Codec::Av1) {
        if (vendorId == kVendorAmd)
            out.push_back({"av1_amf", false});
        else if (vendorId == kVendorNvidia)
            out.push_back({"av1_nvenc", false});
        else {
            out.push_back({"av1_amf", false});
            out.push_back({"av1_nvenc", false});
        }
        out.push_back({"libaom-av1", true});
        return out;
    }
    if (codec == Codec::Vp9) {
        // No AMF/NVENC VP9 encoder exists on Windows; libvpx is the portable
        // low-latency software path.
        out.push_back({"libvpx-vp9", true});
    }
    return out;
}

const AVCodec* legacyCodec(Codec codec, unsigned vendorId) {
    const bool hevc = codec == Codec::Hevc;
    if (vendorId == kVendorAmd)
        return avcodec_find_encoder_by_name(hevc ? "hevc_amf" : "h264_amf");
    if (vendorId == kVendorNvidia)
        return avcodec_find_encoder_by_name(hevc ? "hevc_nvenc" : "h264_nvenc");
    const AVCodec* amf = avcodec_find_encoder_by_name(hevc ? "hevc_amf" : "h264_amf");
    return amf ? amf : avcodec_find_encoder_by_name(hevc ? "hevc_nvenc" : "h264_nvenc");
}

bool hasEncoderCandidate(Codec codec, unsigned vendorId) {
    for (const auto& c : candidatesFor(codec, vendorId, ChromaMode::Yuv420))
        if (avcodec_find_encoder_by_name(c.name))
            return true;
    return false;
}

}  // namespace

bool FfmpegEncoder::initialize(const FrameSource& source, const EncoderConfig& config) {
    close();
    const auto* capture = dynamic_cast<const DxgiFrameSource*>(&source);
    ID3D11Device* device = capture ? capture->device() : nullptr;
    if (!device)
        return false;
    width_ = config.width;
    height_ = config.height;

    const auto candidates = candidatesFor(config.codec, config.vendorId, config.chroma);
    if (candidates.empty())
        return false;

    bool hardwareTried = false, hardwareOk = false;
    const auto ensureHardware = [&] {
        if (hardwareTried)
            return hardwareOk;
        hardwareTried = true;
        hwDevice_ = av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA);
        if (!hwDevice_)
            return false;
        auto* d3d = static_cast<AVD3D11VADeviceContext*>(reinterpret_cast<AVHWDeviceContext*>(hwDevice_->data)->hwctx);
        d3d->device = device;
        device->AddRef();
        if (int err = av_hwdevice_ctx_init(hwDevice_); err < 0) {
            logAvError("hwdevice init", err);
            av_buffer_unref(&hwDevice_);
            return false;
        }
        hwFrames_ = av_hwframe_ctx_alloc(hwDevice_);
        if (!hwFrames_) {
            av_buffer_unref(&hwDevice_);
            return false;
        }
        auto* fc = reinterpret_cast<AVHWFramesContext*>(hwFrames_->data);
        fc->format = AV_PIX_FMT_D3D11;
        fc->sw_format = AV_PIX_FMT_NV12;
        fc->width = config.width;
        fc->height = config.height;
        fc->initial_pool_size = 0;  // individual textures, so the video processor can target them
        static_cast<AVD3D11VAFramesContext*>(fc->hwctx)->BindFlags =
            D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        if (int err = av_hwframe_ctx_init(hwFrames_); err < 0) {
            logAvError("hwframes init", err);
            av_buffer_unref(&hwFrames_);
            av_buffer_unref(&hwDevice_);
            return false;
        }
        hardwareOk = true;
        return true;
    };

    for (const auto& candidate : candidates) {
        cpuFrames_ = candidate.software;
        cpuFormat_ = isLegacyCodec(config.codec) && config.chroma == ChromaMode::Yuv444 ? AV_PIX_FMT_YUV444P
                                                                                        : AV_PIX_FMT_YUV420P;
        if (!candidate.software && !ensureHardware()) {
            // Keep trying a software software fallback for AV1/VP9; legacy
            // H.264/HEVC still fails when the hardware path cannot initialize.
            cpuFrames_ = false;
            continue;
        }
        if (open(candidate.name, config)) {
            name_ = candidate.name;
            pkt_ = av_packet_alloc();
            return true;
        }
    }
    return false;
}

bool FfmpegEncoder::open(const char* encoderName, const EncoderConfig& config) {
    const AVCodec* codec = avcodec_find_encoder_by_name(encoderName);
    if (!codec)
        return false;
    if (!isLegacyCodec(config.codec) && config.chroma == ChromaMode::Yuv444)
        return false;
    const AVPixelFormat pixFormat = cpuFrames_ ? cpuFormat_ : AV_PIX_FMT_D3D11;
    if (!acceptsPixelFormat(codec, pixFormat))
        return false;
    avcodec_free_context(&ctx_);
    ctx_ = avcodec_alloc_context3(codec);
    if (!ctx_)
        return false;
    const std::string_view encoder(encoderName);
    const bool amf = encoder.ends_with("_amf");
    const bool nvenc = encoder.ends_with("_nvenc");
    const bool software = encoder.starts_with("lib");

    ffmpeg::configureVideo(ctx_, config, pixFormat, amf || !isLegacyCodec(config.codec) ? INT16_MAX : INT_MAX);
    if (!cpuFrames_) {
        ctx_->sw_pix_fmt = AV_PIX_FMT_NV12;
        ctx_->hw_device_ctx = av_buffer_ref(hwDevice_);
        ctx_->hw_frames_ctx = av_buffer_ref(hwFrames_);
    }

    void* p = ctx_->priv_data;
    if (software) {
        ffmpeg::configureSoftwareEncoder(p, config.codec);
    } else {
        if (cpuFrames_ && isLegacyCodec(config.codec)) {
            // 4:4:4 needs a profile that signals full chroma resolution.
            av_opt_set(p, "profile", config.codec == Codec::Hevc ? "rext" : "high444p", 0);
        }
        if (amf) {
            av_opt_set(p, "usage", "ultralowlatency", 0);
            av_opt_set(p, "quality", "speed", 0);
            av_opt_set(p, "rc", "cbr", 0);
            av_opt_set(p, "forced_idr", "1", 0);
            av_opt_set(p, "header_insertion_mode", "idr", 0);  // HEVC only; ignored by H.264/AV1
            av_opt_set(p, "filler_data", "0", 0);
            av_opt_set(p, "preencode", "0", 0);
            // Frames allowed in the encoder at once before submit() blocks.
            av_opt_set(p, "async_depth", "4", 0);
        } else if (nvenc) {
            ffmpeg::configureNvenc(p);
        }
    }

    if (int err = avcodec_open2(ctx_, codec, nullptr); err < 0) {
        logAvError(encoderName, err);
        avcodec_free_context(&ctx_);
        return false;
    }
    return true;
}

FramePtr FfmpegEncoder::acquireFrame() {
    if (cpuFrames_)
        return ffmpeg::acquireCpuFrame(cpuFormat_, width_, height_);
    auto frame = std::make_unique<ffmpeg::Frame>();
    if (!frame->get() || av_hwframe_get_buffer(hwFrames_, frame->get(), 0) < 0)
        return {};
    return frame;
}

bool FfmpegEncoder::pushTimestamp(int64_t pts, uint64_t captureTsUs) {
    if (timestampCount_ == timestamps_.size()) {
        // The encoder accepted 64 frames without emitting one packet: it is
        // stuck. Failing submit() rebuilds the pipeline, which is the only way
        // out; silently overwriting the oldest timestamp would just lie about
        // capture latency afterwards.
        remoteflash::log::error("encoder: %zu frames in flight, no output; rebuilding\n", timestampCount_);
        return false;
    }
    timestamps_[(timestampHead_ + timestampCount_) % timestamps_.size()] = {pts, captureTsUs};
    ++timestampCount_;
    return true;
}

bool FfmpegEncoder::popTimestamp(int64_t pts, uint64_t& captureTsUs) {
    if (timestampCount_ == 0)
        return false;
    const Timestamp& front = timestamps_[timestampHead_];
    if (front.pts != pts && !warnedTimestampMismatch_) {
        // Out-of-order output means the no-B-frame assumption broke; keep the
        // stream going and use the oldest timestamp rather than dropping it.
        warnedTimestampMismatch_ = true;
        remoteflash::log::warn("encoder: packet pts %lld does not match in-flight %lld\n", static_cast<long long>(pts),
                               static_cast<long long>(front.pts));
    }
    captureTsUs = front.captureTsUs;
    timestampHead_ = (timestampHead_ + 1) % timestamps_.size();
    --timestampCount_;
    return true;
}

bool FfmpegEncoder::submit(Frame& frame, bool forceKey, uint64_t captureTsUs) {
    AVFrame* native = static_cast<ffmpeg::Frame&>(frame).get();
    ffmpeg::setFrameTiming(native, pts_++, forceKey);

    if (int err = avcodec_send_frame(ctx_, native); err < 0) {
        logAvError("send_frame", err);
        return false;
    }
    return pushTimestamp(native->pts, captureTsUs);
}

bool FfmpegEncoder::supportsRuntimeBitrate() const {
    return std::string_view(name_).ends_with("_nvenc");
}

bool FfmpegEncoder::setBitrate(int64_t bitrate) {
    if (!ctx_ || !supportsRuntimeBitrate() || bitrate <= 0)
        return false;
    const int fps = std::max(1, ctx_->framerate.num / std::max(1, ctx_->framerate.den));
    ffmpeg::configureBitrate(ctx_, bitrate, fps);
    return true;
}

bool FfmpegEncoder::poll(const Output& out) {
    return ffmpeg::drain(ctx_, pkt_, [&](std::span<const uint8_t> bytes, bool key, int64_t pts) {
        uint64_t captureTsUs = 0;
        if (!popTimestamp(pts, captureTsUs))
            captureTsUs = nowUs();
        out(bytes, key, captureTsUs);
    });
}

EncoderCaps probeEncoderCaps(unsigned vendorId) {
    EncoderCaps caps;
    const AVCodec* h264 = legacyCodec(Codec::H264, vendorId);
    const AVCodec* hevc = legacyCodec(Codec::Hevc, vendorId);
    if (h264)
        caps.codecs |= remoteflash::kCodecCapH264;
    if (hevc)
        caps.codecs |= remoteflash::kCodecCapHevc;
    if (hasEncoderCandidate(Codec::Av1, vendorId))
        caps.codecs |= remoteflash::kCodecCapAv1;
    if (hasEncoderCandidate(Codec::Vp9, vendorId))
        caps.codecs |= remoteflash::kCodecCapVp9;
    // 4:4:4 has no D3D11 texture path: it works only when the encoder accepts
    // planar YUV444P. AMF has no 4:4:4 profile at all, so it never qualifies.
    // AV1/VP9 do not claim 4:4:4 in this protocol revision.
    caps.chroma444 = vendorId != kVendorAmd && h264 && hevc && acceptsPixelFormat(h264, AV_PIX_FMT_YUV444P) &&
                     acceptsPixelFormat(hevc, AV_PIX_FMT_YUV444P);
    caps.chromaGray = true;
    return caps;
}

}  // namespace remoteflash::media::windows
