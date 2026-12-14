#include "cursor_overlay.h"

#include <algorithm>
#include <cmath>
#include <cstddef>
#include <cstring>
#include <iterator>
#include <utility>

#include "remoteflash/protocol.h"

namespace remoteflash {

namespace {

// 'X' is black, '.' white, anything else transparent.
constexpr const char* kArrowRows[] = {
    "X",        "XX",        "X.X",        "X..X",        "X...X",        "X....X",       "X.....X",
    "X......X", "X.......X", "X........X", "X.........X", "X..........X", "X......XXXXX", "X...X..X",
    "X..XX..X", "X.X  X..X", "XX   X..X",  "X     X..X",  "      X..X",   "       XX",
};
constexpr const char* kIBeamRows[] = {
    "XXX XXX", "X..X..X", "XXX.XXX", "  X.X", "  X.X", "  X.X",   "  X.X",   "  X.X",
    "  X.X",   "  X.X",   "  X.X",   "  X.X", "  X.X", "XXX.XXX", "X..X..X", "XXX XXX",
};

struct Sprite {
    const char* const* rows;
    int h;
    int hotX, hotY;
    int w;
};

constexpr Sprite kArrow{kArrowRows, static_cast<int>(std::size(kArrowRows)), 0, 0, 12};
constexpr Sprite kIBeam{kIBeamRows, static_cast<int>(std::size(kIBeamRows)), 3, 8, 7};

uint32_t* pixelRow(char* pixels, int stride, int x, int y) {
    return reinterpret_cast<uint32_t*>(pixels + static_cast<std::ptrdiff_t>(y) * stride) + x;
}

}  // namespace

PixelRect CursorOverlay::draw(char* pixels, int stride, const PixelRect& picture, const RemoteCursor& cursor) {
    painted_ = {};
    if (!cursor.visible || picture.w <= 0 || picture.h <= 0)
        return {};
    const Sprite& sprite = cursor.shape == static_cast<int>(CursorShape::IBeam) ? kIBeam : kArrow;
    const int left =
        picture.x + static_cast<int>(std::lround(std::clamp(cursor.x, 0.0, 1.0) * (picture.w - 1))) - sprite.hotX;
    const int top =
        picture.y + static_cast<int>(std::lround(std::clamp(cursor.y, 0.0, 1.0) * (picture.h - 1))) - sprite.hotY;
    PixelRect r;
    r.x = std::max(left, picture.x);
    r.y = std::max(top, picture.y);
    r.w = std::min(left + sprite.w, picture.x + picture.w) - r.x;
    r.h = std::min(top + sprite.h, picture.y + picture.h) - r.y;
    if (r.w <= 0 || r.h <= 0)
        return {};
    backup_.resize(static_cast<size_t>(r.w) * r.h);
    for (int y = 0; y < r.h; ++y) {
        auto* row = pixelRow(pixels, stride, r.x, r.y + y);
        std::memcpy(&backup_[static_cast<size_t>(y) * r.w], row, static_cast<size_t>(r.w) * 4);
        const char* glyph = sprite.rows[r.y + y - top];
        const int glyphLen = static_cast<int>(std::strlen(glyph));
        for (int x = 0; x < r.w; ++x) {
            const int gx = r.x + x - left;
            const char c = gx < glyphLen ? glyph[gx] : ' ';
            if (c == 'X')
                row[x] = 0xFF000000u;
            else if (c == '.')
                row[x] = 0xFFFFFFFFu;
        }
    }
    return painted_ = r;
}

PixelRect CursorOverlay::restore(char* pixels, int stride) {
    const PixelRect r = std::exchange(painted_, {});
    for (int y = 0; y < r.h; ++y)
        std::memcpy(pixelRow(pixels, stride, r.x, r.y + y), &backup_[static_cast<size_t>(y) * r.w],
                    static_cast<size_t>(r.w) * 4);
    return r;
}

}  // namespace remoteflash
