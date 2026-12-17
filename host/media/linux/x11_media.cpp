// Linux/X11 media backend: XShm capture driven by XDamage, swscale colour
// conversion on the CPU and FFmpeg encoding (NVENC, VAAPI, then x264/x265).
#include <X11/Xlib.h>
#include <X11/Xutil.h>
#include <X11/extensions/XShm.h>
#include <X11/extensions/Xdamage.h>
#include <X11/extensions/Xfixes.h>
#include <X11/extensions/Xrandr.h>
// X.h defines CursorShape as a plain macro, which collides with the protocol enum.
#undef CursorShape
#include <poll.h>
#include <sys/ipc.h>
#include <sys/shm.h>

#include <algorithm>
#include <array>
#include <climits>
#include <cstring>
#include <string>
#include <string_view>
#include <vector>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/frame.h>
#include <libavutil/hwcontext.h>
#include <libavutil/opt.h>
}

#include "ffmpeg_common.h"
#include "media_backend.h"
#include "remoteflash/clock.h"
#include "remoteflash/log.h"
#include "remoteflash/x11_error_trap.h"
#include "x11_scale_filter.h"

namespace remoteflash::media {

namespace {

// ---------------------------------------------------------------- capture

// One captured desktop image (BGRX) living in the XShm segment.
class ShmFrame final : public Frame {
public:
    ShmFrame(void* data, int stride) : data_(data), stride_(stride) {}
    void* nativeHandle() noexcept override { return data_; }
    bool cpuPlanes(PlaneView* planes, int count) noexcept override {
        if (count < 1)
            return false;
        planes[0].data = data_;
        planes[0].linesize = stride_;
        return true;
    }

private:
    void* data_;
    int stride_;
};

class X11FrameSource final : public FrameSource {
public:
    ~X11FrameSource() override { close(); }

    bool initialize(const CaptureOptions& options) override {
        monitorIndex_ = options.monitorIndex;
        dpy_ = XOpenDisplay(nullptr);
        if (!dpy_) {
            remoteflash::log::error("capture: cannot open X display %s (X11 session required)\n",
                                    std::getenv("DISPLAY") ? std::getenv("DISPLAY") : "(unset)");
            return false;
        }
        if (!XShmQueryExtension(dpy_)) {
            remoteflash::log::error("capture: the X server has no MIT-SHM extension\n");
            return false;
        }
        int damageError = 0;
        haveDamage_ = XDamageQueryExtension(dpy_, &damageEvent_, &damageError);
        if (!queryMonitor())
            return false;
        return restart();
    }

    bool restart() override {
        if (!dpy_)
            return false;
        destroyImage();
        if (!queryMonitor())
            return false;
        const int screen = DefaultScreen(dpy_);
        image_ = XShmCreateImage(dpy_, DefaultVisual(dpy_, screen), DefaultDepth(dpy_, screen), ZPixmap, nullptr, &shm_,
                                 static_cast<unsigned>(format_.width), static_cast<unsigned>(format_.height));
        if (!image_ || image_->bits_per_pixel != 32) {
            remoteflash::log::error("capture: unsupported X visual (need a 24/32-bit TrueColor screen)\n");
            destroyImage();
            return false;
        }
        shm_.shmid =
            shmget(IPC_PRIVATE, static_cast<size_t>(image_->bytes_per_line) * image_->height, IPC_CREAT | 0600);
        if (shm_.shmid < 0) {
            destroyImage();
            return false;
        }
        shm_.shmaddr = image_->data = static_cast<char*>(shmat(shm_.shmid, nullptr, 0));
        shm_.readOnly = False;
        {
            remoteflash::x11::ErrorTrap trap(dpy_);
            if (!XShmAttach(dpy_, &shm_) || trap.failed()) {
                remoteflash::log::error("capture: the X server refused the shared-memory segment\n");
                shmctl(shm_.shmid, IPC_RMID, nullptr);
                destroyImage();
                return false;
            }
        }
        // Mark for removal now; the segment lives until both sides detach.
        shmctl(shm_.shmid, IPC_RMID, nullptr);
        attached_ = true;
        if (haveDamage_ && !damage_)
            damage_ = XDamageCreate(dpy_, DefaultRootWindow(dpy_), XDamageReportNonEmpty);
        dirty_ = true;
        return true;
    }

