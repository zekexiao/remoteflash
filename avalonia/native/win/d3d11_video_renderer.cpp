#include "d3d11_video_renderer.h"

#include <d3d10.h>
#include <d3dcompiler.h>

#include <algorithm>
#include <cstdio>
#include <cstring>
#include <iterator>

extern "C" {
#include <libavutil/frame.h>
#include <libavutil/pixdesc.h>
}

#include "decoder/video_decoder.h"

using Microsoft::WRL::ComPtr;

namespace {

// Fullscreen quad: position in NDC (y up) and texture coordinates (v down).
constexpr float kQuad[] = {
    -1.0f, 1.0f,  0.0f, 0.0f,  // top-left
    1.0f,  1.0f,  1.0f, 0.0f,  // top-right
    -1.0f, -1.0f, 0.0f, 1.0f,  // bottom-left
    1.0f,  -1.0f, 1.0f, 1.0f,  // bottom-right
};

struct Constants {
    float filterOffset[2];
    float pad[2];
    float uvScale[4];  // xy: luma visible/coded, zw: chroma visible/coded
};

const char* kVertexShader = R"(
struct VSIn
{
    float2 pos : POSITION;
    float2 uv : TEXCOORD0;
};

struct VSOut
{
    float4 pos : SV_POSITION;
    float2 uv : TEXCOORD0;
};

VSOut VSMain(VSIn input)
{
    VSOut output;
    output.pos = float4(input.pos, 0.0, 1.0);
    output.uv = input.uv;
    return output;
}
)";

// NV12: BT.709 limited range -> full range RGB, matching client/shaders/nv12.frag.
const char* kPixelShaderNv12 = R"(
cbuffer Params : register(b0)
{
    float2 filterOffset;
    float2 pad;
    float4 uvScale;
};

Texture2DArray<float> texY : register(t0);
Texture2DArray<float2> texUV : register(t1);
SamplerState samp : register(s0);

float4 PSMain(float4 pos : SV_POSITION, float2 uv : TEXCOORD0) : SV_Target
{
    float3 coord = float3(uv * uvScale.xy, 0.0);
    float y;
    if (any(filterOffset > 0.0)) {
        float3 d = float3(filterOffset * uvScale.xy, 0.0);
        y = 0.25 * (texY.SampleLevel(samp, coord + d, 0) + texY.SampleLevel(samp, coord - d, 0)
                  + texY.SampleLevel(samp, coord + d * float3(1, -1, 0), 0)
                  + texY.SampleLevel(samp, coord + d * float3(-1, 1, 0), 0));
    } else {
        y = texY.SampleLevel(samp, coord, 0);
    }
    y = (y - 16.0 / 255.0) * (255.0 / 219.0);
    float2 c = (texUV.SampleLevel(samp, coord, 0).xy - 128.0 / 255.0) * (255.0 / 224.0);
    return float4(y + 1.5748 * c.y,
                  y - 0.1873 * c.x - 0.4681 * c.y,
                  y + 1.8556 * c.x,
                  1.0);
}
)";

// Software 4:2:0 / 4:4:4: three R8 planes, same color matrix.
const char* kPixelShaderPlanar = R"(
cbuffer Params : register(b0)
{
    float2 filterOffset;
    float2 pad;
    float4 uvScale;
};

Texture2D<float> texY : register(t0);
Texture2D<float> texU : register(t1);
Texture2D<float> texV : register(t2);
SamplerState samp : register(s0);

float4 PSMain(float4 pos : SV_POSITION, float2 uv : TEXCOORD0) : SV_Target
{
    float2 coord = uv * uvScale.xy;
    float y;
    if (any(filterOffset > 0.0)) {
        float2 d = filterOffset * uvScale.xy;
        y = 0.25 * (texY.SampleLevel(samp, coord + d, 0) + texY.SampleLevel(samp, coord - d, 0)
                  + texY.SampleLevel(samp, coord + d * float2(1, -1), 0)
                  + texY.SampleLevel(samp, coord + d * float2(-1, 1), 0));
    } else {
        y = texY.SampleLevel(samp, coord, 0);
    }
    y = (y - 16.0 / 255.0) * (255.0 / 219.0);
    float u = (texU.SampleLevel(samp, uv * uvScale.zw, 0).r - 128.0 / 255.0) * (255.0 / 224.0);
    float v = (texV.SampleLevel(samp, uv * uvScale.zw, 0).r - 128.0 / 255.0) * (255.0 / 224.0);
    return float4(y + 1.5748 * v,
                  y - 0.1873 * u - 0.4681 * v,
                  y + 1.8556 * u,
                  1.0);
}
)";

