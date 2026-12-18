#pragma once

#include <cstdint>
#include <functional>
#include <memory>
#include <span>
#include <string>
#include <string_view>
#include <vector>

#include "detail_refresh.h"
#include "remoteflash/os.h"
#include "remoteflash/protocol.h"

namespace remoteflash::media {

// Chroma layout of the encoded stream.
//   Yuv420: 2x2 subsampled chroma, the hardware default.
//   Yuv444: full resolution chroma, so text edges and 1px UI lines survive.
//   Gray:   desaturated on the host, so the chroma plane is constant and the
//           encoder spends almost nothing on it. Clients decode it as 4:2:0.
enum class ChromaMode : uint8_t { Yuv420 = 0, Yuv444 = 1, Gray = 2 };

inline const char* chromaModeName(ChromaMode mode) {
    switch (mode) {
    case ChromaMode::Yuv444: return "444";
    case ChromaMode::Gray: return "gray";
    case ChromaMode::Yuv420: break;
    }
    return "420";
}

inline bool parseChromaMode(std::string_view name, ChromaMode& out) {
    if (name == "420" || name == "yuv420") {
        out = ChromaMode::Yuv420;
    } else if (name == "444" || name == "yuv444") {
        out = ChromaMode::Yuv444;
    } else if (name == "gray" || name == "grey" || name == "mono") {
        out = ChromaMode::Gray;
    } else {
        return false;
    }
    return true;
}

// One CPU-visible plane of a frame that lives in system memory.
struct PlaneView {
    void* data = nullptr;
    int linesize = 0;
};

// Opaque frame storage. Native handles are accessed only by a matching backend
// (for example D3D11 textures on Windows), never by the shared host pipeline.
class Frame {
public:
    virtual ~Frame() = default;
    // Backend-defined handle used only to exchange frames between backend
    // components (for example, the D3D11 texture on Windows).
    virtual void* nativeHandle() noexcept = 0;
    // Fills up to `count` CPU plane views. Returns false for GPU-backed frames,
    // whose pixels are only reachable through nativeHandle().
    virtual bool cpuPlanes(PlaneView* planes, int count) noexcept {
        (void)planes;
        (void)count;
        return false;
    }
};

using FramePtr = std::unique_ptr<Frame>;

struct DisplayBounds {
    int left = 0;
    int top = 0;
    int right = 0;
    int bottom = 0;

    int width() const { return right - left; }
    int height() const { return bottom - top; }
};

struct CaptureFormat {
    int width = 0;
    int height = 0;
    int refreshHz = 0;  // 0 = unknown; the host derives its default fps ceiling from it
    unsigned vendorId = 0;
    int monitorIndex = -1;    // Enumerated capture index this source was opened on.
    std::string description;
    std::string monitorName;  // Short platform name used to mark the current monitor in listings.
    DisplayBounds bounds;
#ifdef RF_OS_WINDOWS
    std::wstring monitorId;  // Monitor device interface, stable across DXGI index changes.
#endif
};

// One host display, in the same adapter/output order as FrameSource initialize
// selects. `index` is the value CaptureOptions::monitorIndex accepts.
struct MonitorInfo {
    int index = 0;
    std::string name;
    DisplayBounds bounds;
    int width = 0;
    int height = 0;
    bool primary = false;
#ifdef RF_OS_WINDOWS
    std::wstring monitorId;
#endif
};

// What the installed encoder runtime can actually produce for this adapter.
// Used for MediaInfo and for clamping client requirements; the pipeline still
// falls back at open time when a runtime surprises us.
struct EncoderCaps {
    uint8_t codecs = 0;   // kCodecCap* codec bits (H264/Hevc/Av1/Vp9)
    bool chroma444 = false;  // H.264/HEVC only; AV1/VP9 are 8-bit 4:2:0 first
    bool chromaGray = true;
};

struct CaptureOptions {
    int monitorIndex = 0;
};

enum class CaptureStatus { Captured, Timeout, DeviceLost, Error };

class FrameSource {
public:
    virtual ~FrameSource() = default;

    virtual bool initialize(const CaptureOptions& options) = 0;
    // Recreates the active capture stream after a device loss or mode change.
    virtual bool restart() = 0;
    virtual const CaptureFormat& format() const noexcept = 0;
    virtual std::string captureMethod() const { return {}; }
    // Ask for the current image even if the desktop has not changed.
    virtual void requestRefresh() noexcept {}
    // Returns whether damage metadata will be available for captures.
    virtual bool setDamageTracking(bool) { return false; }
    virtual std::span<const DamageRect> damageRects() const { return {}; }

    // A returned frame remains valid until the next acquire() or release().
    virtual CaptureStatus acquire(int timeoutMs, FramePtr& frame) = 0;
    virtual void release() noexcept = 0;
};

class PixelConverter {
public:
    virtual ~PixelConverter() = default;

    virtual bool initialize(const FrameSource& source, int width, int height, int fps, ChromaMode chroma) = 0;
    // Called after the encoder opened with the input layout it actually chose
    // (a vendor encoder may fail and fall back to a CPU software encoder).
    // A converter that needs a specific GPU staging format probes/allocates it
    // here so unsupported hardware is detected before the first frame.
    virtual bool prepareForEncoder(bool cpuFrames, ChromaMode chroma) {
        (void)cpuFrames;
        (void)chroma;
        return true;
    }
    virtual bool convert(Frame& source, Frame& destination) = 0;
    virtual void reset() = 0;
};

struct EncoderConfig {
    int width = 0;
    int height = 0;
    int fps = 144;
    int64_t bitrate = 30'000'000;
    Codec codec = Codec::Hevc;
    ChromaMode chroma = ChromaMode::Yuv420;
    unsigned vendorId = 0;  // PCI vendor of the capture adapter, picks the encoder
};

class VideoEncoder {
public:
    using Output = std::function<void(std::span<const uint8_t> data, bool key, uint64_t captureTsUs)>;

    virtual ~VideoEncoder() = default;
    virtual bool initialize(const FrameSource& source, const EncoderConfig& config) = 0;
    virtual void close() = 0;

    // The returned frame is owned by the caller and belongs to the encoder's
    // texture pool. It may be submitted again later to refresh the picture.
    // A null result means the pool is exhausted (frames are still in flight);
    // the caller should drop this capture, not rebuild the pipeline.
    virtual FramePtr acquireFrame() = 0;
    // True when acquireFrame() returns system-memory planes rather than a
    // backend-native GPU frame (for example FFmpeg libaom/libvpx or legacy 444).
    virtual bool usesCpuFrames() const { return false; }
    virtual bool submit(Frame& frame, bool forceKey, uint64_t captureTsUs) = 0;
    virtual bool supportsRegionOfInterest() const { return false; }
    virtual bool submitWithRoi(Frame& frame, bool forceKey, uint64_t captureTsUs, std::span<const RegionOfInterest>) {
        return submit(frame, forceKey, captureTsUs);
    }
    virtual bool poll(const Output& output) = 0;
    virtual int inFlight() const = 0;
    virtual bool supportsRuntimeBitrate() const = 0;
    virtual bool runtimeBitrateMayForceKey() const { return false; }
    virtual bool setBitrate(int64_t bitrate) = 0;
    virtual const std::string& name() const = 0;
};

}  // namespace remoteflash::media
