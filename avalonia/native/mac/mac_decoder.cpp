#include "mac_decoder.h"

extern "C" {
#include <libavutil/pixdesc.h>
#include <libswscale/swscale.h>
}

#include "decode_loop.h"

namespace remoteflash {

namespace {

AVPixelFormat chooseFormat(AVCodecContext* context, const AVPixelFormat* formats) {
    const auto* self = static_cast<const MacVideoDecoder*>(context->opaque);
    if (self && self->hardwareAllowed()) {
        for (const AVPixelFormat* p = formats; *p != AV_PIX_FMT_NONE; ++p)
            if (*p == AV_PIX_FMT_VIDEOTOOLBOX)
                return AV_PIX_FMT_VIDEOTOOLBOX;
    }
    // Software decoding is the fallback and the only useful path for 4:4:4.
    // The hardware pixel format often appears first in the decoder's list even
    // when no hw device context was installed, so explicitly skip it here.
    for (const AVPixelFormat* p = formats; *p != AV_PIX_FMT_NONE; ++p)
        if (*p != AV_PIX_FMT_VIDEOTOOLBOX)
            return *p;
    return formats[0];
}

bool convertToBgra(AVFrame* input, SwsContext*& sws, int& swsWidth, int& swsHeight, int& swsFormat, MacFrame& output) {
    const auto format = static_cast<AVPixelFormat>(input->format);
    if (!sws || swsWidth != input->width || swsHeight != input->height || swsFormat != input->format) {
        sws_freeContext(sws);
        sws = sws_getContext(input->width, input->height, format, input->width, input->height, AV_PIX_FMT_BGRA,
                             SWS_BILINEAR, nullptr, nullptr, nullptr);
        if (!sws) {
            log::error("mac decoder: no YUV->BGRA converter for %s\n", av_get_pix_fmt_name(format));
            return false;
        }
        swsWidth = input->width;
        swsHeight = input->height;
        swsFormat = input->format;
    }

    // Host encoding is tagged BT.709. Without this swscale defaults to BT.601
    // and macOS output visibly shifts saturation/brightness; fall back to the
    // frame tag and then to BT.709 rather than FFmpeg's legacy default.
    const int coefficients = input->colorspace == AVCOL_SPC_BT470BG || input->colorspace == AVCOL_SPC_SMPTE170M
                                 ? SWS_CS_ITU601
                                 : SWS_CS_ITU709;
    const int* table = sws_getCoefficients(coefficients);
    const int fullRange = input->color_range == AVCOL_RANGE_JPEG;
    sws_setColorspaceDetails(sws, table, fullRange, table, fullRange, 0, 1 << 16, 1 << 16);

    output.width = input->width;
    output.height = input->height;
    output.stride = input->width * 4;
    output.bgra.resize(static_cast<size_t>(output.stride) * output.height);
    uint8_t* dst[4] = {output.bgra.data(), nullptr, nullptr, nullptr};
    const int dstStride[4] = {output.stride, 0, 0, 0};
    const int rows = sws_scale(sws, input->data, input->linesize, 0, input->height, dst, dstStride);
    return rows == input->height;
}

}  // namespace

MacVideoDecoder::~MacVideoDecoder() {
    close();
}

void MacVideoDecoder::close() {
    sws_freeContext(sws_);
    sws_ = nullptr;
    swsWidth_ = swsHeight_ = 0;
    swsFormat_ = -1;
    FfmpegDecoder::close();
}

bool MacVideoDecoder::hardwareAllowed() const {
    return allowHardware_ && !forceSoftware_;
}

bool MacVideoDecoder::init(Codec codec, bool allowHardware) {
    close();
    codec_ = codec;
    allowHardware_ = allowHardware;
    forceSoftware_ = forceSoftwareDecode();

    const AVCodec* decoder = findDecoder(codec);
    if (!decoder)
        return false;

    if (hardwareAllowed()) {
        if (int err = av_hwdevice_ctx_create(&hwDevice_, AV_HWDEVICE_TYPE_VIDEOTOOLBOX, nullptr, nullptr, 0); err < 0) {
            logAvError("videotoolbox device", err);
            av_buffer_unref(&hwDevice_);
        }
    }

    ctx_ = avcodec_alloc_context3(decoder);
    if (!ctx_)
        return false;
    ctx_->opaque = this;
    if (hwDevice_)
        ctx_->hw_device_ctx = av_buffer_ref(hwDevice_);
    ctx_->get_format = chooseFormat;
    ctx_->flags |= AV_CODEC_FLAG_LOW_DELAY;
    ctx_->thread_count = hwDevice_ ? 1 : 0;
    if (!open(decoder)) {
        close();
        return false;
    }
    return pkt_ != nullptr;
}

bool MacVideoDecoder::decode(const CompleteFrame& in, std::shared_ptr<MacFrame>& out) {
    return decodePacket<Output::Single>(in, out, [&](AvFramePtr frame) -> std::shared_ptr<MacFrame> {
        usedHardware_ = frame->format == AV_PIX_FMT_VIDEOTOOLBOX;
        if (usedHardware_) {
            AvFramePtr software(av_frame_alloc());
            if (!software || av_hwframe_transfer_data(software.get(), frame.get(), 0) < 0) {
                log::error("mac decoder: videotoolbox transfer failed\n");
                return {};
            }
            software->pts = frame->pts;
            frame = std::move(software);
        }
        auto converted = std::make_shared<MacFrame>();
        if (!convertToBgra(frame.get(), sws_, swsWidth_, swsHeight_, swsFormat_, *converted))
            return {};
        converted->frameId = static_cast<uint32_t>(frame->pts);
        return converted;
    });
}

void MacDecoder::start(std::function<void()> onFrame) {
    stop();
    onFrame_ = std::move(onFrame);
    run_ = true;
    th_ = std::thread(&MacDecoder::loop, this);
}

void MacDecoder::stop() {
    if (!run_.exchange(false))
        return;
    if (th_.joinable())
        th_.join();
    frames.take();
}

void MacDecoder::loop() {
    MacVideoDecoder decoder;
    Codec codec = Codec::Hevc;
    bool ready = false;
    int failures = 0;
    bool hardware = true;
    int reportedHw = -1;
    int reportedCodec = -1;

    const auto prepare = [&](const CompleteFrame& in) {
        if (!ready || codec != in.codec) {
            ready = in.type == FrameType::Key && decoder.init(in.codec, hardware);
            if (!ready && hardware) {
                hardware = false;
                ready = in.type == FrameType::Key && decoder.init(in.codec, false);
            }
            if (!ready) {
                client_.requestKeyFrame();
                return false;
            }
            codec = in.codec;
            failures = 0;
        }

        return true;
    };
    decodeLoop(client_, run_, frames, onFrame_, 50, prepare, [&](const CompleteFrame& in) {
        std::shared_ptr<MacFrame> out;
        if (!decoder.decode(in, out)) {
            decoder.close();
            ready = false;
            client_.requestKeyFrame();
            if (hardware && ++failures >= 3)
                hardware = false;
            return std::shared_ptr<MacFrame>{};
        }
        failures = 0;
        if (out) {
            const int hw = decoder.usedHardware() ? 1 : 0;
            const int codecVal = static_cast<int>(in.codec);
            if (hw != reportedHw || codecVal != reportedCodec) {
                reportedHw = hw;
                reportedCodec = codecVal;
                client_.setDecoderInfo(hw ? "VideoToolbox" : "Software", codecDisplayName(in.codec));
            }
        }
        return out;
    });
}

}  // namespace remoteflash
