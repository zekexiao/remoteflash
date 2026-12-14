#pragma once

#include <algorithm>
#include <cstddef>
#include <cstdint>
#include <span>
#include <vector>

namespace remoteflash::media {

struct DamageRect {
    int left, top, right, bottom;
    bool operator==(const DamageRect&) const = default;

    int64_t area() const { return (int64_t{right} - left) * (int64_t{bottom} - top); }
    bool empty() const { return left >= right || top >= bottom; }
};

struct RegionOfInterest {
    DamageRect rect;
    int qpOffset;
};

inline constexpr int kMaxDamageRects = 128;

inline DamageRect clipDamage(DamageRect rect, DamageRect bounds) {
    return {std::max(rect.left, bounds.left), std::max(rect.top, bounds.top), std::min(rect.right, bounds.right),
            std::min(rect.bottom, bounds.bottom)};
}

inline std::vector<RegionOfInterest> makeDesktopRoi(std::span<const DamageRect> damage, int srcW, int srcH, int dstW,
                                                    int dstH) {
    if (srcW <= 0 || srcH <= 0 || dstW <= 0 || dstH <= 0 || damage.empty() || damage.size() > kMaxDamageRects)
        return {};

    constexpr int block = 16;
    const int64_t budget = int64_t{dstW} * dstH / 4;
    std::vector<DamageRect> regions;
    for (auto rect : damage) {
        rect = clipDamage(rect, {0, 0, srcW, srcH});
        if (rect.empty())
            continue;
        const auto floorBlock = [](int x, int src, int dst) {
            return static_cast<int>(int64_t{x} * dst / src / block * block);
        };
        const auto ceilBlock = [](int x, int src, int dst) {
            const int64_t scale = int64_t{src} * block;
            return static_cast<int>(std::min<int64_t>(dst, (int64_t{x} * dst + scale - 1) / scale * block));
        };
        DamageRect scaled{floorBlock(rect.left, srcW, dstW), floorBlock(rect.top, srcH, dstH),
                          ceilBlock(rect.right, srcW, dstW), ceilBlock(rect.bottom, srcH, dstH)};
        if (!scaled.empty() && scaled.area() <= budget)
            regions.push_back(scaled);
    }

    // Short damage bands (typing, UI changes) get priority over large repaint areas.
    std::stable_sort(regions.begin(), regions.end(), [](auto a, auto b) {
        if (a.bottom - a.top != b.bottom - b.top)
            return a.bottom - a.top < b.bottom - b.top;
        return a.area() < b.area();
    });
    std::vector<RegionOfInterest> result;
    int64_t covered = 0;
    for (auto rect : regions) {
        unsigned overlap = 0;
        int64_t overlapArea = 0;
        std::size_t first = result.size();
        for (std::size_t i = 0; i < result.size();) {
            const auto other = result[i].rect;
            if ((overlap & (1u << i)) || clipDamage(rect, other).empty()) {
                ++i;
                continue;
            }
            overlap |= 1u << i;
            first = std::min(first, i);
            overlapArea += other.area();
            rect = {std::min(rect.left, other.left), std::min(rect.top, other.top), std::max(rect.right, other.right),
                    std::max(rect.bottom, other.bottom)};
            i = 0;
        }
        if (covered - overlapArea + rect.area() > budget)
            continue;
        if (overlap) {
            result[first].rect = rect;
            for (std::size_t i = result.size(); --i > first;)
                if (overlap & (1u << i))
                    result.erase(result.begin() + i);
        } else if (result.size() < 8) {
            result.push_back({rect, -3});
        } else {
            continue;
        }
        covered += rect.area() - overlapArea;
    }
    return result;
}

inline std::vector<RegionOfInterest> makeStillRoi(std::span<const RegionOfInterest> desktop, int width, int height) {
    if (width <= 0 || height <= 0)
        return {};
    std::vector<RegionOfInterest> result(desktop.begin(), desktop.end());
    for (auto& region : result)
        region.qpOffset = -6;
    result.push_back({{0, 0, width, height}, -3});
    return result;
}

inline bool needsEncoderBitrateReopen(uint64_t target, uint64_t configured) {
    const uint64_t diff = target > configured ? target - configured : configured - target;
    return diff > std::max<uint64_t>(250'000, configured / 10);
}

inline bool canRefreshAtBitrate(uint64_t target, uint64_t configured, uint64_t ceiling) {
    return configured <= ceiling && !needsEncoderBitrateReopen(target, configured);
}

class DetailRefresh {
public:
    static constexpr uint64_t idleUs = 300'000;
    static constexpr uint64_t burstGapUs = 150'000;
    static constexpr uint64_t cooldownUs = 2'000'000;

    void captured(uint64_t now, bool changed) {
        armed_ = changed && lastChange_ && now - lastChange_ <= burstGapUs;
        lastChange_ = changed ? now : 0;
    }

    void reset() {
        lastChange_ = 0;
        armed_ = false;
    }

    void bitrateChangeMayForceKey(uint64_t now) { pendingBitrateKeyUs_ = now; }

    void encodedKey(uint64_t captureTsUs) {
        if (captureTsUs > pendingBitrateKeyUs_)
            pendingBitrateKeyUs_ = 0;
    }

    void encoderReopened() {
        reset();
        pendingBitrateKeyUs_ = 0;
    }

    bool take(uint64_t now, bool ready) {
        if (!ready || pendingBitrateKeyUs_ || !armed_ || now - lastChange_ < idleUs ||
            (lastRefresh_ && now - lastRefresh_ < cooldownUs))
            return false;
        reset();
        lastRefresh_ = now;
        return true;
    }

private:
    uint64_t lastChange_ = 0;
    uint64_t lastRefresh_ = 0;
    uint64_t pendingBitrateKeyUs_ = 0;
    bool armed_ = false;
};

}  // namespace remoteflash::media
