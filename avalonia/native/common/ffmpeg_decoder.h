#pragma once

#include <array>
#include <cstring>
#include <memory>
#include <utility>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/hwcontext.h>
}

#include "remoteflash/log.h"
#include "remoteflash/reassembler.h"

namespace remoteflash {

struct AvFrameDeleter {
    void operator()(AVFrame* frame) const { av_frame_free(&frame); }
};
using AvFramePtr = std::unique_ptr<AVFrame, AvFrameDeleter>;

class FfmpegDecoder {
protected:
    enum class Output { Single, Drain };

    explicit FfmpegDecoder(const char* logPrefix = nullptr) : logPrefix_(logPrefix) {}

    static const AVCodec* findDecoder(Codec codec) {
        switch (codec) {
        case Codec::H264: return avcodec_find_decoder(AV_CODEC_ID_H264);
        case Codec::Hevc: return avcodec_find_decoder(AV_CODEC_ID_HEVC);
        case Codec::Av1: return avcodec_find_decoder(AV_CODEC_ID_AV1);
        case Codec::Vp9: return avcodec_find_decoder(AV_CODEC_ID_VP9);
        }
        return nullptr;
    }

    void logAvError(const char* operation, int error) const {
        if (logPrefix_) {
            char message[AV_ERROR_MAX_STRING_SIZE] = {};
            av_strerror(error, message, sizeof(message));
            log::error("%s: %s: %s\n", logPrefix_, operation, message);
        }
    }

    bool open(const AVCodec* decoder) {
        if (const int err = avcodec_open2(ctx_, decoder, nullptr); err < 0) {
            logAvError("open", err);
            return false;
        }
        pkt_ = av_packet_alloc();
        return true;
    }

    void close() {
        avcodec_free_context(&ctx_);
        av_packet_free(&pkt_);
        av_buffer_unref(&hwDevice_);
    }

    template <Output output, typename Frame, typename Present>
    bool decodePacket(const CompleteFrame& in, std::shared_ptr<Frame>& out, Present present) {
        constexpr bool drain = output == Output::Drain;
        out.reset();
        if constexpr (drain) {
            pkt_->data = const_cast<uint8_t*>(in.data.data());
            pkt_->size = static_cast<int>(in.data.size());
        } else {
            if (av_new_packet(pkt_, static_cast<int>(in.data.size())) < 0)
                return false;
            std::memcpy(pkt_->data, in.data.data(), in.data.size());
            if (in.type == FrameType::Key)
                pkt_->flags |= AV_PKT_FLAG_KEY;
        }
        pkt_->pts = in.frameId;
        captureTs_[in.frameId % captureTs_.size()] = in.captureTsUs;
        const int sent = avcodec_send_packet(ctx_, pkt_);
        if constexpr (!drain)
            av_packet_unref(pkt_);
        if (sent < 0) {
            logAvError("send_packet", sent);
            return false;
        }
        do {
            AvFramePtr frame(av_frame_alloc());
            if (!frame)
                return false;
            const int err = avcodec_receive_frame(ctx_, frame.get());
            if (err == AVERROR(EAGAIN) || (drain && err == AVERROR_EOF))
                return true;
            if (err < 0) {
                logAvError("receive_frame", err);
                return false;
            }
            const auto captureTs = captureTs_[static_cast<uint64_t>(frame->pts) % captureTs_.size()];
            auto next = present(std::move(frame));
            if (!next)
                return false;
            next->captureTsUs = captureTs;
            out = std::move(next);
        } while (drain);
        return true;
    }

    AVBufferRef* hwDevice_ = nullptr;
    AVCodecContext* ctx_ = nullptr;
    AVPacket* pkt_ = nullptr;

private:
    const char* logPrefix_;
    std::array<uint64_t, 64> captureTs_{};
};

}  // namespace remoteflash
