#include <array>
#include <cstdio>

#include "media/detail_refresh.h"

using namespace remoteflash::media;

namespace {

int failures = 0;

#define CHECK(...)                                                             \
    do {                                                                       \
        if (!(__VA_ARGS__)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #__VA_ARGS__); \
            ++failures;                                                        \
        }                                                                      \
    } while (false)

void testRefresh() {
    DetailRefresh refresh;
    refresh.captured(1, true);
    CHECK(!refresh.take(500'000, true));

    refresh.captured(510'000, true);
    refresh.captured(520'000, true);
    refresh.captured(600'000, true);
    const auto first = 600'000 + DetailRefresh::idleUs;
    CHECK(!refresh.take(first - 1, true));
    CHECK(!refresh.take(first, false));
    CHECK(refresh.take(first, true));
    CHECK(!refresh.take(first + DetailRefresh::cooldownUs, true));

    refresh.captured(first + 20'000, true);
    refresh.captured(first + 30'000, true);
    CHECK(!refresh.take(first + DetailRefresh::cooldownUs - 1, true));
    CHECK(refresh.take(first + DetailRefresh::cooldownUs, true));

    refresh.captured(4'000'000, true);
    refresh.captured(4'001'000, true);
    refresh.captured(4'002'000, false);
    CHECK(!refresh.take(6'000'000, true));
    refresh.captured(6'001'000, true);
    refresh.captured(6'002'000, true);
    refresh.reset();
    CHECK(!refresh.take(7'000'000, true));
}

void testRoi() {
    const std::array damage{
        DamageRect{-5, -7, 29, 31},  DamageRect{25, 6, 36, 31},      DamageRect{630, 462, 702, 520},
        DamageRect{640, 0, 672, 31}, DamageRect{300, 310, 299, 330}, DamageRect{0, 0, 640, 480},
    };
    const auto roi = makeDesktopRoi(damage, 640, 480, 318, 238);
    CHECK(roi.size() == 2);
    if (roi.size() == 2) {
        CHECK(roi[0].rect == DamageRect{304, 224, 318, 238});
        CHECK(roi[1].rect == DamageRect{0, 0, 32, 16});
        CHECK(roi[0].qpOffset == -3 && roi[1].qpOffset == -3);
    }
    CHECK(makeDesktopRoi(damage, 0, 480, 318, 238).empty());
    CHECK(makeDesktopRoi({}, 640, 480, 318, 238).empty());
    const std::array<DamageRect, kMaxDamageRects + 1> excessive{};
    CHECK(makeDesktopRoi(excessive, 640, 480, 318, 238).empty());
    const auto still = makeStillRoi(roi, 318, 238);
    CHECK(still.size() == roi.size() + 1);
    CHECK(still.back().rect == DamageRect{0, 0, 318, 238});
    CHECK(still.back().qpOffset == -3 && still.front().qpOffset == -6);
    CHECK(roi.empty() || still.front().rect == roi.front().rect);
}

void testRefreshBitrate() {
    CHECK(canRefreshAtBitrate(4'200'000, 4'000'000, 5'000'000));
    CHECK(canRefreshAtBitrate(3'600'000, 4'000'000, 5'000'000));
    CHECK(!canRefreshAtBitrate(3'599'999, 4'000'000, 5'000'000));
    CHECK(!canRefreshAtBitrate(3'900'000, 4'000'000, 3'900'000));
}

void testDeferredBitrateKey() {
    DetailRefresh refresh;
    refresh.captured(100'000, true);
    refresh.captured(200'000, true);
    refresh.bitrateChangeMayForceKey(250'000);
    CHECK(!refresh.take(500'000, true));
    refresh.encodedKey(200'000);
    CHECK(!refresh.take(500'000, true));
    refresh.encodedKey(260'000);
    CHECK(refresh.take(500'000, true));

    refresh.bitrateChangeMayForceKey(1'000'000);
    refresh.encoderReopened();
    refresh.captured(2'500'000, true);
    refresh.captured(2'600'000, true);
    CHECK(refresh.take(2'900'000, true));
}

void testMergeAndBudget() {
    const std::array damage{DamageRect{0, 0, 16, 16}, DamageRect{32, 0, 48, 16}, DamageRect{14, 1, 33, 20}};
    const auto merged = makeDesktopRoi(damage, 256, 256, 256, 256);
    CHECK(merged.size() == 1 && merged.front().rect == DamageRect{0, 0, 48, 32});

    std::array<DamageRect, 12> lines{};
    for (int i = 0; i < 12; ++i)
        lines[i] = {0, 16 * i, 128, 16 * (i + 1)};
    const auto bounded = makeDesktopRoi(lines, 256, 256, 256, 256);
    CHECK(bounded.size() == 8);
    int64_t area = 0;
    for (const auto& region : bounded)
        area += region.rect.area();
    CHECK(area <= 256 * 256 / 4);
    CHECK(makeDesktopRoi(lines, 256, 256, 64, 64).size() <= 2);
}

}  // namespace

int main() {
    testRefresh();
    testRefreshBitrate();
    testDeferredBitrateKey();
    testRoi();
    testMergeAndBudget();
    return failures ? 1 : 0;
}