    const CaptureFormat& format() const noexcept override { return format_; }
    std::string captureMethod() const override { return "X11 XShm"; }
    void requestRefresh() noexcept override { dirty_ = true; }
    bool setDamageTracking(bool enabled) override {
        damageRects_.clear();
        if (enabled && damage_ && !damageRegion_) {
            int major = 0, minor = 0;
            if (XFixesQueryVersion(dpy_, &major, &minor) && major >= 2)
                damageRegion_ = XFixesCreateRegion(dpy_, nullptr, 0);
        } else if (!enabled && damageRegion_) {
            XFixesDestroyRegion(dpy_, damageRegion_);
            damageRegion_ = 0;
        }
        return damageRegion_ != 0;
    }
    std::span<const DamageRect> damageRects() const override { return damageRects_; }

    CaptureStatus acquire(int timeoutMs, FramePtr& frame) override {
        if (!attached_)
            return CaptureStatus::DeviceLost;
        damageRects_.clear();
        if (!waitForDamage(timeoutMs))
            return CaptureStatus::Timeout;
        {
            // A shrunk screen makes the read fall outside the root window
            // (BadMatch); recover by re-querying the monitor in restart().
            remoteflash::x11::ErrorTrap trap(dpy_);
            if (!XShmGetImage(dpy_, DefaultRootWindow(dpy_), image_, format_.bounds.left, format_.bounds.top,
                              AllPlanes) ||
                trap.failed())
                return CaptureStatus::DeviceLost;
        }
        frame = std::make_unique<ShmFrame>(image_->data, image_->bytes_per_line);
        return CaptureStatus::Captured;
    }

    void release() noexcept override {}

private:
    bool waitForDamage(int timeoutMs) {
        if (!haveDamage_) {
            // No damage reports: sample at the refresh rate.
            const int interval = 1000 / std::max(1, format_.refreshHz);
            pollEvents(std::min(timeoutMs, interval));
            return true;
        }
        const uint64_t deadline = nowUs() + static_cast<uint64_t>(std::max(0, timeoutMs)) * 1000;
        for (;;) {
            pollEvents(0);
            if (dirty_) {
                dirty_ = false;
                return true;
            }
            const uint64_t now = nowUs();
            if (now >= deadline)
                return false;
            pollfd pfd{ConnectionNumber(dpy_), POLLIN, 0};
            poll(&pfd, 1, static_cast<int>((deadline - now + 999) / 1000));
        }
    }

    void pollEvents(int timeoutMs) {
        if (timeoutMs > 0 && XPending(dpy_) == 0) {
            pollfd pfd{ConnectionNumber(dpy_), POLLIN, 0};
            poll(&pfd, 1, timeoutMs);
        }
        const DisplayBounds& b = format_.bounds;
        bool damageNotified = false;
        while (XPending(dpy_) > 0) {
            XEvent ev;
            XNextEvent(dpy_, &ev);
            if (haveDamage_ && ev.type == damageEvent_ + XDamageNotify) {
                if (damageRegion_) {
                    damageNotified = true;
                    continue;
                }
                const auto& d = reinterpret_cast<const XDamageNotifyEvent&>(ev);
                const int x0 = d.area.x, y0 = d.area.y, x1 = d.area.x + d.area.width, y1 = d.area.y + d.area.height;
                if (x1 > b.left && x0 < b.right && y1 > b.top && y0 < b.bottom)
                    dirty_ = true;
            }
        }
        if (damageRegion_ && (damageNotified || dirty_)) {
            XDamageSubtract(dpy_, damage_, None, damageRegion_);
            int count = 0;
            XRectangle bounds{};
            XRectangle* rects = XFixesFetchRegionAndBounds(dpy_, damageRegion_, &count, &bounds);
            const auto localRect = [&](const XRectangle& r) {
                const int x = r.x - b.left, y = r.y - b.top;
                return clipDamage({x, y, x + r.width, y + r.height}, {0, 0, b.width(), b.height()});
            };
            if (!localRect(bounds).empty()) {
                dirty_ = true;
                if (rects && count <= kMaxDamageRects) {
                    for (int i = 0; i < count; ++i) {
                        if (const auto rect = localRect(rects[i]); !rect.empty())
                            damageRects_.push_back(rect);
                    }
                }
                if (damageRects_.empty())
                    damageRects_.push_back(localRect(bounds));
            }
            if (rects)
                XFree(rects);
        } else if (damage_ && !damageRegion_) {
            XDamageSubtract(dpy_, damage_, None, None);
        }
    }

