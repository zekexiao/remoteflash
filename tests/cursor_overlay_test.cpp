#include <array>
#include <cstdint>

#include <catch2/catch_test_macros.hpp>

#include "cursor_overlay.h"
#include "remoteflash/protocol.h"

using namespace remoteflash;

namespace {

constexpr int kShapeCount = static_cast<int>(CursorShape::UpArrow) + 1;

bool sameRect(const PixelRect& a, const PixelRect& b) {
    return a.x == b.x && a.y == b.y && a.w == b.w && a.h == b.h;
}

}  // namespace

TEST_CASE("ArrowAndTextCursor", "[cursor_overlay]") {
    constexpr int stride = 13;
    constexpr uint32_t background = 0xff475769u;
    std::array<uint32_t, stride * 12> image;
    image.fill(background);
    const auto original = image;
    const PixelRect picture{2, 3, 8, 8};
    CursorOverlay overlay;
    auto* pixels = reinterpret_cast<char*>(image.data());
    constexpr int pitch = stride * sizeof(uint32_t);

    auto arrow = overlay.draw(pixels, pitch, picture, {true, 6.0 / 7, 0.5, 99});
    INFO("Arrow fallback did not draw and clip the expected pixels");
    REQUIRE((arrow.x == 8 && arrow.y == 7 && arrow.w == 2 && arrow.h == 4 && image[7 * stride + 8] == 0xff000000u &&
             image[7 * stride + 9] == background && image[9 * stride + 9] == 0xffffffffu &&
             image[9 * stride + 10] == background));
    auto restored = overlay.restore(pixels, pitch);
    INFO("Cursor did not restore the original picture");
    REQUIRE((sameRect(restored, arrow) && image == original));

    auto text = overlay.draw(pixels, pitch, picture, {true, 0, 0, static_cast<int>(CursorShape::IBeam)});
    INFO("I-beam hotspot or letterbox clipping changed");
    REQUIRE((text.x == 2 && text.y == 3 && text.w == 4 && text.h == 8 && image[3 * stride + 2] == 0xffffffffu &&
             image[3 * stride + 3] == 0xff000000u && image[3 * stride + 1] == background));
    overlay.restore(pixels, pitch);
    INFO("Hidden cursor changed the picture");
    REQUIRE((overlay.draw(pixels, pitch, picture, {}).w == 0 && overlay.restore(pixels, pitch).w == 0 &&
             image == original));
}

// Every shape must paint inside the picture, leave guard pixels alone and restore completely,
// including when its sprite straddles the picture edge.
TEST_CASE("ShapesStayInsidePicture", "[cursor_overlay]") {
    constexpr uint32_t background = 0xff475769u;
    CursorOverlay overlay;
    constexpr int edgeStride = 20;
    constexpr int edgeHeight = 20;
    const PixelRect edgePicture{5, 5, 10, 10};
    for (int shape = 0; shape < kShapeCount; ++shape) {
        for (int corner = 0; corner < 4; ++corner) {
            INFO("shape " << shape << ", corner " << corner);
            std::array<uint32_t, edgeStride * edgeHeight> edge;
            edge.fill(background);
            edge[edgeStride * 2 + 2] = 0xff112233u;
            const auto edgeOriginal = edge;
            auto* edgePixels = reinterpret_cast<char*>(edge.data());
            const double cx = (corner & 1) ? 1.0 : 0.0;
            const double cy = (corner & 2) ? 1.0 : 0.0;
            const PixelRect painted =
                overlay.draw(edgePixels, edgeStride * sizeof(uint32_t), edgePicture, {true, cx, cy, shape});
            REQUIRE((painted.w > 0 && painted.h > 0 && painted.x >= edgePicture.x && painted.y >= edgePicture.y &&
                     painted.x + painted.w <= edgePicture.x + edgePicture.w &&
                     painted.y + painted.h <= edgePicture.y + edgePicture.h));
            bool changed = false;
            for (int y = 0; y < edgeHeight; ++y) {
                for (int x = 0; x < edgeStride; ++x) {
                    const size_t index = static_cast<size_t>(y) * edgeStride + x;
                    const bool inside = x >= edgePicture.x && x < edgePicture.x + edgePicture.w && y >= edgePicture.y &&
                                        y < edgePicture.y + edgePicture.h;
                    if (!inside && edge[index] != edgeOriginal[index]) {
                        FAIL("Shape " << shape << " corner " << corner << " modified pixels outside the picture");
                    }
                    if (edge[index] != edgeOriginal[index])
                        changed = true;
                }
            }
            REQUIRE(changed);
            const PixelRect restoredEdge = overlay.restore(edgePixels, edgeStride * sizeof(uint32_t));
            REQUIRE((sameRect(restoredEdge, painted) && edge == edgeOriginal));
        }
    }
}

// Render each shape on an identical full picture anchored at its hotspot. All shapes must be
// non-empty, restore cleanly, and be visually distinct; unknown shapes must fall back to the arrow.
TEST_CASE("ShapesAreDistinctAndFallback", "[cursor_overlay]") {
    constexpr uint32_t background = 0xff475769u;
    CursorOverlay overlay;
    constexpr int wideStride = 64;
    constexpr int wideHeight = 64;
    const PixelRect widePicture{0, 0, wideStride, wideHeight};
    using Snapshot = std::array<uint32_t, wideStride * wideHeight>;
    auto render = [&](int shape, Snapshot& snapshot) {
        INFO("shape " << shape);
        snapshot.fill(background);
        const Snapshot originalCanvas = snapshot;
        auto* canvasPixels = reinterpret_cast<char*>(snapshot.data());
        const PixelRect painted =
            overlay.draw(canvasPixels, wideStride * sizeof(uint32_t), widePicture, {true, 32.0 / 63, 32.0 / 63, shape});
        REQUIRE((painted.w > 0 && painted.h > 0));
        bool changed = false;
        for (uint32_t pixel : snapshot) {
            if (pixel != background) {
                changed = true;
                break;
            }
        }
        REQUIRE(changed);
        const Snapshot drawn = snapshot;
        const PixelRect restoredRect = overlay.restore(canvasPixels, wideStride * sizeof(uint32_t));
        REQUIRE((sameRect(restoredRect, painted) && snapshot == originalCanvas));
        snapshot = drawn;
    };

    std::array<Snapshot, kShapeCount> snapshots;
    for (int shape = 0; shape < kShapeCount; ++shape)
        render(shape, snapshots[static_cast<size_t>(shape)]);
    for (int a = 0; a < kShapeCount; ++a) {
        for (int b = a + 1; b < kShapeCount; ++b) {
            INFO("Shapes " << a << " and " << b << " rendered identically");
            REQUIRE(snapshots[static_cast<size_t>(a)] != snapshots[static_cast<size_t>(b)]);
        }
    }
    for (int fallback : {-1, kShapeCount, 99}) {
        Snapshot snapshot;
        render(fallback, snapshot);
        INFO("Shape " << fallback << " did not fall back to the arrow");
        REQUIRE(snapshot == snapshots[0]);
    }
}