bool compile(const char* source, const char* entry, const char* target, ComPtr<ID3DBlob>& blob) {
    ComPtr<ID3DBlob> error;
    const HRESULT hr = D3DCompile(source, std::strlen(source), nullptr, nullptr, nullptr, entry, target,
                                  D3DCOMPILE_ENABLE_STRICTNESS | D3DCOMPILE_OPTIMIZATION_LEVEL3, 0, &blob, &error);
    if (FAILED(hr)) {
        if (error)
            std::fprintf(stderr, "d3d11: %s.%s failed: %s\n", entry, target,
                         static_cast<const char*>(error->GetBufferPointer()));
        return false;
    }
    return true;
}

bool createTexture2D(ID3D11Device* device, DXGI_FORMAT format, std::uint32_t width, std::uint32_t height,
                     ID3D11Texture2D** out) {
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = width;
    desc.Height = height;
    desc.MipLevels = 1;
    desc.ArraySize = 1;
    desc.Format = format;
    desc.SampleDesc.Count = 1;
    desc.Usage = D3D11_USAGE_DYNAMIC;
    desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
    desc.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    return SUCCEEDED(device->CreateTexture2D(&desc, nullptr, out));
}

bool uploadPlane(ID3D11DeviceContext* context, ID3D11Texture2D* texture, const std::uint8_t* data, int pitch,
                 int rows) {
    D3D11_MAPPED_SUBRESOURCE mapped{};
    if (FAILED(context->Map(texture, 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped)))
        return false;
    auto* dst = static_cast<std::uint8_t*>(mapped.pData);
    for (int y = 0; y < rows; ++y)
        std::memcpy(dst + static_cast<std::size_t>(y) * mapped.RowPitch, data + static_cast<std::size_t>(y) * pitch,
                    static_cast<std::size_t>(pitch));
    context->Unmap(texture, 0);
    return true;
}

}  // namespace

D3D11VideoRenderer::~D3D11VideoRenderer() {
    detach();
}

bool D3D11VideoRenderer::attach(void* hwnd) {
    detach();
    if (!hwnd)
        return false;
    hwnd_ = hwnd;
    if (!createDevice() || !createSwapChain() || !createPipeline()) {
        detach();
        return false;
    }
    return true;
}

void D3D11VideoRenderer::detach() {
    // Unbind everything first: ResizeBuffers and release both fail silently
    // while views still reference the back buffer or textures.
    if (context_) {
        ID3D11ShaderResourceView* nullViews[3] = {};
        context_->PSSetShaderResources(0, 3, nullViews);
        context_->OMSetRenderTargets(0, nullptr, nullptr);
    }
    slices_.clear();
    nativeTexture_.Reset();
    planarYView_.Reset();
    planarUView_.Reset();
    planarVView_.Reset();
    planarY_.Reset();
    planarU_.Reset();
    planarV_.Reset();
    rtv_.Reset();
    swap_.Reset();
    sampler_.Reset();
    constantBuffer_.Reset();
    vertexBuffer_.Reset();
    inputLayout_.Reset();
    psPlanar_.Reset();
    vsPlanar_.Reset();
    psNv12_.Reset();
    vsNv12_.Reset();
    if (context_)
        context_->ClearState();
    context_.Reset();
    device_.Reset();
    swapWidth_ = swapHeight_ = 0;
    hwnd_ = nullptr;
}