    bool queryMonitor() {
        const Window root = DefaultRootWindow(dpy_);
        int count = 0;
        XRRMonitorInfo* monitors = XRRGetMonitors(dpy_, root, True, &count);
        if (!monitors || count <= 0) {
            if (monitors)
                XRRFreeMonitors(monitors);
            remoteflash::log::error("capture: no XRandR monitors available\n");
            return false;
        }
        if (monitorIndex_ < 0 || monitorIndex_ >= count) {
            XRRFreeMonitors(monitors);
            remoteflash::log::error("capture: monitor %d not found (%d available)\n", monitorIndex_, count);
            return false;
        }
        const XRRMonitorInfo& m = monitors[monitorIndex_];
        const DisplayBounds bounds{m.x, m.y, m.x + m.width, m.y + m.height};
        std::string name = "screen";
        int refresh = 0;
        if (char* atomName = XGetAtomName(dpy_, m.name)) {
            name = atomName;
            XFree(atomName);
        }
        if (m.noutput > 0)
            refresh = outputRefresh(m.outputs[0]);
        XRRFreeMonitors(monitors);
        format_.monitorIndex = monitorIndex_;
        format_.bounds = bounds;
        format_.width = bounds.width();
        format_.height = bounds.height();
        format_.refreshHz = refresh > 0 ? refresh : 60;
        format_.vendorId = 0;
        format_.monitorName = name;
        format_.description = "X11 " + std::string(DisplayString(dpy_)) + " " + name;
        return format_.width > 0 && format_.height > 0;
    }

    int outputRefresh(RROutput output) {
        XRRScreenResources* res = XRRGetScreenResourcesCurrent(dpy_, DefaultRootWindow(dpy_));
        if (!res)
            return 0;
        int hz = 0;
        if (XRROutputInfo* out = XRRGetOutputInfo(dpy_, res, output)) {
            if (out->crtc) {
                if (XRRCrtcInfo* crtc = XRRGetCrtcInfo(dpy_, res, out->crtc)) {
                    for (int i = 0; i < res->nmode; ++i) {
                        const XRRModeInfo& mode = res->modes[i];
                        if (mode.id == crtc->mode && mode.hTotal && mode.vTotal)
                            hz = static_cast<int>((static_cast<double>(mode.dotClock) / (mode.hTotal * mode.vTotal)) +
                                                  0.5);
                    }
                    XRRFreeCrtcInfo(crtc);
                }
            }
            XRRFreeOutputInfo(out);
        }
        XRRFreeScreenResources(res);
        return hz;
    }

    void destroyImage() {
        if (attached_) {
            XShmDetach(dpy_, &shm_);
            attached_ = false;
        }
        if (image_) {
            image_->data = nullptr;
            XDestroyImage(image_);
            image_ = nullptr;
        }
        if (shm_.shmaddr && shm_.shmaddr != reinterpret_cast<char*>(-1))
            shmdt(shm_.shmaddr);
        shm_ = {};
    }

    void close() {
        if (!dpy_)
            return;
        destroyImage();
        setDamageTracking(false);
        if (damage_)
            XDamageDestroy(dpy_, damage_);
        damage_ = 0;
        XCloseDisplay(dpy_);
        dpy_ = nullptr;
    }

    Display* dpy_ = nullptr;
    XImage* image_ = nullptr;
    XShmSegmentInfo shm_{};
    bool attached_ = false;
    bool haveDamage_ = false;
    int damageEvent_ = 0;
    Damage damage_ = 0;
    XserverRegion damageRegion_ = 0;
    std::vector<DamageRect> damageRects_;
    bool dirty_ = true;
    int monitorIndex_ = 0;
    CaptureFormat format_;
};

// ---------------------------------------------------------------- converter

class SwsConverter final : public PixelConverter {
public:
    ~SwsConverter() override { reset(); }

