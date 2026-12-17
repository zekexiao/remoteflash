#pragma once

#include <cstdint>
#include <optional>
#include <span>

#include "remoteflash/protocol.h"

namespace remoteflash::sps {

struct Dimensions {
    int width;
    int height;
    bool operator==(const Dimensions&) const = default;
};

// Read RBSP bits directly from one NAL, skipping emulation-prevention bytes.
class Bits {
public:
    explicit Bits(std::span<const uint8_t> bytes) : bytes_(bytes) {}

    uint32_t read(unsigned count) {
        uint32_t result = 0;
        while (count--) {
            if (remaining_ == 0) {
                if (zeros_ == 2 && !bytes_.empty() && bytes_.front() == 3) {
                    bytes_ = bytes_.subspan(1);
                    zeros_ = 0;
                }
                if (bytes_.empty()) {
                    valid = false;
                    return 0;
                }
                byte_ = bytes_.front();
                bytes_ = bytes_.subspan(1);
                zeros_ = byte_ ? 0 : (zeros_ < 2 ? zeros_ + 1 : 2);
                remaining_ = 8;
            }
            result = (result << 1) | ((byte_ >> --remaining_) & 1);
        }
        return result;
    }

    uint32_t ue() {
        unsigned zeros = 0;
        while (valid && read(1) == 0) {
            if (++zeros > 31)
                valid = false;
        }
        return valid ? ((1u << zeros) - 1 + read(zeros)) : 0;
    }

    bool valid = true;

private:
    std::span<const uint8_t> bytes_;
    unsigned zeros_ = 0, remaining_ = 0, byte_ = 0;
};

inline std::optional<Dimensions> cropped(Bits& b, uint64_t width, uint64_t height, unsigned chroma,
                                         unsigned fieldFactor) {
    if (b.read(1)) {
        const uint64_t left = b.ue(), right = b.ue(), top = b.ue(), bottom = b.ue();
        const auto dx = (left + right) * (chroma == 1 || chroma == 2 ? 2 : 1);
        const auto dy = (top + bottom) * (chroma == 1 ? 2 : 1) * fieldFactor;
        if (dx >= width || dy >= height)
            return {};
        width -= dx;
        height -= dy;
    }
    if (!b.valid || !width || !height || width > INT32_MAX || height > INT32_MAX)
        return {};
    return Dimensions{static_cast<int>(width), static_cast<int>(height)};
}

inline bool extendedAvcProfile(unsigned profile) {
    switch (profile) {
    // clang-format off
    case 44: case 83: case 86: case 100: case 110: case 118: case 122: case 128:
    case 134: case 135: case 138: case 139: case 144: case 244: return true;
    // clang-format on
    default: return false;
    }
}

inline std::optional<Dimensions> avc(Bits& b) {
    const auto profile = b.read(8);
    b.read(16);  // constraint flags and level
    b.ue();  // SPS id
    unsigned chroma = 1;
    if (extendedAvcProfile(profile)) {
        chroma = b.ue();
        if (chroma > 3)
            return {};
        const bool separatePlanes = chroma == 3 && b.read(1);
        b.ue();
        b.ue();
        b.read(1);  // bit depths and transform bypass flag
        if (b.read(1)) {
            for (unsigned i = 0; i < (chroma == 3 ? 12u : 8u); ++i) {
                if (!b.read(1))
                    continue;
                unsigned last = 8, next = 8;
                for (int j = 0; j < (i < 6 ? 16 : 64); ++j) {
                    if (next) {
                        const auto code = b.ue();  // signed Exp-Golomb delta_scale
                        const auto delta = (code & 1) ? code / 2 + 1 : 0u - code / 2;
                        next = (last + delta) & 255;
                    }
                    if (next)
                        last = next;
                }
            }
        }
        if (separatePlanes)
            chroma = 0;
    }
    b.ue();  // log2_max_frame_num_minus4
    const auto order = b.ue();
    if (order == 0)
        b.ue();
    else if (order == 1) {
        b.read(1);
        b.ue();
        b.ue();
        const auto offsets = b.ue();
        if (offsets > 255)
            return {};
        for (unsigned i = 0; i < offsets; ++i)
            b.ue();
    } else if (order != 2)
        return {};
    b.ue();
    b.read(1);  // reference frames and gaps flag
    const uint64_t width = (uint64_t(b.ue()) + 1) * 16;
    const uint64_t mapHeight = (uint64_t(b.ue()) + 1) * 16;
    const unsigned fieldFactor = b.read(1) ? 1 : 2;
    if (fieldFactor == 2)
        b.read(1);
    b.read(1);  // direct_8x8_inference_flag
    return cropped(b, width, mapHeight * fieldFactor, chroma, fieldFactor);
}

inline std::optional<Dimensions> hevc(Bits& b) {
    b.read(4);  // sps_video_parameter_set_id
    const auto layers = b.read(3);
    if (layers > 6)
        return {};
    b.read(1);  // sps_temporal_id_nesting_flag
    b.read(88);  // general_profile_tier_level without level_idc
    b.read(8);   // general_level_idc
    unsigned profile[7]{};
    for (unsigned i = 0; i < layers; ++i) {
        profile[i] = b.read(1);
        b.read(1);
    }
    if (layers)
        b.read(2 * (8 - layers));
    for (unsigned i = 0; i < layers; ++i) {
        if (profile[i])
            b.read(88);
        b.read(8);
    }
    b.ue();  // sps_seq_parameter_set_id
    auto chroma = b.ue();
    if (chroma > 3)
        return {};
    if (chroma == 3 && b.read(1))
        chroma = 0;
    const auto width = b.ue(), height = b.ue();
    return cropped(b, width, height, chroma, 1);
}

inline std::optional<Dimensions> dimensions(Codec codec, std::span<const uint8_t> frame) {
    // Raw AV1/VP9 access units do not carry Annex B parameter sets; the Android
    // MediaCodec head does not advertise those codecs yet and refuses to
    // guess dimensions from unrelated bytes.
    if (codec != Codec::H264 && codec != Codec::Hevc)
        return {};
    // Find 00 00 01 within either length of Annex B start code.
    auto start = [&](size_t from) {
        while (from + 2 < frame.size()) {
            if (!frame[from] && !frame[from + 1] && frame[from + 2] == 1)
                return from;
            ++from;
        }
        return frame.size();
    };
    for (size_t pos = start(0); pos < frame.size();) {
        const size_t header = pos + 3;
        if (header == frame.size())
            break;
        const bool isAvc = codec == Codec::H264;
        const unsigned type = isAvc ? frame[header] & 31 : (frame[header] >> 1) & 63;
        // The host emits parameter sets before the first coded slice.
        if (isAvc ? (type >= 1 && type <= 5) : (type >= 0 && type <= 31))
            break;
        pos = start(header);
        if (type != (isAvc ? 7u : 33u))
            continue;
        const size_t payload = header + (isAvc ? 1 : 2);
        size_t end = pos;
        while (end > payload && frame[end - 1] == 0)
            --end;
        if (end <= payload)
            return {};
        Bits bits(frame.subspan(payload, end - payload));
        return isAvc ? avc(bits) : hevc(bits);
    }
    return {};
}

}  // namespace remoteflash::sps
