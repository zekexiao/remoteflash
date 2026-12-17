// Headless D3D11 video-processor conversion test: synthesizes a BGRA texture
// and checks the CPU NV12 (4:2:0 / Gray) and AYUV (4:4:4) read-back paths
// without capturing a desktop or starting a host/GUI.
#include <d3d11.h>
#include <wrl/client.h>

#include <algorithm>
#include <cstdio>
#include <cstring>
#include <vector>

extern "C" {
#include <libavcodec/avcodec.h>
#include <libavutil/frame.h>
}

#include "d3d11_video_converter.h"
#include "ffmpeg_common.h"

using Microsoft::WRL::ComPtr;
using namespace remoteflash;
using namespace remoteflash::media;
using namespace remoteflash::media::windows;

namespace {

int failures = 0;
#define CHECK(cond)                                                     \
    do {                                                                \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++failures;                                                 \
        }                                                               \
    } while (0)

class TextureFrame final : public Frame {
public:
    explicit TextureFrame(ID3D11Texture2D* texture) : texture_(texture) {}
    void* nativeHandle() noexcept override { return texture_; }

private:
    ID3D11Texture2D* texture_;
};

bool createDevice(ComPtr<ID3D11Device>& device, ComPtr<ID3D11DeviceContext>& context) {
    const UINT flags = D3D11_CREATE_DEVICE_BGRA_SUPPORT;
    D3D_FEATURE_LEVEL level{};
    for (D3D_DRIVER_TYPE type : {D3D_DRIVER_TYPE_HARDWARE, D3D_DRIVER_TYPE_WARP}) {
        if (SUCCEEDED(D3D11CreateDevice(nullptr, type, nullptr, flags, nullptr, 0, D3D11_SDK_VERSION, &device, &level,
                                        &context)))
            return true;
        device.Reset();
        context.Reset();
    }
    return false;
}

ComPtr<ID3D11Texture2D> makeBgraTexture(ID3D11Device* device, ID3D11DeviceContext* context, UINT width, UINT height) {
    D3D11_TEXTURE2D_DESC desc{};
    desc.Width = width;
    desc.Height = height;
    desc.MipLevels = 1;
    desc.ArraySize = 1;
    desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
    desc.SampleDesc = {1, 0};
    desc.Usage = D3D11_USAGE_DEFAULT;
    desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
    ComPtr<ID3D11Texture2D> texture;
    if (FAILED(device->CreateTexture2D(&desc, nullptr, &texture)))
        return {};
    std::vector<uint8_t> pixels(static_cast<size_t>(width) * height * 4);
    for (UINT y = 0; y < height; ++y) {
        for (UINT x = 0; x < width; ++x) {
            uint8_t* p = pixels.data() + (static_cast<size_t>(y) * width + x) * 4;
            if (x < width / 2) {
                p[0] = 0;
                p[1] = 0;
                p[2] = 255;  // left half red
            } else {
                p[0] = 255;
                p[1] = 0;
                p[2] = 0;  // right half blue
            }
            p[3] = 255;
        }
    }
    D3D11_BOX box{0, 0, 0, width, height, 1};
    context->UpdateSubresource(texture.Get(), 0, &box, pixels.data(), width * 4, 0);
    return texture;
}

void fillFramePadding(ffmpeg::Frame& frame, uint8_t value) {
    AVFrame* av = frame.get();
    const int heights[3] = {av->height, (av->height + 1) / 2, (av->height + 1) / 2};
    for (int plane = 0; plane < 3; ++plane)
        for (int y = 0; y < heights[plane]; ++y)
            std::memset(av->data[plane] + static_cast<ptrdiff_t>(y) * av->linesize[plane], value,
                        static_cast<size_t>(av->linesize[plane]));
}

bool paddingIntact(const ffmpeg::Frame& frame, int width, int height, uint8_t value) {
    const AVFrame* av = frame.get();
    for (int y = 0; y < av->height; ++y) {
        const uint8_t* row = av->data[0] + static_cast<ptrdiff_t>(y) * av->linesize[0];
        for (int x = width; x < av->linesize[0]; ++x)
            if (row[x] != value)
                return false;
    }
    const int chromaW = width / 2;
    const int chromaH = height / 2;
    for (int plane = 1; plane <= 2; ++plane) {
        for (int y = 0; y < chromaH; ++y) {
            const uint8_t* row = av->data[plane] + static_cast<ptrdiff_t>(y) * av->linesize[plane];
            for (int x = chromaW; x < av->linesize[plane]; ++x)
                if (row[x] != value)
                    return false;
        }
    }
    return true;
}