    bool initialize(const FrameSource& source, int width, int height, int fps, ChromaMode chroma) override {
        (void)fps;
        reset();
        const CaptureFormat& f = source.format();
        srcW_ = f.width;
        srcH_ = f.height;
        dstW_ = width;
        dstH_ = height;
        chroma_ = chroma;
        return srcW_ > 0 && srcH_ > 0;
    }

    bool convert(Frame& source, Frame& destination) override {
        auto* dst = dynamic_cast<ffmpeg::Frame*>(&destination);
        PlaneView src{};
        if (!dst || !source.cpuPlanes(&src, 1))
            return false;
        AVFrame* out = dst->get();
        const auto format = static_cast<AVPixelFormat>(out->format);
        if (!sws_ || format != dstFormat_) {
            sws_freeContext(sws_);
            dstFormat_ = format;
            sws_ = sws_getContext(srcW_, srcH_, AV_PIX_FMT_BGR0, dstW_, dstH_, format,
                                  x11ScaleFilter(srcW_, srcH_, dstW_, dstH_), nullptr, nullptr, nullptr);
            if (!sws_)
                return false;
            // Full-range RGB in, limited-range BT.709 out, as signalled by the encoder.
            const int* coeffs = sws_getCoefficients(SWS_CS_ITU709);
            sws_setColorspaceDetails(sws_, coeffs, 1, coeffs, 0, 0, 1 << 16, 1 << 16);
        }
        const uint8_t* srcData[4] = {static_cast<const uint8_t*>(src.data), nullptr, nullptr, nullptr};
        const int srcStride[4] = {src.linesize, 0, 0, 0};
        if (sws_scale(sws_, srcData, srcStride, 0, srcH_, out->data, out->linesize) <= 0)
            return false;
        if (chroma_ == ChromaMode::Gray)
            neutralChroma(out);
        return true;
    }

    void reset() override {
        sws_freeContext(sws_);
        sws_ = nullptr;
        dstFormat_ = AV_PIX_FMT_NONE;
    }

private:
    static void neutralChroma(AVFrame* f) {
        const int chromaH = f->format == AV_PIX_FMT_YUV444P ? f->height : (f->height + 1) / 2;
        if (f->format == AV_PIX_FMT_NV12) {
            for (int y = 0; y < chromaH; ++y)
                std::memset(f->data[1] + static_cast<ptrdiff_t>(y) * f->linesize[1], 128, f->width & ~1);
            return;
        }
        const int chromaW = f->format == AV_PIX_FMT_YUV444P ? f->width : (f->width + 1) / 2;
        for (int plane = 1; plane <= 2; ++plane)
            for (int y = 0; y < chromaH; ++y)
                std::memset(f->data[plane] + static_cast<ptrdiff_t>(y) * f->linesize[plane], 128, chromaW);
    }

    SwsContext* sws_ = nullptr;
    AVPixelFormat dstFormat_ = AV_PIX_FMT_NONE;
    int srcW_ = 0, srcH_ = 0, dstW_ = 0, dstH_ = 0;
    ChromaMode chroma_ = ChromaMode::Yuv420;
};

// ---------------------------------------------------------------- encoder

enum class EncoderKind { Nvenc, Vaapi, X264, X265, LibAom, LibVpx };

struct Candidate {
    const char* name;
    EncoderKind kind;
};

std::vector<Candidate> candidatesFor(Codec codec) {
    switch (codec) {
    case Codec::Hevc:
        return {{"hevc_nvenc", EncoderKind::Nvenc}, {"hevc_vaapi", EncoderKind::Vaapi}, {"libx265", EncoderKind::X265}};
    case Codec::H264:
        return {{"h264_nvenc", EncoderKind::Nvenc}, {"h264_vaapi", EncoderKind::Vaapi}, {"libx264", EncoderKind::X264}};
    case Codec::Av1:
        return {
            {"av1_nvenc", EncoderKind::Nvenc}, {"av1_vaapi", EncoderKind::Vaapi}, {"libaom-av1", EncoderKind::LibAom}};
    case Codec::Vp9: return {{"vp9_vaapi", EncoderKind::Vaapi}, {"libvpx-vp9", EncoderKind::LibVpx}};
    }
    return {};
}

class LinuxFfmpegEncoder final : public VideoEncoder {
public:
    ~LinuxFfmpegEncoder() override { close(); }

