#pragma once

#include <d3d11.h>
#include <wrl/client.h>

#include <cstdint>
#include <unordered_map>

#include "media.h"

namespace remoteflash::media::windows {

// GPU BGRA -> YUV (BT.709, limited range) using the D3D11 video processor.
//
//   Yuv420: NV12 into the encoder's D3D11 texture for hardware encoders, or
//           NV12 into an owned staging texture whose Y/UV planes are copied
//           into a CPU YUV420P frame for software encoders (libaom/libvpx).
//   Yuv444: AYUV into an owned render target, copied to a staging texture and
//           de-interleaved into YUV444P CPU planes, because FFmpeg 8 has no
//           4:4:4 D3D11 texture path for either encoder.
//   Gray:   NV12 with the video processor's saturation filter at zero (and
//           neutral UV on the CPU path), so the chroma plane is constant and
//           costs the encoder almost nothing.
class D3d11VideoConverter final : public PixelConverter {
public:
    bool initialize(const FrameSource& source, int width, int height, int fps, ChromaMode chroma) override;
    bool prepareForEncoder(bool cpuFrames, ChromaMode chroma) override;
    bool convert(Frame& source, Frame& destination) override;
    void reset() override;

    // Direct device entry point for tests/backends without a DxgiFrameSource.
    bool initializeForDevice(ID3D11Device* device, ID3D11DeviceContext* context, int sourceWidth, int sourceHeight,
                             int width, int height, int fps, ChromaMode chroma);

private:
    bool convertToTexture(Frame& source, ID3D11Texture2D* destination);
    bool convertToPlanes(Frame& source, Frame& destination);
    bool convertToNv12Planes(Frame& source, Frame& destination);
    bool ensureAyuvStaging();
    bool ensureNv12Staging();

    ChromaMode chroma_ = ChromaMode::Yuv420;
    bool cpuOutput_ = false;
    UINT width_ = 0;
    UINT height_ = 0;
    Microsoft::WRL::ComPtr<ID3D11Device> device_;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext> context_;
    Microsoft::WRL::ComPtr<ID3D11VideoDevice> vdev_;
    Microsoft::WRL::ComPtr<ID3D11VideoContext> vctx_;
    Microsoft::WRL::ComPtr<ID3D11VideoProcessorEnumerator> enum_;
    Microsoft::WRL::ComPtr<ID3D11VideoProcessor> vp_;
    // 4:4:4 CPU path: the video processor writes AYUV here, then the CPU reads
    // it back and de-interleaves into planar YUV444P.
    Microsoft::WRL::ComPtr<ID3D11Texture2D> ayuv_;
    Microsoft::WRL::ComPtr<ID3D11Texture2D> staging_;
    Microsoft::WRL::ComPtr<ID3D11VideoProcessorOutputView> ayuvView_;
    // 4:2:0/gray CPU path: NV12 staging preserves the video processor's native
    // chroma subsampling and avoids a 4-byte/pixel AYUV read-back.
    Microsoft::WRL::ComPtr<ID3D11Texture2D> nv12_;
    Microsoft::WRL::ComPtr<ID3D11Texture2D> nv12Staging_;
    Microsoft::WRL::ComPtr<ID3D11VideoProcessorOutputView> nv12View_;
    std::unordered_map<ID3D11Texture2D*, Microsoft::WRL::ComPtr<ID3D11VideoProcessorInputView>> inViews_;
    std::unordered_map<ID3D11Texture2D*, Microsoft::WRL::ComPtr<ID3D11VideoProcessorOutputView>> outViews_;
};

}  // namespace remoteflash::media::windows