void checkColorFrame(const ffmpeg::Frame& frame, int width, int height) {
    const AVFrame* av = frame.get();
    CHECK(av->width == width && av->height == height);
    CHECK(av->linesize[0] >= width && av->linesize[1] >= width / 2 && av->linesize[2] >= width / 2);
    // Left half is red, right half is blue: luma varies across the row and the
    // split NV12 U/V planes must reflect the opposite chroma polarity.
    const uint8_t* yRow = av->data[0] + static_cast<ptrdiff_t>(height / 2) * av->linesize[0];
    const uint8_t* uRow = av->data[1] + static_cast<ptrdiff_t>(height / 4) * av->linesize[1];
    const uint8_t* vRow = av->data[2] + static_cast<ptrdiff_t>(height / 4) * av->linesize[2];
    const int left = width / 8;
    const int right = width - width / 8;
    const int chromaLeft = width / 16;
    const int chromaRight = width / 2 - width / 16;
    CHECK(uRow[chromaRight] > uRow[chromaLeft] + 40);
    CHECK(vRow[chromaLeft] > vRow[chromaRight] + 40);
    CHECK(yRow[right] < yRow[left]);
}

void checkGrayFrame(const ffmpeg::Frame& frame, int width, int height) {
    const AVFrame* av = frame.get();
    int nonNeutral = 0;
    for (int plane = 1; plane <= 2; ++plane)
        for (int y = 0; y < height / 2; ++y) {
            const uint8_t* row = av->data[plane] + static_cast<ptrdiff_t>(y) * av->linesize[plane];
            for (int x = 0; x < width / 2; ++x)
                if (row[x] != 128)
                    ++nonNeutral;
        }
    CHECK(nonNeutral == 0);
    bool varied = false;
    const uint8_t* row = av->data[0];
    for (int x = 1; x < width; ++x)
        if (row[x] != row[0]) {
            varied = true;
            break;
        }
    CHECK(varied);
}

}  // namespace

int main() {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    if (!createDevice(device, context)) {
        std::printf("SKIP: no D3D11 device available\n");
        return 0;
    }
    constexpr UINT kWidth = 130;
    constexpr UINT kHeight = 74;
    auto texture = makeBgraTexture(device.Get(), context.Get(), kWidth, kHeight);
    if (!texture) {
        std::printf("FAIL: cannot create synthetic BGRA texture\n");
        return 1;
    }
    TextureFrame source(texture.Get());

    // 4:2:0 CPU path (software AV1/VP9): NV12 staging split into YUV420P.
    {
        D3d11VideoConverter converter;
        if (!converter.initializeForDevice(device.Get(), context.Get(), kWidth, kHeight, kWidth, kHeight, 60,
                                           ChromaMode::Yuv420)) {
            std::printf("SKIP: D3D11 video processor unavailable\n");
            return 0;
        }
        if (!converter.prepareForEncoder(true, ChromaMode::Yuv420)) {
            std::printf("SKIP: video processor NV12 CPU output unavailable\n");
            return 0;
        }
        auto framePtr = ffmpeg::acquireCpuFrame(AV_PIX_FMT_YUV420P, kWidth, kHeight);
        auto* frame = dynamic_cast<ffmpeg::Frame*>(framePtr.get());
        CHECK(frame != nullptr);
        if (!frame)
            return 1;
        fillFramePadding(*frame, 0x5a);
        CHECK(converter.convert(source, *frame));
        CHECK(paddingIntact(*frame, kWidth, kHeight, 0x5a));
        checkColorFrame(*frame, kWidth, kHeight);
    }

    // Gray uses the same NV12 path with neutral chroma, even without a driver
    // saturation filter.
    {
        D3d11VideoConverter converter;
        CHECK(converter.initializeForDevice(device.Get(), context.Get(), kWidth, kHeight, kWidth, kHeight, 60,
                                            ChromaMode::Gray));
        CHECK(converter.prepareForEncoder(true, ChromaMode::Gray));
        auto framePtr = ffmpeg::acquireCpuFrame(AV_PIX_FMT_YUV420P, kWidth, kHeight);
        auto* frame = dynamic_cast<ffmpeg::Frame*>(framePtr.get());
        CHECK(frame != nullptr);
        if (frame) {
            CHECK(converter.convert(source, *frame));
            checkGrayFrame(*frame, kWidth, kHeight);
        }
    }

    // 4:4:4 keeps the existing AYUV read-back path.
    {
        D3d11VideoConverter converter;
        if (converter.initializeForDevice(device.Get(), context.Get(), kWidth, kHeight, kWidth, kHeight, 60,
                                          ChromaMode::Yuv444) &&
            converter.prepareForEncoder(true, ChromaMode::Yuv444)) {
            auto framePtr = ffmpeg::acquireCpuFrame(AV_PIX_FMT_YUV444P, kWidth, kHeight);
            auto* frame = dynamic_cast<ffmpeg::Frame*>(framePtr.get());
            CHECK(frame != nullptr);
            if (frame) {
                CHECK(converter.convert(source, *frame));
                const AVFrame* av = frame->get();
                const int left = kWidth / 8;
                const int right = kWidth - kWidth / 8;
                CHECK(av->data[1][right] > av->data[1][left] + 40);
                CHECK(av->data[2][left] > av->data[2][right] + 40);
            }
        } else {
            std::printf("note: AYUV 4:4:4 output unavailable on this device\n");
        }
    }

    if (failures == 0)
        std::printf("D3D11 converter CPU read-back passed\n");
    return failures == 0 ? 0 : 1;
}