    bool initialize(const FrameSource& source, const EncoderConfig& config) override {
        (void)source;
        close();
        for (const Candidate& c : candidatesFor(config.codec)) {
            if (open(c, config, true)) {
                name_ = c.name;
                pkt_ = av_packet_alloc();
                return true;
            }
            close();
        }
        return false;
    }

    // Opens one encoder; `log` is false while probing capabilities.
    bool open(const Candidate& c, const EncoderConfig& config, bool log) {
        const AVCodec* codec = avcodec_find_encoder_by_name(c.name);
        if (!codec)
            return false;
        const bool yuv444 = config.chroma == ChromaMode::Yuv444;
        if (yuv444 && (!isLegacyCodec(config.codec) || c.kind == EncoderKind::Vaapi))
            return false;
        kind_ = c.kind;
        width_ = config.width;
        height_ = config.height;
        swFormat_ = yuv444 ? AV_PIX_FMT_YUV444P
                    : (c.kind == EncoderKind::X264 || c.kind == EncoderKind::X265 || c.kind == EncoderKind::LibAom ||
                       c.kind == EncoderKind::LibVpx)
                        ? AV_PIX_FMT_YUV420P
                        : AV_PIX_FMT_NV12;
        ctx_ = avcodec_alloc_context3(codec);
        if (!ctx_)
            return false;
        // No periodic key frames; they are sent on demand.
        ffmpeg::configureVideo(ctx_, config, swFormat_, c.kind == EncoderKind::Nvenc ? INT_MAX : INT16_MAX);
        void* p = ctx_->priv_data;
        switch (c.kind) {
        case EncoderKind::Nvenc:
            ffmpeg::configureNvenc(p);
            if (yuv444)
                av_opt_set(p, "profile", config.codec == Codec::Hevc ? "rext" : "high444p", 0);
            break;
        case EncoderKind::Vaapi: {
            if (av_hwdevice_ctx_create(&hwDevice_, AV_HWDEVICE_TYPE_VAAPI, nullptr, nullptr, 0) < 0)
                return false;
            hwFrames_ = av_hwframe_ctx_alloc(hwDevice_);
            auto* fc = reinterpret_cast<AVHWFramesContext*>(hwFrames_->data);
            fc->format = AV_PIX_FMT_VAAPI;
            fc->sw_format = AV_PIX_FMT_NV12;
            fc->width = config.width;
            fc->height = config.height;
            fc->initial_pool_size = 4;
            if (av_hwframe_ctx_init(hwFrames_) < 0)
                return false;
            ctx_->pix_fmt = AV_PIX_FMT_VAAPI;
            ctx_->hw_frames_ctx = av_buffer_ref(hwFrames_);
            av_opt_set(p, "rc_mode", "CBR", 0);
            av_opt_set(p, "async_depth", "1", 0);
            break;
        }
        case EncoderKind::X264:
        case EncoderKind::X265:
            av_opt_set(p, "preset", "ultrafast", 0);
            av_opt_set(p, "tune", "zerolatency", 0);
            av_opt_set(p, "forced-idr", "1", 0);
            if (c.kind == EncoderKind::X265) {
                roiEnabled_ =
                    av_opt_set(p, "x265-params", "log-level=error:repeat-headers=1:aq-mode=1:aq-strength=1", 0) >= 0;
            } else {
                roiEnabled_ = av_opt_set_int(p, "aq-mode", 1, 0) >= 0;
                if (yuv444)
                    av_opt_set(p, "profile", "high444", 0);
            }
            break;
        case EncoderKind::LibAom:
        case EncoderKind::LibVpx: ffmpeg::configureSoftwareEncoder(p, config.codec); break;
        }
        if (int err = avcodec_open2(ctx_, codec, nullptr); err < 0) {
            if (log)
                ffmpeg::logAvError(c.name, err);
            return false;
        }
        return true;
    }

    void close() override {
        avcodec_free_context(&ctx_);
        av_packet_free(&pkt_);
        av_frame_free(&hwFrame_);
        av_buffer_unref(&hwFrames_);
        av_buffer_unref(&hwDevice_);
        pts_ = 0;
        received_ = 0;
        roiEnabled_ = false;
        loggedRoi_ = false;
    }

