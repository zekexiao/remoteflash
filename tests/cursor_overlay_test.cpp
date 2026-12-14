#include <array>
#include <cstdio>

#include "cursor_overlay.h"
#include "remoteflash/protocol.h"

using namespace remoteflash;

int main() {
    constexpr int stride = 13;
    constexpr uint32_t background = 0xff475769;
    std::array<uint32_t, stride * 12> image;
    image.fill(background);
    const auto original = image;
    const PixelRect picture{2, 3, 8, 8};
    CursorOverlay overlay;
    auto* pixels = reinterpret_cast<char*>(image.data());
    constexpr int pitch = stride * sizeof(uint32_t);

    auto arrow = overlay.draw(pixels, pitch, picture, {true, 6.0 / 7, 0.5, static_cast<int>(CursorShape::Hand)});
    if (arrow.x != 8 || arrow.y != 7 || arrow.w != 2 || arrow.h != 4 || image[7 * stride + 8] != 0xff000000u ||
        image[7 * stride + 9] != background || image[9 * stride + 9] != 0xffffffffu ||
        image[9 * stride + 10] != background) {
        std::fputs("Arrow fallback did not draw and clip the expected pixels\n", stderr);
        return 1;
    }
    auto restored = overlay.restore(pixels, pitch);
    if (restored.x != arrow.x || restored.y != arrow.y || restored.w != arrow.w || restored.h != arrow.h ||
        image != original) {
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
    if (overlay.draw(pixels, pitch, picture, {}).w != 0 || overlay.restore(pixels, pitch).w != 0 || image != original) {
        std::fputs("Hidden cursor changed the picture\n", stderr);
        return 1;
    }
}
