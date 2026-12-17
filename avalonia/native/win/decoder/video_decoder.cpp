#include "video_decoder.h"

#include <d3d11.h>

extern "C" {
#include <libavutil/hwcontext_d3d11va.h>
#include <libavutil/pixdesc.h>
}

namespace remoteflash {

namespace {

// Number of pictures the renderer may hold on to beyond the decoder's needs.
constexpr int kExtraFrames = 4;

// Picks the output format for one stream. Hardware is preferred, but 4:4:4 has
// no D3D11VA decoder on desktop GPUs, so those streams fall back to system
// memory and the renderer uploads the planes.
AVPixelFormat getFormat(AVCodecContext* c, const AVPixelFormat* fmts) {
    const auto* self = static_cast<const VideoDecoder*>(c->opaque);
    if (!self || self->allowHardware()) {
        for (const AVPixelFormat* p = fmts; *p != AV_PIX_FMT_NONE; ++p) {
            if (*p != AV_PIX_FMT_D3D11)
                continue;
            AVBufferRef* frames = nullptr;
            if (avcodec_get_hw_frames_parameters(c, c->hw_device_ctx, AV_PIX_FMT_D3D11, &frames) < 0)
                break;
            auto* fc = reinterpret_cast<AVHWFramesContext*>(frames->data);
            // The renderer samples the decoder's textures directly.
            static_cast<AVD3D11VAFramesContext*>(fc->hwctx)->BindFlags |= D3D11_BIND_SHADER_RESOURCE;
            if (fc->initial_pool_size > 0)
                fc->initial_pool_size += kExtraFrames;
            if (av_hwframe_ctx_init(frames) < 0) {
                av_buffer_unref(&frames);
                break;
            }
            av_buffer_unref(&c->hw_frames_ctx);
            c->hw_frames_ctx = frames;
            return AV_PIX_FMT_D3D11;
        }
        remoteflash::log::warn("decoder: no D3D11 hardware decoding for this stream, using software\n");
    }
    // AV1/VP9 are 8-bit 4:2:0 first; do not pick a 4:4:4 output surface even
    // if a software decoder advertises one. Legacy streams keep preferring
    // 4:4:4 when the stream actually needs it.
    if (self && !isLegacyCodec(self->codec())) {
        for (const AVPixelFormat* p = fmts; *p != AV_PIX_FMT_NONE; ++p)
            if (*p == AV_PIX_FMT_YUV420P)
                return AV_PIX_FMT_YUV420P;
    }
    // A 4:2:0 stream never offers 4:4:4, so preferring it here cannot
    // silently downgrade a normal stream.
    for (const AVPixelFormat* p = fmts; *p != AV_PIX_FMT_NONE; ++p)
        if (*p == AV_PIX_FMT_YUV444P)
            return AV_PIX_FMT_YUV444P;
    for (const AVPixelFormat* p = fmts; *p != AV_PIX_FMT_NONE; ++p)
        if (*p == AV_PIX_FMT_YUV420P)
            return AV_PIX_FMT_YUV420P;
    return AV_PIX_FMT_NONE;
}

}  // namespace

DecodedFrame::~DecodedFrame() {
    av_frame_free(&frame);
}

VideoDecoder::~VideoDecoder() {
    close();
}

bool VideoDecoder::init(Codec codec, void* d3d11Device, bool allowHardware) {
    close();
    codec_ = codec;
    allowHardware_ = allowHardware;
    const AVCodec* dec = findDecoder(codec);
    if (!dec)
        return false;

    if (allowHardware_) {
        hwDevice_ = av_hwdevice_ctx_alloc(AV_HWDEVICE_TYPE_D3D11VA);
        if (!hwDevice_)
            return false;
        auto* device = static_cast<ID3D11Device*>(d3d11Device);
        auto* d3d = static_cast<AVD3D11VADeviceContext*>(reinterpret_cast<AVHWDeviceContext*>(hwDevice_->data)->hwctx);
        d3d->device = device;
        device->AddRef();
        if (int err = av_hwdevice_ctx_init(hwDevice_); err < 0) {
            logAvError("hwdevice init", err);
            close();
            return false;
        }
    }

    ctx_ = avcodec_alloc_context3(dec);
    if (!ctx_)
        return false;
    ctx_->opaque = this;
    if (hwDevice_)
        ctx_->hw_device_ctx = av_buffer_ref(hwDevice_);
    ctx_->get_format = getFormat;
    ctx_->flags |= AV_CODEC_FLAG_LOW_DELAY;
    // Hardware decoding keeps one thread; software 4:4:4 needs the cores.
    ctx_->thread_count = allowHardware_ ? 1 : 0;
    if (!open(dec)) {
        close();
        return false;
    }
    return true;
}

bool VideoDecoder::decode(const CompleteFrame& in, std::shared_ptr<DecodedFrame>& out) {
    return decodePacket<Output::Single>(in, out, [this](AvFramePtr frame) -> std::shared_ptr<DecodedFrame> {
        // Hardware frames stay as D3D11 textures; software frames are planar YUV
        // that the renderer uploads.
        const auto format = static_cast<AVPixelFormat>(frame->format);
        if (format != AV_PIX_FMT_D3D11 && format != AV_PIX_FMT_YUV444P && format != AV_PIX_FMT_YUV420P) {
            log::error("decoder: unsupported pixel format %s\n", av_get_pix_fmt_name(format));
            return {};
        }
        usedHardware_ = format == AV_PIX_FMT_D3D11;
        auto decoded = std::make_shared<DecodedFrame>();
        decoded->frameId = static_cast<uint32_t>(frame->pts);
        decoded->frame = frame.release();
        return decoded;
    });
}

}  // namespace remoteflash