    FramePtr acquireFrame() override { return ffmpeg::acquireCpuFrame(swFormat_, width_, height_); }
    bool usesCpuFrames() const override { return true; }

    bool submit(Frame& frame, bool forceKey, uint64_t captureTsUs) override {
        return submitWithRoi(frame, forceKey, captureTsUs, {});
    }

    bool supportsRegionOfInterest() const override { return roiEnabled_; }

    bool submitWithRoi(Frame& frame, bool forceKey, uint64_t captureTsUs,
                       std::span<const RegionOfInterest> regions) override {
        AVFrame* sw = static_cast<ffmpeg::Frame&>(frame).get();
        AVFrame* native = sw;
        if (kind_ == EncoderKind::Vaapi) {
            av_frame_free(&hwFrame_);
            hwFrame_ = av_frame_alloc();
            if (av_hwframe_get_buffer(hwFrames_, hwFrame_, 0) < 0 || av_hwframe_transfer_data(hwFrame_, sw, 0) < 0)
                return false;
            native = hwFrame_;
        }
        ffmpeg::setFrameTiming(native, pts_++, forceKey);
        captureTs_[static_cast<size_t>(native->pts) % captureTs_.size()] = captureTsUs;
        const bool hasRoi = roiEnabled_ && !forceKey && !regions.empty();
        // x265 allocates its per-frame quantizer buffer only when ROI is present
        // on first use, then reuses the buffer without resetting the offsets.
        const RegionOfInterest neutral{{0, 0, width_, height_}, 0};
        const auto frameRoi = hasRoi                                      ? regions
                              : roiEnabled_ && kind_ == EncoderKind::X265 ? std::span(&neutral, 1)
                                                                          : std::span<const RegionOfInterest>{};
        if (!frameRoi.empty() && !attachRoi(native, frameRoi))
            return false;
        const int err = avcodec_send_frame(ctx_, native);
        if (!frameRoi.empty())
            av_frame_remove_side_data(native, AV_FRAME_DATA_REGIONS_OF_INTEREST);
        if (err < 0) {
            ffmpeg::logAvError("send_frame", err);
            return false;
        }
        if (hasRoi && !loggedRoi_) {
            remoteflash::log::info("encoder: %s submitted desktop ROI side data (%zu regions)\n", name_.c_str(),
                                   regions.size());
            loggedRoi_ = true;
        }
        return true;
    }

    bool poll(const Output& out) override {
        return ffmpeg::drain(ctx_, pkt_, [&](std::span<const uint8_t> bytes, bool key, int64_t pts) {
            out(bytes, key, captureTs_[static_cast<size_t>(pts) % captureTs_.size()]);
            ++received_;
        });
    }

    int inFlight() const override { return static_cast<int>(pts_ - received_); }
    bool supportsRuntimeBitrate() const override { return kind_ == EncoderKind::Nvenc || kind_ == EncoderKind::X264; }
    bool runtimeBitrateMayForceKey() const override { return kind_ == EncoderKind::Nvenc; }

    bool setBitrate(int64_t bitrate) override {
        if (!ctx_ || !supportsRuntimeBitrate() || bitrate <= 0)
            return false;
        const int fps = std::max(1, ctx_->framerate.num / std::max(1, ctx_->framerate.den));
        ffmpeg::configureBitrate(ctx_, bitrate, fps);
        return true;
    }

    const std::string& name() const override { return name_; }

private:
    static bool attachRoi(AVFrame* frame, std::span<const RegionOfInterest> regions) {
        auto* data = av_frame_new_side_data(frame, AV_FRAME_DATA_REGIONS_OF_INTEREST,
                                            regions.size() * sizeof(AVRegionOfInterest));
        if (!data)
            return false;
        auto* out = reinterpret_cast<AVRegionOfInterest*>(data->data);
        for (const auto& [rect, qpOffset] : regions)
            *out++ = {sizeof(AVRegionOfInterest), rect.top, rect.bottom, rect.left, rect.right, {qpOffset, 51}};
        return true;
    }

