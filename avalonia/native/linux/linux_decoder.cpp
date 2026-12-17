#include "linux_decoder.h"

#include "decode_loop.h"
#include "ffmpeg_decoder.h"

namespace remoteflash {

CpuFrame::~CpuFrame() {
    av_frame_free(&frame);
}

namespace {

AVPixelFormat pickVaapi(AVCodecContext*, const AVPixelFormat* formats) {
    for (const AVPixelFormat* f = formats; *f != AV_PIX_FMT_NONE; ++f)
        if (*f == AV_PIX_FMT_VAAPI)
            return *f;
    return formats[0];
}

class Decoder : private FfmpegDecoder {
public:
    using FfmpegDecoder::close;

    ~Decoder() { close(); }

    bool init(Codec codec, bool allowHardware) {
        close();
        const AVCodec* dec = findDecoder(codec);
        if (!dec)
            return false;
        ctx_ = avcodec_alloc_context3(dec);
        ctx_->flags |= AV_CODEC_FLAG_LOW_DELAY;
        ctx_->flags2 |= AV_CODEC_FLAG2_FAST;
        // Slice threads keep latency at one frame; frame threads would add
        // one frame of delay per thread.
        ctx_->thread_type = FF_THREAD_SLICE;
        ctx_->thread_count = 0;
        if (allowHardware && av_hwdevice_ctx_create(&hwDevice_, AV_HWDEVICE_TYPE_VAAPI, nullptr, nullptr, 0) == 0) {
            ctx_->hw_device_ctx = av_buffer_ref(hwDevice_);
            ctx_->get_format = pickVaapi;
        }
        if (!open(dec)) {
            close();
            return false;
        }
        codec_ = codec;
        log::info("client: %s decoder (%s)\n", codecDisplayName(codec), hwDevice_ ? "VAAPI" : "software");
        return true;
    }

    bool ready() const { return ctx_ != nullptr; }
    Codec codec() const { return codec_; }
    bool usedHardware() const { return usedHardware_; }

    bool decode(const CompleteFrame& in, std::shared_ptr<CpuFrame>& out) {
        return decodePacket<Output::Drain>(in, out, [this](AvFramePtr frame) -> std::shared_ptr<CpuFrame> {
            usedHardware_ = frame->format == AV_PIX_FMT_VAAPI;
            if (usedHardware_) {
                AvFramePtr sw(av_frame_alloc());
                if (!sw || av_hwframe_transfer_data(sw.get(), frame.get(), 0) < 0)
                    return {};
                av_frame_copy_props(sw.get(), frame.get());
                frame = std::move(sw);
            }
            auto decoded = std::make_shared<CpuFrame>(frame.get());
            frame.release();
            return decoded;
        });
    }

private:
    Codec codec_ = Codec::Hevc;
    bool usedHardware_ = false;
};

}  // namespace

void LinuxDecoder::start(std::function<void()> onFrame, std::function<void()> onIdle) {
    stop();
    onFrame_ = std::move(onFrame);
    onIdle_ = std::move(onIdle);
    run_ = true;
    client_.requestKeyFrame();
    th_ = std::thread(&LinuxDecoder::loop, this);
}

void LinuxDecoder::stop() {
    if (!run_.exchange(false))
        return;
    if (th_.joinable())
        th_.join();
    frames.take();
}

void LinuxDecoder::loop() {
    Decoder decoder;
    // VAAPI is tried first; one failure (no device, no profile, 4:4:4) falls
    // back to software for the rest of this pipeline.
    bool softwareOnly = forceSoftwareDecode();
    int reportedHw = -1;
    int reportedCodec = -1;
    const auto prepare = [&](const CompleteFrame& in) {
        if (!decoder.ready() || decoder.codec() != in.codec) {
            if (in.type != FrameType::Key) {
                client_.requestKeyFrame();
                return false;
            }
            if (!decoder.init(in.codec, !softwareOnly)) {
                softwareOnly = true;
                if (!decoder.init(in.codec, false)) {
                    client_.requestKeyFrame();
                    return false;
                }
            }
        }

        return true;
    };
    decodeLoop(
        client_, run_, frames, onFrame_, 16, prepare,
        [&](const CompleteFrame& in) {
            std::shared_ptr<CpuFrame> out;
            if (decoder.decode(in, out)) {
                if (out) {
                    const int hw = decoder.usedHardware() ? 1 : 0;
                    const int codecVal = static_cast<int>(in.codec);
                    if (hw != reportedHw || codecVal != reportedCodec) {
                        reportedHw = hw;
                        reportedCodec = codecVal;
                        client_.setDecoderInfo(hw ? "VAAPI" : "Software", codecDisplayName(in.codec));
                    }
                }
                return out;
            }
            decoder.close();
            softwareOnly = true;
            client_.requestKeyFrame();
            return std::shared_ptr<CpuFrame>{};
        },
        onIdle_);
}

}  // namespace remoteflash
