// Real encode/decode regression for the AV1 (libaom) and VP9 (libvpx) host
// backends and the native FFmpeg decoders used by the desktop clients. No
// capture device, display or network is needed.
#include <climits>
#include <cstdio>
#include <cstring>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/frame.h>
}

#include "ffmpeg_common.h"

using namespace remoteflash;
using namespace remoteflash::media;

namespace {

int failures = 0;

#define CHECK(cond)                                                     \
    do {                                                                \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++failures;                                                 \
        }                                                               \
    } while (0)

AVFrame* makeFrame(int width, int height, int tick) {
    AVFrame* frame = av_frame_alloc();
    if (!frame)
        return nullptr;
    frame->format = AV_PIX_FMT_YUV420P;
    frame->width = width;
    frame->height = height;
    if (av_frame_get_buffer(frame, 32) < 0) {
        av_frame_free(&frame);
        return nullptr;
    }
    for (int plane = 0; plane < 3; ++plane) {
        for (int y = 0; y < frame->height; ++y) {
            uint8_t* row = frame->data[plane] + static_cast<ptrdiff_t>(y) * frame->linesize[plane];
            const int planeW = plane == 0 ? width : (width + 1) / 2;
            const int planeH = plane == 0 ? height : (height + 1) / 2;
            if (y >= planeH)
                break;
            for (int x = 0; x < planeW; ++x) {
                if (plane == 0)
                    row[x] = static_cast<uint8_t>((x * 3 + y * 2 + tick * 17) & 0xff);
                else
                    row[x] = static_cast<uint8_t>(96 + plane * 32 + ((x + tick * 5) & 31));
            }
        }
    }
    return frame;
}

bool testCodec(Codec codec, const char* encoderName, AVCodecID id) {
    const AVCodec* encoder = avcodec_find_encoder_by_name(encoderName);
    CHECK(encoder && encoder->id == id);
    const AVCodec* decoder = avcodec_find_decoder(id);
    CHECK(decoder != nullptr);
    if (!encoder || !decoder)
        return false;

    constexpr int kWidth = 160;
    constexpr int kHeight = 96;
    EncoderConfig cfg;
    cfg.width = kWidth;
    cfg.height = kHeight;
    cfg.fps = 30;
    cfg.bitrate = 800'000;
    cfg.codec = codec;
    cfg.chroma = ChromaMode::Yuv420;

    AVCodecContext* ec = avcodec_alloc_context3(encoder);
    CHECK(ec != nullptr);
    if (!ec)
        return false;
    ffmpeg::configureVideo(ec, cfg, AV_PIX_FMT_YUV420P, INT16_MAX);
    ffmpeg::configureSoftwareEncoder(ec->priv_data, codec);
    int err = avcodec_open2(ec, encoder, nullptr);
    if (err < 0) {
        std::printf("open %s failed: %d\n", encoderName, err);
        CHECK(err >= 0);
        avcodec_free_context(&ec);
        return false;
    }

    AVCodecContext* dc = avcodec_alloc_context3(decoder);
    CHECK(dc != nullptr);
    if (!dc) {
        avcodec_free_context(&ec);
        return false;
    }
    dc->flags |= AV_CODEC_FLAG_LOW_DELAY;
    err = avcodec_open2(dc, decoder, nullptr);
    if (err < 0) {
        std::printf("open decoder for %s failed: %d\n", encoderName, err);
        CHECK(err >= 0);
        avcodec_free_context(&dc);
        avcodec_free_context(&ec);
        return false;
    }

    AVPacket* pkt = av_packet_alloc();
    AVFrame* decoded = av_frame_alloc();
    CHECK(pkt && decoded);
    int decodedCount = 0;
    int packetsTotal = 0;
    bool sawKey = false, sawDelta = false;
    std::vector<int> packetPts;

    const auto drainPackets = [&](const AVFrame* input, bool forceKey) -> bool {
        AVFrame* frame = const_cast<AVFrame*>(input);
        ffmpeg::setFrameTiming(frame, frame->pts, forceKey);
        err = avcodec_send_frame(ec, frame);
        if (err < 0)
            return false;
        const int before = packetsTotal;
        for (;;) {
            err = avcodec_receive_packet(ec, pkt);
            if (err == AVERROR(EAGAIN) || err == AVERROR_EOF)
                break;
            if (err < 0)
                return false;
            ++packetsTotal;
            packetPts.push_back(static_cast<int>(pkt->pts));
            const bool key = (pkt->flags & AV_PKT_FLAG_KEY) != 0;
            sawKey = sawKey || key;
            sawDelta = sawDelta || !key;
            if (forceKey && frame->pts == 2)
                CHECK(key);
            err = avcodec_send_packet(dc, pkt);
            if (err < 0)
                return false;
            for (;;) {
                err = avcodec_receive_frame(dc, decoded);
                if (err == AVERROR(EAGAIN) || err == AVERROR_EOF)
                    break;
                if (err < 0)
                    return false;
                if (decoded->width != kWidth || decoded->height != kHeight)
                    return false;
                if (decoded->format != AV_PIX_FMT_YUV420P)
                    return false;
                // A non-flat luma plane proves real pixels survived the round trip.
                bool varied = false;
                const uint8_t* row = decoded->data[0];
                for (int x = 1; x < kWidth; ++x)
                    if (row[x] != row[0]) {
                        varied = true;
                        break;
                    }
                if (!varied)
                    return false;
                ++decodedCount;
            }
            av_packet_unref(pkt);
        }
        return packetsTotal > before;
    };

    for (int i = 0; i < 3; ++i) {
        AVFrame* frame = makeFrame(kWidth, kHeight, i);
        CHECK(frame != nullptr);
        if (!frame)
            break;
        frame->pts = i;
        const bool emitted = drainPackets(frame, i != 1);
        // Low-latency configuration must emit the packet without a flush/queue
        // wait for each submitted frame.
        CHECK(emitted);
        av_frame_free(&frame);
        if (!emitted)
            break;
    }
    CHECK(packetsTotal == 3);
    CHECK(decodedCount == packetsTotal);
    CHECK(packetPts.size() == 3 && packetPts[0] == 0 && packetPts[1] == 1 && packetPts[2] == 2);
    CHECK(sawKey);
    CHECK(sawDelta);

    av_frame_free(&decoded);
    av_packet_free(&pkt);
    avcodec_free_context(&dc);
    avcodec_free_context(&ec);
    return packetsTotal == 3 && decodedCount == 3 && sawKey && sawDelta;
}

}  // namespace

int main() {
    const bool av1 = testCodec(Codec::Av1, "libaom-av1", AV_CODEC_ID_AV1);
    const bool vp9 = testCodec(Codec::Vp9, "libvpx-vp9", AV_CODEC_ID_VP9);
    CHECK(av1);
    CHECK(vp9);
    if (failures == 0)
        std::printf("AV1/VP9 codec round-trip passed\n");
    return failures == 0 ? 0 : 1;
}