    bool roiEnabled_ = false;
    bool loggedRoi_ = false;
    AVBufferRef* hwDevice_ = nullptr;
    AVBufferRef* hwFrames_ = nullptr;
    AVFrame* hwFrame_ = nullptr;
    AVCodecContext* ctx_ = nullptr;
    AVPacket* pkt_ = nullptr;
    EncoderKind kind_ = EncoderKind::X264;
    AVPixelFormat swFormat_ = AV_PIX_FMT_YUV420P;
    int64_t pts_ = 0;
    int64_t received_ = 0;
    std::array<uint64_t, 64> captureTs_{};
    std::string name_;
    int width_ = 0;
    int height_ = 0;
};

// Opens a small stream on every candidate: NVENC/VAAPI wrappers are present
// in distribution FFmpeg builds even when no GPU (or driver) can serve them.
bool canEncode(Codec codec, ChromaMode chroma) {
    EncoderConfig cfg;
    cfg.width = 640;
    cfg.height = 480;
    cfg.fps = 30;
    cfg.bitrate = 2'000'000;
    cfg.codec = codec;
    cfg.chroma = chroma;
    av_log_set_level(AV_LOG_QUIET);
    bool ok = false;
    for (const Candidate& c : candidatesFor(codec)) {
        LinuxFfmpegEncoder probe;
        if (probe.open(c, cfg, false)) {
            ok = true;
            break;
        }
    }
    av_log_set_level(AV_LOG_ERROR);
    return ok;
}

}  // namespace

MediaBackend createMediaBackend() {
    return {std::make_unique<X11FrameSource>(), std::make_unique<SwsConverter>(),
            std::make_unique<LinuxFfmpegEncoder>()};
}

EncoderCaps probeEncoderCaps(unsigned vendorId) {
    (void)vendorId;
    EncoderCaps caps;
    if (canEncode(Codec::H264, ChromaMode::Yuv420))
        caps.codecs |= kCodecCapH264;
    if (canEncode(Codec::Hevc, ChromaMode::Yuv420))
        caps.codecs |= kCodecCapHevc;
    if (canEncode(Codec::Av1, ChromaMode::Yuv420))
        caps.codecs |= kCodecCapAv1;
    if (canEncode(Codec::Vp9, ChromaMode::Yuv420))
        caps.codecs |= kCodecCapVp9;
    caps.chroma444 = (!(caps.codecs & kCodecCapH264) || canEncode(Codec::H264, ChromaMode::Yuv444)) &&
                     (!(caps.codecs & kCodecCapHevc) || canEncode(Codec::Hevc, ChromaMode::Yuv444)) &&
                     (caps.codecs & (kCodecCapH264 | kCodecCapHevc));
    caps.chromaGray = true;
    return caps;
}

std::vector<MonitorInfo> enumerateMonitors() {
    std::vector<MonitorInfo> result;
    Display* dpy = XOpenDisplay(nullptr);
    if (!dpy)
        return result;
    const Window root = DefaultRootWindow(dpy);
    int count = 0;
    XRRMonitorInfo* monitors = XRRGetMonitors(dpy, root, True, &count);
    if (monitors && count > 0) {
        for (int i = 0; i < count; ++i) {
            const XRRMonitorInfo& m = monitors[i];
            if (m.width <= 0 || m.height <= 0 || m.width > 65535 || m.height > 65535)
                continue;
            MonitorInfo info;
            info.index = i;
            info.bounds = {m.x, m.y, m.x + m.width, m.y + m.height};
            info.width = m.width;
            info.height = m.height;
            info.primary = m.primary != 0;
            std::string name;
            if (char* atomName = XGetAtomName(dpy, m.name)) {
                name = atomName;
                XFree(atomName);
            }
            if (name.empty())
                name = "Monitor " + std::to_string(i + 1);
            info.name = std::move(name);
            result.push_back(std::move(info));
            if (result.size() >= kMonitorMaxCount)
                break;
        }
    } else {
        const int screen = DefaultScreen(dpy);
        const int width = DisplayWidth(dpy, screen);
        const int height = DisplayHeight(dpy, screen);
        if (width > 0 && height > 0 && width <= 65535 && height <= 65535) {
            MonitorInfo info;
            info.index = 0;
            info.name = "screen";
            info.bounds = {0, 0, width, height};
            info.width = width;
            info.height = height;
            info.primary = true;
            result.push_back(std::move(info));
        }
    }
    if (monitors)
        XRRFreeMonitors(monitors);
    XCloseDisplay(dpy);
    return result;
}

}  // namespace remoteflash::media
