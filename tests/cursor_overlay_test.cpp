#include <array>
#include <cstdint>
#include <cstdio>

#include "cursor_overlay.h"
#include "remoteflash/protocol.h"

using namespace remoteflash;

namespace {

constexpr int kShapeCount = static_cast<int>(CursorShape::UpArrow) + 1;

bool sameRect(const PixelRect& a, const PixelRect& b) {
    return a.x == b.x && a.y == b.y && a.w == b.w && a.h == b.h;
}

}  // namespace

int main() {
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
    if (arrow.x != 8 || arrow.y != 7 || arrow.w != 2 || arrow.h != 4 || image[7 * stride + 8] != 0xff000000u ||
        image[7 * stride + 9] != background || image[9 * stride + 9] != 0xffffffffu ||
        image[9 * stride + 10] != background) {
        std::fputs("Arrow fallback did not draw and clip the expected pixels\n", stderr);
        return 1;
    }
    auto restored = overlay.restore(pixels, pitch);
    if (!sameRect(restored, arrow) || image != original) {
        std::fputs("Cursor did not restore the original picture\n", stderr);
        return 1;
    }

    auto text = overlay.draw(pixels, pitch, picture, {true, 0, 0, static_cast<int>(CursorShape::IBeam)});
    if (text.x != 2 || text.y != 3 || text.w != 4 || text.h != 8 || image[3 * stride + 2] != 0xffffffffu ||
        image[3 * stride + 3] != 0xff000000u || image[3 * stride + 1] != background) {
        std::fputs("I-beam hotspot or letterbox clipping changed\n", stderr);
        return 1;
    }
    overlay.restore(pixels, pitch);
    if (overlay.draw(pixels, pitch, picture, {}).w != 0 || overlay.restore(pixels, pitch).w != 0 ||
        image != original) {
        std::fputs("Hidden cursor changed the picture\n", stderr);
        return 1;
    }

    // Every shape must paint inside the picture, leave guard pixels alone and restore completely,
    // including when its sprite straddles the picture edge.
    constexpr int edgeStride = 20;
    constexpr int edgeHeight = 20;
    const PixelRect edgePicture{5, 5, 10, 10};
    for (int shape = 0; shape < kShapeCount; ++shape) {
        for (int corner = 0; corner < 4; ++corner) {
            std::array<uint32_t, edgeStride * edgeHeight> edge;
            edge.fill(background);
            edge[edgeStride * 2 + 2] = 0xff112233u;
            const auto edgeOriginal = edge;
            auto* edgePixels = reinterpret_cast<char*>(edge.data());
            const double cx = (corner & 1) ? 1.0 : 0.0;
            const double cy = (corner & 2) ? 1.0 : 0.0;
            const PixelRect painted =
                overlay.draw(edgePixels, edgeStride * sizeof(uint32_t), edgePicture, {true, cx, cy, shape});
            if (painted.w <= 0 || painted.h <= 0 || painted.x < edgePicture.x || painted.y < edgePicture.y ||
                painted.x + painted.w > edgePicture.x + edgePicture.w ||
                painted.y + painted.h > edgePicture.y + edgePicture.h) {
                std::fprintf(stderr, "Shape %d corner %d painted outside the picture\n", shape, corner);
                return 1;
            }
            bool changed = false;
            for (int y = 0; y < edgeHeight; ++y) {
                for (int x = 0; x < edgeStride; ++x) {
                    const size_t index = static_cast<size_t>(y) * edgeStride + x;
                    const bool inside = x >= edgePicture.x && x < edgePicture.x + edgePicture.w &&
                                        y >= edgePicture.y && y < edgePicture.y + edgePicture.h;
                    if (!inside && edge[index] != edgeOriginal[index]) {
                        std::fprintf(stderr, "Shape %d corner %d modified pixels outside the picture\n", shape,
                                     corner);
                        return 1;
                    }
                    if (edge[index] != edgeOriginal[index])
                        changed = true;
                }
            }
            if (!changed) {
                std::fprintf(stderr, "Shape %d corner %d drew no pixels\n", shape, corner);
                return 1;
            }
            const PixelRect restoredEdge = overlay.restore(edgePixels, edgeStride * sizeof(uint32_t));
            if (!sameRect(restoredEdge, painted) || edge != edgeOriginal) {
                std::fprintf(stderr, "Shape %d corner %d did not restore the original picture\n", shape, corner);
                return 1;
            }
        }
    }

    // Render each shape on an identical full picture anchored at its hotspot. All shapes must be
    // non-empty, restore cleanly, and be visually distinct; unknown shapes must fall back to the arrow.
    constexpr int wideStride = 64;
    constexpr int wideHeight = 64;
    const PixelRect widePicture{0, 0, wideStride, wideHeight};
    using Snapshot = std::array<uint32_t, wideStride * wideHeight>;
    auto render = [&](int shape, Snapshot& snapshot) {
        snapshot.fill(background);
        const Snapshot originalCanvas = snapshot;
        auto* canvasPixels = reinterpret_cast<char*>(snapshot.data());
        const PixelRect painted = overlay.draw(canvasPixels, wideStride * sizeof(uint32_t), widePicture,
                                               {true, 32.0 / 63, 32.0 / 63, shape});
        if (painted.w <= 0 || painted.h <= 0) {
            std::fprintf(stderr, "Shape %d painted an empty rectangle\n", shape);
            return false;
        }
        bool changed = false;
        for (uint32_t pixel : snapshot) {
            if (pixel != background) {
                changed = true;
                break;
            }
        }
        if (!changed) {
            std::fprintf(stderr, "Shape %d drew no pixels\n", shape);
            return false;
        }
        const Snapshot drawn = snapshot;
        const PixelRect restoredRect = overlay.restore(canvasPixels, wideStride * sizeof(uint32_t));
        if (!sameRect(restoredRect, painted) || snapshot != originalCanvas) {
            std::fprintf(stderr, "Shape %d did not restore the wide picture\n", shape);
            return false;
        }
        snapshot = drawn;
        return true;
    };

    std::array<Snapshot, kShapeCount> snapshots;
    for (int shape = 0; shape < kShapeCount; ++shape) {
        if (!render(shape, snapshots[static_cast<size_t>(shape)]))
            return 1;
    }
    for (int a = 0; a < kShapeCount; ++a) {
        for (int b = a + 1; b < kShapeCount; ++b) {
            if (snapshots[static_cast<size_t>(a)] == snapshots[static_cast<size_t>(b)]) {
                std::fprintf(stderr, "Shapes %d and %d rendered identically\n", a, b);
                return 1;
            }
        }
    }
    for (int fallback : {-1, kShapeCount, 99}) {
        Snapshot snapshot;
        if (!render(fallback, snapshot) || snapshot != snapshots[0]) {
            std::fprintf(stderr, "Shape %d did not fall back to the arrow\n", fallback);
            return 1;
        }
    }
    return 0;
}