bool D3D11VideoRenderer::createDevice() {
    static const D3D_FEATURE_LEVEL levels[] = {D3D_FEATURE_LEVEL_11_1, D3D_FEATURE_LEVEL_11_0};
    const UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT;

    auto create = [&](D3D_DRIVER_TYPE type, UINT createFlags) {
        device_.Reset();
        context_.Reset();
        D3D_FEATURE_LEVEL level = D3D_FEATURE_LEVEL_11_0;
        return D3D11CreateDevice(nullptr, type, nullptr, createFlags, levels, static_cast<UINT>(std::size(levels)),
                                 D3D11_SDK_VERSION, &device_, &level, &context_);
    };

    HRESULT hr = create(D3D_DRIVER_TYPE_HARDWARE, flags);
    if (FAILED(hr)) {
        // Machines without a usable D3D11 GPU still get a desktop session,
        // decoded and presented through WARP.
        hr = create(D3D_DRIVER_TYPE_WARP, flags);
    }
    if (FAILED(hr)) {
        // WARP does not implement the video interface on every Windows build;
        // software decoding only needs a BGRA device for the planar upload.
        hr = create(D3D_DRIVER_TYPE_WARP, D3D11_CREATE_DEVICE_BGRA_SUPPORT);
    }
    if (FAILED(hr))
        return false;

    // FFmpeg decodes on a different thread than presentation.
    ComPtr<ID3D10Multithread> multithread;
    if (SUCCEEDED(context_.As(&multithread)))
        multithread->SetMultithreadProtected(TRUE);
    return true;
}

bool D3D11VideoRenderer::createSwapChain() {
    ComPtr<IDXGIDevice> dxgiDevice;
    ComPtr<IDXGIAdapter> adapter;
    ComPtr<IDXGIFactory2> factory;
    if (FAILED(device_.As(&dxgiDevice)) || FAILED(dxgiDevice->GetAdapter(&adapter)) ||
        FAILED(adapter->GetParent(IID_PPV_ARGS(&factory))))
        return false;

    RECT client{};
    GetClientRect(static_cast<HWND>(hwnd_), &client);
    const UINT width = std::max<UINT>(1, static_cast<UINT>(client.right - client.left));
    const UINT height = std::max<UINT>(1, static_cast<UINT>(client.bottom - client.top));

    DXGI_SWAP_CHAIN_DESC1 desc{};
    desc.Width = width;
    desc.Height = height;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.Stereo = FALSE;
    desc.SampleDesc.Count = 1;
    desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
    desc.BufferCount = 2;
    desc.Scaling = DXGI_SCALING_STRETCH;
    desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
    desc.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
    desc.Flags = 0;

    if (FAILED(
            factory->CreateSwapChainForHwnd(device_.Get(), static_cast<HWND>(hwnd_), &desc, nullptr, nullptr, &swap_)))
        return false;
    // The Avalonia window owns Alt+Enter; the video child must never enter
    // exclusive fullscreen.
    factory->MakeWindowAssociation(static_cast<HWND>(hwnd_), DXGI_MWA_NO_ALT_ENTER);
    swapWidth_ = width;
    swapHeight_ = height;
    return ensureBackBuffer();
}

bool D3D11VideoRenderer::ensureBackBuffer() {
    if (!swap_)
        return false;
    ComPtr<ID3D11Texture2D> buffer;
    if (FAILED(swap_->GetBuffer(0, IID_PPV_ARGS(&buffer))))
        return false;
    rtv_.Reset();
    return SUCCEEDED(device_->CreateRenderTargetView(buffer.Get(), nullptr, &rtv_));
}

