// Standalone D3D11 NV12/planar presenter for the Avalonia client.
//
// Avalonia has no GPU rendering interop, so this renderer owns its own device,
// swap chain and shaders and samples the FFmpeg D3D11VA texture directly. The
// child HWND comes from Avalonia's NativeControlHost.
//
// Decoding and presentation share one device. D3D11 multithread protection is
// enabled because FFmpeg decodes on the session's decode thread while the
// swap chain is presented there too (the callback runs on that thread).
#pragma once

#include <cstdint>
#include <vector>

#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>

struct AVFrame;

namespace remoteflash {
struct DecodedFrame;
}  // namespace remoteflash

class D3D11VideoRenderer {
public:
    D3D11VideoRenderer() = default;
    ~D3D11VideoRenderer();

    D3D11VideoRenderer(const D3D11VideoRenderer&) = delete;
    D3D11VideoRenderer& operator=(const D3D11VideoRenderer&) = delete;

    // Creates the device, swap chain and shaders for a child window. Returns
    // false when no usable hardware/WARP device exists.
    bool attach(void* hwnd);
    // Stops presenting and releases every GPU resource. Safe to call twice.
    void detach();
    bool attached() const { return hwnd_ != nullptr; }

    // The device FFmpeg's D3D11VA decoder must use. Null until attach().
    void* device() const { return device_.Get(); }

    // Presents one decoded picture. Returns false when the picture could not
    // be drawn (unsupported pixel format, device lost, ...).
    bool render(const remoteflash::DecodedFrame& frame);

private:
    bool createDevice();
    bool createSwapChain();
    bool createPipeline();
    bool ensureBackBuffer();
    bool prepareHardware(const AVFrame* av);
    bool preparePlanar(const AVFrame* av);
    void draw();

    struct SliceViews {
        Microsoft::WRL::ComPtr<ID3D11ShaderResourceView> luma;
        Microsoft::WRL::ComPtr<ID3D11ShaderResourceView> chroma;
    };

    void* hwnd_ = nullptr;

    Microsoft::WRL::ComPtr<ID3D11Device> device_;
    Microsoft::WRL::ComPtr<ID3D11DeviceContext> context_;
    Microsoft::WRL::ComPtr<IDXGISwapChain1> swap_;
    Microsoft::WRL::ComPtr<ID3D11RenderTargetView> rtv_;
    std::uint32_t swapWidth_ = 0;
    std::uint32_t swapHeight_ = 0;

    Microsoft::WRL::ComPtr<ID3D11VertexShader> vsNv12_;
    Microsoft::WRL::ComPtr<ID3D11PixelShader> psNv12_;
    Microsoft::WRL::ComPtr<ID3D11VertexShader> vsPlanar_;
    Microsoft::WRL::ComPtr<ID3D11PixelShader> psPlanar_;
    Microsoft::WRL::ComPtr<ID3D11InputLayout> inputLayout_;
    Microsoft::WRL::ComPtr<ID3D11Buffer> vertexBuffer_;
    Microsoft::WRL::ComPtr<ID3D11Buffer> constantBuffer_;
    Microsoft::WRL::ComPtr<ID3D11SamplerState> sampler_;

    // NV12 hardware path: the decoder hands over a texture array slice.
    Microsoft::WRL::ComPtr<ID3D11Texture2D> nativeTexture_;
    std::vector<SliceViews> slices_;

    // Software planar fallback. 4:2:0 and 4:4:4 differ only in chroma size.
    Microsoft::WRL::ComPtr<ID3D11Texture2D> planarY_;
    Microsoft::WRL::ComPtr<ID3D11Texture2D> planarU_;
    Microsoft::WRL::ComPtr<ID3D11Texture2D> planarV_;
    Microsoft::WRL::ComPtr<ID3D11ShaderResourceView> planarYView_;
    Microsoft::WRL::ComPtr<ID3D11ShaderResourceView> planarUView_;
    Microsoft::WRL::ComPtr<ID3D11ShaderResourceView> planarVView_;
    std::uint32_t planarLumaPitch_ = 0;
    std::uint32_t planarChromaPitch_ = 0;
    std::uint32_t planarLumaRows_ = 0;
    std::uint32_t planarChromaRows_ = 0;

    // Set by prepareHardware/preparePlanar and consumed by draw().
    bool hardware_ = false;
    float uvScale_[4] = {1.0f, 1.0f, 1.0f, 1.0f};
    UINT pictureWidth_ = 1, pictureHeight_ = 1;
};
