#include <array>
#include <cstdint>

#include <catch2/catch_test_macros.hpp>

#include "x11_scale_filter.h"

TEST_CASE("AveragesAlternatingLines", "[host_scale]") {
    constexpr int w = 96, h = 32, dstW = 32;
    // One-pixel black/white rules simulate details that a point sample can miss.
    std::array<uint8_t, w * h * 4 + 64> src{};
    for (int y = 0; y < h; ++y) {
        for (int x = 0; x < w; ++x) {
            for (int c = 0; c < 3; ++c)
                src[(y * w + x) * 4 + c] = (x % 2) * 255;
        }
    }
    std::array<uint8_t, dstW * h + 64> luma{}, u{}, v{};
    const uint8_t* input[] = {src.data(), nullptr, nullptr, nullptr};
    const int srcStride[] = {w * 4, 0, 0, 0};
    uint8_t* output[] = {luma.data(), u.data(), v.data(), nullptr};
    const int dstStride[] = {dstW, dstW, dstW, 0};
    const auto filter = remoteflash::media::x11ScaleFilter;
    REQUIRE(filter(w, h, w, h) == SWS_POINT);
    REQUIRE(filter(w, h, w, h / 2) == SWS_AREA);
    SwsContext* sws = sws_getContext(w, h, AV_PIX_FMT_BGR0, dstW, h, AV_PIX_FMT_YUV444P, filter(w, h, dstW, h), nullptr,
                                     nullptr, nullptr);
    REQUIRE(sws != nullptr);
    const int rows = sws_scale(sws, input, srcStride, 0, h, output, dstStride);
    sws_freeContext(sws);
    REQUIRE(rows == h);
    for (int x = 2; x < dstW - 2; ++x) {
        const int y = luma[(h / 2) * dstW + x];
        INFO("Expected filtered midtone at column " << x << ", got " << y);
        REQUIRE((y >= 70 && y <= 180));
    }
}