bool D3D11VideoRenderer::createPipeline() {
    ComPtr<ID3DBlob> vsBlob;
    if (!compile(kVertexShader, "VSMain", "vs_5_0", vsBlob))
        return false;
    ComPtr<ID3DBlob> psNv12Blob;
    ComPtr<ID3DBlob> psPlanarBlob;
    if (!compile(kPixelShaderNv12, "PSMain", "ps_5_0", psNv12Blob) ||
        !compile(kPixelShaderPlanar, "PSMain", "ps_5_0", psPlanarBlob))
        return false;

    if (FAILED(device_->CreateVertexShader(vsBlob->GetBufferPointer(), vsBlob->GetBufferSize(), nullptr, &vsNv12_)) ||
        FAILED(device_->CreateVertexShader(vsBlob->GetBufferPointer(), vsBlob->GetBufferSize(), nullptr, &vsPlanar_)) ||
        FAILED(device_->CreatePixelShader(psNv12Blob->GetBufferPointer(), psNv12Blob->GetBufferSize(), nullptr,
                                          &psNv12_)) ||
        FAILED(device_->CreatePixelShader(psPlanarBlob->GetBufferPointer(), psPlanarBlob->GetBufferSize(), nullptr,
                                          &psPlanar_)))
        return false;

    const D3D11_INPUT_ELEMENT_DESC layout[] = {
        {"POSITION", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 0, D3D11_INPUT_PER_VERTEX_DATA, 0},
        {"TEXCOORD", 0, DXGI_FORMAT_R32G32_FLOAT, 0, 2 * sizeof(float), D3D11_INPUT_PER_VERTEX_DATA, 0},
    };
    if (FAILED(device_->CreateInputLayout(layout, static_cast<UINT>(std::size(layout)), vsBlob->GetBufferPointer(),
                                          vsBlob->GetBufferSize(), &inputLayout_)))
        return false;

    D3D11_BUFFER_DESC vb{};
    vb.ByteWidth = sizeof(kQuad);
    vb.Usage = D3D11_USAGE_IMMUTABLE;
    vb.BindFlags = D3D11_BIND_VERTEX_BUFFER;
    D3D11_SUBRESOURCE_DATA vbData{};
    vbData.pSysMem = kQuad;
    if (FAILED(device_->CreateBuffer(&vb, &vbData, &vertexBuffer_)))
        return false;

    D3D11_BUFFER_DESC cb{};
    cb.ByteWidth = sizeof(Constants);
    cb.Usage = D3D11_USAGE_DYNAMIC;
    cb.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
    cb.CPUAccessFlags = D3D11_CPU_ACCESS_WRITE;
    if (FAILED(device_->CreateBuffer(&cb, nullptr, &constantBuffer_)))
        return false;

    D3D11_SAMPLER_DESC sampler{};
    sampler.Filter = D3D11_FILTER_MIN_MAG_MIP_LINEAR;
    sampler.AddressU = D3D11_TEXTURE_ADDRESS_CLAMP;
    sampler.AddressV = D3D11_TEXTURE_ADDRESS_CLAMP;
    sampler.AddressW = D3D11_TEXTURE_ADDRESS_CLAMP;
    sampler.MaxAnisotropy = 1;
    sampler.ComparisonFunc = D3D11_COMPARISON_NEVER;
    sampler.MaxLOD = D3D11_FLOAT32_MAX;
    return SUCCEEDED(device_->CreateSamplerState(&sampler, &sampler_));
}

bool D3D11VideoRenderer::render(const remoteflash::DecodedFrame& frame) {
    if (!swap_ || !rtv_ || !frame.frame)
        return false;

    // Avalonia's NativeControlHost resizes the child HWND; follow it here so
    // the swap chain always matches the control bounds.
    RECT client{};
    if (!GetClientRect(static_cast<HWND>(hwnd_), &client))
        return false;
    const auto width = static_cast<std::uint32_t>(std::max<LONG>(1, client.right - client.left));
    const auto height = static_cast<std::uint32_t>(std::max<LONG>(1, client.bottom - client.top));
    if (width != swapWidth_ || height != swapHeight_) {
        // ResizeBuffers rejects the call while anything still references the
        // back buffer, including a view bound to the pipeline.
        context_->OMSetRenderTargets(0, nullptr, nullptr);
        rtv_.Reset();
        if (FAILED(swap_->ResizeBuffers(0, width, height, DXGI_FORMAT_UNKNOWN, 0)))
            return false;
        swapWidth_ = width;
        swapHeight_ = height;
        if (!ensureBackBuffer())
            return false;
    }

    const AVFrame* av = frame.frame;
    hardware_ = av->format == AV_PIX_FMT_D3D11;
    const bool prepared = hardware_ ? prepareHardware(av) : preparePlanar(av);
    if (!prepared)
        return false;

    pictureWidth_ = static_cast<UINT>(std::max(av->width, 1));
    pictureHeight_ = static_cast<UINT>(std::max(av->height, 1));
    draw();
    return true;
}

