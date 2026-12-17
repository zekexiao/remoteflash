#pragma once

#include <array>
#include <cstdint>
#include <memory>
#include <string>

extern "C" {
#include <libavutil/pixfmt.h>
}

#include "media.h"

struct AVBufferRef;
struct AVCodecContext;
struct AVPacket;

namespace remoteflash::media::windows {

// Low-latency hardware encoder (AMF / NVENC through FFmpeg). 4:2:0 and gray
// frames are NV12 D3D11 textures on the capture device; 4:4:4 has no texture
// path in FFmpeg 8 and uses planar YUV444P system memory instead.
class FfmpegEncoder final : public VideoEncoder {
public:
    FfmpegEncoder() = default;
    ~FfmpegEncoder() override;
    FfmpegEncoder(const FfmpegEncoder&) = delete;
    FfmpegEncoder& operator=(const FfmpegEncoder&) = delete;

    bool initialize(const FrameSource& source, const EncoderConfig& config) override;
    void close() override;
    FramePtr acquireFrame() override;
    bool usesCpuFrames() const override { return cpuFrames_; }
    bool submit(Frame& frame, bool forceKey, uint64_t captureTsUs) override;
    bool poll(const Output& output) override;
    int inFlight() const override { return static_cast<int>(timestampCount_); }
    bool supportsRuntimeBitrate() const override;
    bool runtimeBitrateMayForceKey() const override { return supportsRuntimeBitrate(); }
    bool setBitrate(int64_t bitrate) override;
    const std::string& name() const override { return name_; }

private:
    bool open(const char* encoderName, const EncoderConfig& config);

    // Capture timestamps travel with the frames in submission order. No B
    // frames are configured, so packets come back in that same order; keeping
    // them in a FIFO makes the in-flight depth explicit instead of deriving it
    // from two counters that can drift, and gives close() a clean slate.
    struct Timestamp {
        int64_t pts = 0;
        uint64_t captureTsUs = 0;
    };
    static constexpr size_t kTimestampSlots = 64;

    bool pushTimestamp(int64_t pts, uint64_t captureTsUs);
    bool popTimestamp(int64_t pts, uint64_t& captureTsUs);

    AVBufferRef* hwDevice_ = nullptr;
    AVBufferRef* hwFrames_ = nullptr;
    AVCodecContext* ctx_ = nullptr;
    AVPacket* pkt_ = nullptr;
    int64_t pts_ = 0;
    std::array<Timestamp, kTimestampSlots> timestamps_{};
    size_t timestampHead_ = 0;
    size_t timestampCount_ = 0;
    bool warnedTimestampMismatch_ = false;
    std::string name_;
    bool cpuFrames_ = false;
    AVPixelFormat cpuFormat_ = AV_PIX_FMT_YUV420P;
    int width_ = 0;
    int height_ = 0;
};

// Probes FFmpeg's vendor encoders without creating a device or a stream.
EncoderCaps probeEncoderCaps(unsigned vendorId);

}  // namespace remoteflash::media::windows
