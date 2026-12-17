#include "d3d11_video_converter.h"

#include <algorithm>
#include <cstring>

#include "dxgi_frame_source.h"
#include "remoteflash/log.h"

using Microsoft::WRL::ComPtr;

namespace remoteflash::media::windows {

namespace {

// Creates (or reuses) the input view for one captured texture.
bool ensureInputView(ID3D11VideoDevice* device, ID3D11VideoProcessorEnumerator* enumerator, ID3D11Texture2D* texture,
                     std::unordered_map<ID3D11Texture2D*, ComPtr<ID3D11VideoProcessorInputView>>& cache,
                     ComPtr<ID3D11VideoProcessorInputView>& out) {
    auto& view = cache[texture];
    if (!view) {
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC d{};
        d.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        if (FAILED(device->CreateVideoProcessorInputView(texture, enumerator, &d, &view))) {
            cache.erase(texture);
            return false;
        }
    }
    out = view;
    return true;
}

}  // namespace

void D3d11VideoConverter::reset() {
    inViews_.clear();
    outViews_.clear();
    ayuvView_.Reset();
    staging_.Reset();
    ayuv_.Reset();
    nv12View_.Reset();
    nv12Staging_.Reset();
    nv12_.Reset();
    vp_.Reset();
    enum_.Reset();
    vctx_.Reset();
    vdev_.Reset();
    context_.Reset();
    device_.Reset();
    cpuOutput_ = false;
    width_ = height_ = 0;
}

// Allocates the AYUV render target and CPU-readable staging copy used by the
// 4:4:4 CPU path.
bool D3d11VideoConverter::ensureAyuvStaging() {
    if (ayuv_ && staging_ && ayuvView_)
        return true;
    if (!device_ || !vdev_ || !enum_ || !width_ || !height_)
        return false;
    UINT support = 0;
    if (FAILED(enum_->CheckVideoProcessorFormat(DXGI_FORMAT_AYUV, &support)) ||
        !(support & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT)) {
        remoteflash::log::warn("converter: the video processor cannot output AYUV\n");
        return false;
    }
    D3D11_TEXTURE2D_DESC td{};
    td.Width = width_;
    td.Height = height_;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_AYUV;
    td.SampleDesc = {1, 0};
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET;
    if (FAILED(device_->CreateTexture2D(&td, nullptr, &ayuv_)))
        return false;
    td.Usage = D3D11_USAGE_STAGING;
    td.BindFlags = 0;
    td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    if (FAILED(device_->CreateTexture2D(&td, nullptr, &staging_))) {
        ayuv_.Reset();
        return false;
    }
    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC od{};
    od.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
    if (FAILED(vdev_->CreateVideoProcessorOutputView(ayuv_.Get(), enum_.Get(), &od, &ayuvView_))) {
        staging_.Reset();
        ayuv_.Reset();
        return false;
    }
    return true;
}

// Allocates the NV12 render target and CPU-readable staging copy used by the
// 4:2:0/gray software-encoder path. NV12 is probed here, at encoder open time,
// so a GPU whose video processor cannot output NV12 fails over instead of
// failing every frame during streaming.
bool D3d11VideoConverter::ensureNv12Staging() {
    if (nv12_ && nv12Staging_ && nv12View_)
        return true;
    if (!device_ || !vdev_ || !enum_ || !width_ || !height_)
        return false;
    if ((width_ & 1u) || (height_ & 1u)) {
        remoteflash::log::warn("converter: NV12 CPU output needs even dimensions (%ux%u)\n", width_, height_);
        return false;
    }
    UINT support = 0;
    if (FAILED(enum_->CheckVideoProcessorFormat(DXGI_FORMAT_NV12, &support)) ||
        !(support & D3D11_VIDEO_PROCESSOR_FORMAT_SUPPORT_OUTPUT)) {
        remoteflash::log::warn("converter: the video processor cannot output NV12 for CPU frames\n");
        return false;
    }
    D3D11_TEXTURE2D_DESC td{};
    td.Width = width_;
    td.Height = height_;
    td.MipLevels = 1;
    td.ArraySize = 1;
    td.Format = DXGI_FORMAT_NV12;
    td.SampleDesc = {1, 0};
    td.Usage = D3D11_USAGE_DEFAULT;
    td.BindFlags = D3D11_BIND_RENDER_TARGET;
    if (FAILED(device_->CreateTexture2D(&td, nullptr, &nv12_)))
        return false;
    td.Usage = D3D11_USAGE_STAGING;
    td.BindFlags = 0;
    td.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
    if (FAILED(device_->CreateTexture2D(&td, nullptr, &nv12Staging_))) {
        nv12_.Reset();
        return false;
    }
    D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC od{};
    od.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
    if (FAILED(vdev_->CreateVideoProcessorOutputView(nv12_.Get(), enum_.Get(), &od, &nv12View_))) {
        nv12Staging_.Reset();
        nv12_.Reset();
        return false;
    }
    return true;
}

bool D3d11VideoConverter::initializeForDevice(ID3D11Device* device, ID3D11DeviceContext* context, int sourceWidth,
                                              int sourceHeight, int width, int height, int fps, ChromaMode chroma) {
    reset();
    if (!device || !context || sourceWidth <= 0 || sourceHeight <= 0 || width <= 0 || height <= 0)
        return false;
    device_ = device;
    context_ = context;
    if (FAILED(device->QueryInterface(IID_PPV_ARGS(&vdev_))) || FAILED(context->QueryInterface(IID_PPV_ARGS(&vctx_))))
        return false;

    chroma_ = chroma;
    width_ = static_cast<UINT>(width);
    height_ = static_cast<UINT>(height);

    D3D11_VIDEO_PROCESSOR_CONTENT_DESC cd{};
    cd.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
    cd.InputWidth = static_cast<UINT>(sourceWidth);
    cd.InputHeight = static_cast<UINT>(sourceHeight);
    cd.OutputWidth = width_;
    cd.OutputHeight = height_;
    cd.InputFrameRate = cd.OutputFrameRate = {static_cast<UINT>(fps), 1};
    cd.Usage = D3D11_VIDEO_USAGE_OPTIMAL_SPEED;
    if (FAILED(vdev_->CreateVideoProcessorEnumerator(&cd, &enum_)) ||
        FAILED(vdev_->CreateVideoProcessor(enum_.Get(), 0, &vp_)))
        return false;

    vctx_->VideoProcessorSetStreamFrameFormat(vp_.Get(), 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
    const RECT input{0, 0, sourceWidth, sourceHeight};
    const RECT output{0, 0, width, height};
    vctx_->VideoProcessorSetStreamSourceRect(vp_.Get(), 0, TRUE, &input);
    vctx_->VideoProcessorSetStreamDestRect(vp_.Get(), 0, TRUE, &output);
    vctx_->VideoProcessorSetStreamAutoProcessingMode(vp_.Get(), 0, FALSE);

    D3D11_VIDEO_PROCESSOR_COLOR_SPACE in{};
    in.RGB_Range = 0;  // full range RGB desktop
    vctx_->VideoProcessorSetStreamColorSpace(vp_.Get(), 0, &in);

    D3D11_VIDEO_PROCESSOR_COLOR_SPACE out{};
    out.YCbCr_Matrix = 1;  // BT.709
    out.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
    vctx_->VideoProcessorSetOutputColorSpace(vp_.Get(), &out);

    if (chroma_ == ChromaMode::Yuv444) {
        // FFmpeg has no 4:4:4 D3D11 texture path for AMF/NVENC, so the video
        // processor writes AYUV into a render target that is read back and
        // de-interleaved into planar YUV444P CPU planes.
        if (!ensureAyuvStaging())
            return false;
    } else if (chroma_ == ChromaMode::Gray) {
        // Neutral saturation turns the picture monochrome before sampling, so
        // the encoder sees a constant chroma plane. The CPU NV12 path also
        // forces neutral UV in case the filter is unavailable.
        D3D11_VIDEO_PROCESSOR_FILTER_RANGE range{};
        if (FAILED(enum_->GetVideoProcessorFilterRange(D3D11_VIDEO_PROCESSOR_FILTER_SATURATION, &range))) {
            remoteflash::log::warn("converter: the video processor has no saturation filter, keeping colour\n");
        } else {
            // 0 is neutral saturation; clamp in case a driver reports a range
            // that excludes it.
            const int level = std::clamp(0, range.Minimum, range.Maximum);
            vctx_->VideoProcessorSetStreamFilter(vp_.Get(), 0, D3D11_VIDEO_PROCESSOR_FILTER_SATURATION, TRUE, level);
        }
    }
    return true;
}

bool D3d11VideoConverter::initialize(const FrameSource& source, int width, int height, int fps, ChromaMode chroma) {
    reset();
    const auto* capture = dynamic_cast<const DxgiFrameSource*>(&source);
    if (!capture)
        return false;
    return initializeForDevice(capture->device(), capture->context(), source.format().width, source.format().height,
                               width, height, fps, chroma);
}

bool D3d11VideoConverter::prepareForEncoder(bool cpuFrames, ChromaMode chroma) {
    if (chroma != chroma_)
        return false;
    cpuOutput_ = cpuFrames;
    if (!cpuFrames)
        return true;
    if (chroma == ChromaMode::Yuv444)
        return ensureAyuvStaging();
    return ensureNv12Staging();
}

bool D3d11VideoConverter::convert(Frame& source, Frame& destination) {
    PlaneView planes[3];
    if (destination.cpuPlanes(planes, 3)) {
        if (!cpuOutput_)
            return false;
        if (chroma_ == ChromaMode::Yuv444)
            return convertToPlanes(source, destination);
        return convertToNv12Planes(source, destination);
    }
    if (chroma_ == ChromaMode::Yuv444)
        return false;
    auto* dst = static_cast<ID3D11Texture2D*>(destination.nativeHandle());
    if (!dst)
        return false;
    return convertToTexture(source, dst);
}

bool D3d11VideoConverter::convertToTexture(Frame& source, ID3D11Texture2D* destination) {
    auto* src = static_cast<ID3D11Texture2D*>(source.nativeHandle());
    if (!src)
        return false;

    // The views hold a reference to their texture, so the pointer keys stay valid.
    if (inViews_.size() > 16)
        inViews_.clear();
    if (outViews_.size() > 32)
        outViews_.clear();

    ComPtr<ID3D11VideoProcessorInputView> in;
    if (!ensureInputView(vdev_.Get(), enum_.Get(), src, inViews_, in))
        return false;
    auto& out = outViews_[destination];
    if (!out) {
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC d{};
        d.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        if (FAILED(vdev_->CreateVideoProcessorOutputView(destination, enum_.Get(), &d, &out))) {
            outViews_.erase(destination);
            return false;
        }
    }

    D3D11_VIDEO_PROCESSOR_STREAM s{};
    s.Enable = TRUE;
    s.pInputSurface = in.Get();
    return SUCCEEDED(vctx_->VideoProcessorBlt(vp_.Get(), out.Get(), 0, 1, &s));
}

bool D3d11VideoConverter::convertToPlanes(Frame& source, Frame& destination) {
    auto* src = static_cast<ID3D11Texture2D*>(source.nativeHandle());
    if (chroma_ != ChromaMode::Yuv444 || !src || !ensureAyuvStaging())
        return false;

    PlaneView planes[3];
    if (!destination.cpuPlanes(planes, 3))
        return false;
    if (!planes[0].data || !planes[1].data || !planes[2].data)
        return false;

    if (inViews_.size() > 16)
        inViews_.clear();
    ComPtr<ID3D11VideoProcessorInputView> in;
    if (!ensureInputView(vdev_.Get(), enum_.Get(), src, inViews_, in))
        return false;

    D3D11_VIDEO_PROCESSOR_STREAM s{};
    s.Enable = TRUE;
    s.pInputSurface = in.Get();
    if (FAILED(vctx_->VideoProcessorBlt(vp_.Get(), ayuvView_.Get(), 0, 1, &s)))
        return false;
    context_->CopyResource(staging_.Get(), ayuv_.Get());

    D3D11_MAPPED_SUBRESOURCE mapped{};
    if (FAILED(context_->Map(staging_.Get(), 0, D3D11_MAP_READ, 0, &mapped)))
        return false;
    const auto* srcRow = static_cast<const uint8_t*>(mapped.pData);
    auto* yPlane = static_cast<uint8_t*>(planes[0].data);
    auto* uPlane = static_cast<uint8_t*>(planes[1].data);
    auto* vPlane = static_cast<uint8_t*>(planes[2].data);
    // DXGI AYUV is stored as VUYX (little-endian dword), so byte 0 is Cr,
    // byte 1 is Cb and byte 2 is luma.
    for (UINT y = 0; y < height_; ++y) {
        const uint8_t* row = srcRow + size_t(y) * mapped.RowPitch;
        uint8_t* yDst = yPlane + size_t(y) * planes[0].linesize;
        uint8_t* uDst = uPlane + size_t(y) * planes[1].linesize;
        uint8_t* vDst = vPlane + size_t(y) * planes[2].linesize;
        for (UINT x = 0; x < width_; ++x) {
            const uint8_t* p = row + size_t(x) * 4;
            vDst[x] = p[0];
            uDst[x] = p[1];
            yDst[x] = p[2];
        }
    }
    context_->Unmap(staging_.Get(), 0);
    return true;
}

bool D3d11VideoConverter::convertToNv12Planes(Frame& source, Frame& destination) {
    auto* src = static_cast<ID3D11Texture2D*>(source.nativeHandle());
    if (chroma_ == ChromaMode::Yuv444 || !src || !ensureNv12Staging())
        return false;

    PlaneView planes[3];
    if (!destination.cpuPlanes(planes, 3))
        return false;
    if (!planes[0].data || !planes[1].data || !planes[2].data)
        return false;

    if (inViews_.size() > 16)
        inViews_.clear();
    ComPtr<ID3D11VideoProcessorInputView> in;
    if (!ensureInputView(vdev_.Get(), enum_.Get(), src, inViews_, in))
        return false;

    D3D11_VIDEO_PROCESSOR_STREAM s{};
    s.Enable = TRUE;
    s.pInputSurface = in.Get();
    if (FAILED(vctx_->VideoProcessorBlt(vp_.Get(), nv12View_.Get(), 0, 1, &s)))
        return false;
    context_->CopyResource(nv12Staging_.Get(), nv12_.Get());

    D3D11_MAPPED_SUBRESOURCE mapped{};
    if (FAILED(context_->Map(nv12Staging_.Get(), 0, D3D11_MAP_READ, 0, &mapped)))
        return false;
    const auto* ySrc = static_cast<const uint8_t*>(mapped.pData);
    // D3D11_NV12 staging layout: RowPitch is the luma/UV row stride; the
    // interleaved U/V plane follows the height_ luma rows.
    const auto* uvSrc = ySrc + static_cast<size_t>(mapped.RowPitch) * height_;
    auto* yDst = static_cast<uint8_t*>(planes[0].data);
    auto* uDst = static_cast<uint8_t*>(planes[1].data);
    auto* vDst = static_cast<uint8_t*>(planes[2].data);
    for (UINT y = 0; y < height_; ++y)
        std::memcpy(yDst + size_t(y) * planes[0].linesize, ySrc + size_t(y) * mapped.RowPitch, width_);

    const UINT chromaH = height_ / 2;
    const UINT chromaW = width_ / 2;
    if (chroma_ == ChromaMode::Gray) {
        for (UINT cy = 0; cy < chromaH; ++cy) {
            std::memset(uDst + size_t(cy) * planes[1].linesize, 128, chromaW);
            std::memset(vDst + size_t(cy) * planes[2].linesize, 128, chromaW);
        }
    } else {
        for (UINT cy = 0; cy < chromaH; ++cy) {
            const uint8_t* uvRow = uvSrc + size_t(cy) * mapped.RowPitch;
            uint8_t* uRow = uDst + size_t(cy) * planes[1].linesize;
            uint8_t* vRow = vDst + size_t(cy) * planes[2].linesize;
            for (UINT cx = 0; cx < chromaW; ++cx) {
                uRow[cx] = uvRow[size_t(cx) * 2];
                vRow[cx] = uvRow[size_t(cx) * 2 + 1];
            }
        }
    }
    context_->Unmap(nv12Staging_.Get(), 0);
    return true;
}

}  // namespace remoteflash::media::windows