bool D3D11VideoRenderer::prepareHardware(const AVFrame* av) {
    auto* texture = reinterpret_cast<ID3D11Texture2D*>(av->data[0]);
    const auto slice = static_cast<int>(reinterpret_cast<intptr_t>(av->data[1]));
    if (!texture || slice < 0)
        return false;

    D3D11_TEXTURE2D_DESC desc{};
    texture->GetDesc(&desc);
    if (slice >= static_cast<int>(desc.ArraySize))
        return false;

    if (nativeTexture_.Get() != texture) {
        nativeTexture_ = texture;
        slices_.clear();
        slices_.resize(desc.ArraySize);
    }
    SliceViews& views = slices_[static_cast<std::size_t>(slice)];
    if (!views.luma) {
        // One slice of the decoder's NV12 array as two plane views. A view
        // spanning the whole array is rejected by some drivers (AMD), so each
        // slice gets its own.
        D3D11_SHADER_RESOURCE_VIEW_DESC y{};
        y.Format = DXGI_FORMAT_R8_UNORM;
        y.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
        y.Texture2DArray.MostDetailedMip = 0;
        y.Texture2DArray.MipLevels = 1;
        y.Texture2DArray.FirstArraySlice = static_cast<UINT>(slice);
        y.Texture2DArray.ArraySize = 1;
        if (FAILED(device_->CreateShaderResourceView(texture, &y, &views.luma)))
            return false;

        D3D11_SHADER_RESOURCE_VIEW_DESC uv{};
        uv.Format = DXGI_FORMAT_R8G8_UNORM;
        uv.ViewDimension = D3D11_SRV_DIMENSION_TEXTURE2DARRAY;
        uv.Texture2DArray.MostDetailedMip = 0;
        uv.Texture2DArray.MipLevels = 1;
        uv.Texture2DArray.FirstArraySlice = static_cast<UINT>(slice);
        uv.Texture2DArray.ArraySize = 1;
        if (FAILED(device_->CreateShaderResourceView(texture, &uv, &views.chroma))) {
            views.luma.Reset();
            return false;
        }
    }

    // The texture is padded up to the coded size; sample only the visible part.
    uvScale_[0] = desc.Width > 0 ? static_cast<float>(av->width) / static_cast<float>(desc.Width) : 1.0f;
    uvScale_[1] = desc.Height > 0 ? static_cast<float>(av->height) / static_cast<float>(desc.Height) : 1.0f;
    uvScale_[2] = uvScale_[0];
    uvScale_[3] = uvScale_[1];

    context_->PSSetShaderResources(0, 1, views.luma.GetAddressOf());
    context_->PSSetShaderResources(1, 1, views.chroma.GetAddressOf());
    return true;
}

bool D3D11VideoRenderer::preparePlanar(const AVFrame* av) {
    const AVPixFmtDescriptor* desc = av_pix_fmt_desc_get(static_cast<AVPixelFormat>(av->format));
    if (!desc || !av->data[0] || !av->data[1] || !av->data[2])
        return false;

    const std::uint32_t chromaWidth =
        (static_cast<std::uint32_t>(av->width) + (1u << desc->log2_chroma_w) - 1) >> desc->log2_chroma_w;
    const std::uint32_t chromaHeight =
        (static_cast<std::uint32_t>(av->height) + (1u << desc->log2_chroma_h) - 1) >> desc->log2_chroma_h;
    const auto lumaPitch = static_cast<std::uint32_t>(av->linesize[0]);
    const auto chromaPitch = static_cast<std::uint32_t>(av->linesize[1]);

    if (!planarY_ || lumaPitch != planarLumaPitch_ || static_cast<std::uint32_t>(av->height) != planarLumaRows_ ||
        chromaPitch != planarChromaPitch_ || chromaHeight != planarChromaRows_) {
        planarYView_.Reset();
        planarUView_.Reset();
        planarVView_.Reset();
        planarY_.Reset();
        planarU_.Reset();
        planarV_.Reset();
        if (!createTexture2D(device_.Get(), DXGI_FORMAT_R8_UNORM, lumaPitch, av->height, &planarY_) ||
            !createTexture2D(device_.Get(), DXGI_FORMAT_R8_UNORM, chromaPitch, chromaHeight, &planarU_) ||
            !createTexture2D(device_.Get(), DXGI_FORMAT_R8_UNORM, chromaPitch, chromaHeight, &planarV_))
            return false;
        if (FAILED(device_->CreateShaderResourceView(planarY_.Get(), nullptr, &planarYView_)) ||
            FAILED(device_->CreateShaderResourceView(planarU_.Get(), nullptr, &planarUView_)) ||
            FAILED(device_->CreateShaderResourceView(planarV_.Get(), nullptr, &planarVView_)))
            return false;
        planarLumaPitch_ = lumaPitch;
        planarChromaPitch_ = chromaPitch;
        planarLumaRows_ = av->height;
        planarChromaRows_ = chromaHeight;
    }

    if (!uploadPlane(context_.Get(), planarY_.Get(), av->data[0], av->linesize[0], av->height) ||
        !uploadPlane(context_.Get(), planarU_.Get(), av->data[1], av->linesize[1], static_cast<int>(chromaHeight)) ||
        !uploadPlane(context_.Get(), planarV_.Get(), av->data[2], av->linesize[2], static_cast<int>(chromaHeight)))
        return false;

    uvScale_[0] = planarLumaPitch_ ? static_cast<float>(av->width) / static_cast<float>(planarLumaPitch_) : 1.0f;
    uvScale_[1] = planarLumaRows_ ? static_cast<float>(av->height) / static_cast<float>(planarLumaRows_) : 1.0f;
    uvScale_[2] = planarChromaPitch_ ? static_cast<float>(chromaWidth) / static_cast<float>(planarChromaPitch_) : 1.0f;
    uvScale_[3] = planarChromaRows_ ? static_cast<float>(chromaHeight) / static_cast<float>(planarChromaRows_) : 1.0f;

    context_->PSSetShaderResources(0, 1, planarYView_.GetAddressOf());
    context_->PSSetShaderResources(1, 1, planarUView_.GetAddressOf());
    context_->PSSetShaderResources(2, 1, planarVView_.GetAddressOf());
    return true;
}

void D3D11VideoRenderer::draw() {
    D3D11_MAPPED_SUBRESOURCE mapped{};
    if (SUCCEEDED(context_->Map(constantBuffer_.Get(), 0, D3D11_MAP_WRITE_DISCARD, 0, &mapped))) {
        auto* constants = static_cast<Constants*>(mapped.pData);
        constants->filterOffset[0] = 0.5f * std::max(0.0f, 1.0f / swapWidth_ - 1.0f / pictureWidth_);
        constants->filterOffset[1] = 0.5f * std::max(0.0f, 1.0f / swapHeight_ - 1.0f / pictureHeight_);
        constants->pad[0] = constants->pad[1] = 0.0f;
        std::memcpy(constants->uvScale, uvScale_, sizeof(uvScale_));
        context_->Unmap(constantBuffer_.Get(), 0);
    }

    const float clear[4] = {0.0f, 0.0f, 0.0f, 1.0f};
    context_->ClearRenderTargetView(rtv_.Get(), clear);

    const D3D11_VIEWPORT viewport{0.0f, 0.0f, static_cast<float>(swapWidth_), static_cast<float>(swapHeight_),
                                  0.0f, 1.0f};
    context_->RSSetViewports(1, &viewport);
    context_->OMSetRenderTargets(1, rtv_.GetAddressOf(), nullptr);

    const UINT stride = 4 * sizeof(float);
    const UINT offset = 0;
    context_->IASetInputLayout(inputLayout_.Get());
    context_->IASetVertexBuffers(0, 1, vertexBuffer_.GetAddressOf(), &stride, &offset);
    context_->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLESTRIP);
    context_->VSSetShader(hardware_ ? vsNv12_.Get() : vsPlanar_.Get(), nullptr, 0);
    context_->PSSetShader(hardware_ ? psNv12_.Get() : psPlanar_.Get(), nullptr, 0);
    context_->PSSetConstantBuffers(0, 1, constantBuffer_.GetAddressOf());
    context_->PSSetSamplers(0, 1, sampler_.GetAddressOf());
    context_->Draw(4, 0);

    swap_->Present(0, 0);
}
