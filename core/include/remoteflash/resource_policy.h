#pragma once

#include <algorithm>
#include <array>
#include <cstdint>
#include <cstring>
#include <span>
#include <utility>

#include "remoteflash/session_grant.h"

namespace remoteflash {

// RFP1 | device[9] | raw host key[32] | serial, issued, expires (LE64)
// | flags LE32 | LAN/P2P/relay (5 LE32 each) | 12 LE64 quotas | Ed25519[64].
// All ones means unlimited. Zero is a real ceiling, including for rates.
struct ResourcePolicy {
    enum Flag : unsigned {
        Accept,
        Input,
        Keyboard,
        Mouse,
        Ime,
        ClipboardRead,
        ClipboardWrite,
        Upload,
        Download,
        Browse,
        RemoveFile,
        Rename,
        Mkdir,
        Audio,
        Hevc,
        H264,
        Chroma444,
        Chroma420,
        Original,
        Quality,
        CustomFps,
        Lan,
        P2p,
        Relay,
        LanAudio,
        P2pAudio,
        RelayAudio,
        // Appended so older signed policies leave them clear (deny) instead of
        // shifting existing bit positions. New masters encode them from plan
        // limits (and keep them denied by default when legacy codecs are).
        Av1,
        Vp9
    };
    enum Quota : unsigned {
        Incoming,
        PerDevice,
        RelaySessions,
        Duration,
        Idle,
        SessionKbps,
        FileBytes,
        BatchBytes,
        UploadKbps,
        DownloadKbps,
        DailyBytes,
        MonthlyBytes,
        Count
    };
    struct Path {
        uint32_t video = UINT32_MAX, fps = UINT32_MAX, width = UINT32_MAX, height = UINT32_MAX, file = UINT32_MAX;
        bool operator==(const Path&) const = default;
        std::pair<int, int> scaledSize(int sourceWidth, int sourceHeight) const {
            if (sourceWidth < 2 || sourceHeight < 2 || width < 2 || height < 2)
                return {};
            double scale = std::min({1.0, double(width) / sourceWidth, double(height) / sourceHeight});
            // Original controls the client's choice. Only explicit dimensions
            // impose a host scaling ceiling. Both axes must be even for NV12.
            return {std::max(2, static_cast<int>(sourceWidth * scale) & ~1),
                    std::max(2, static_cast<int>(sourceHeight * scale) & ~1)};
        }
    };
    uint64_t serial = 0, issued = 0, expires = 0;
    uint32_t flags = UINT32_MAX;
    std::array<Path, 3> paths{};
    std::array<uint64_t, Count> limits{};
    ResourcePolicy() { limits.fill(UINT64_MAX); }
    bool has(unsigned flag) const { return (flags & (1u << flag)) != 0; }
    bool audio(unsigned path) const { return has(Audio) && has(LanAudio + path); }
    bool live(uint64_t now) const { return serial && issued <= now && now < expires; }
    uint32_t allow() const {
        uint32_t mask = 0;
        if (has(Input)) {
            if (has(Keyboard))
                mask |= kCapKeyPhysical;
            if (has(Mouse))
                mask |= kCapPointer;
            if (has(Ime))
                mask |= kCapTextEdit;
            if (has(Keyboard) && has(ClipboardWrite))
                mask |= kCapPasteVersioned;
        }
        if (has(ClipboardRead))
            mask |= kCapClipFromHost;
        if (has(ClipboardWrite))
            mask |= kCapClipToHost;
        if (has(Upload) && limits[UploadKbps])
            mask |= kCapFileUpload;
        if (has(Browse) || (has(Download) && limits[DownloadKbps]))
            mask |= kCapFileBrowse;
        if (has(RemoveFile) || has(Rename) || has(Mkdir))
            mask |= kCapFileModify;
        return mask;
    }
    Path ceiling(unsigned route) const {
        auto result = paths[route];
        if (route == 2 && limits[SessionKbps] < result.video)
            result.video = static_cast<uint32_t>(limits[SessionKbps]);
        return result;
    }
    // A zero quota denies the route. Never serialize that as an uncapped MediaInfo.
    bool videoEnabled(unsigned route) const {
        const auto path = ceiling(route);
        return has(Lan + route) && path.video && path.fps && path.width >= 2 && path.height >= 2;
    }
    MediaInfoMsg media(MediaInfoMsg info, unsigned path) const {
        const auto p = ceiling(path);
        if (!has(Hevc))
            info.codecCaps &= ~kCodecCapHevc;
        if (!has(H264))
            info.codecCaps &= ~kCodecCapH264;
        if (!has(Av1))
            info.codecCaps &= ~kCodecCapAv1;
        if (!has(Vp9))
            info.codecCaps &= ~kCodecCapVp9;
        if (!has(Chroma444))
            info.chromaCaps &= ~kChromaCapYuv444;
        if (!has(Chroma420))
            info.chromaCaps &= kChromaCapYuv444;
        if (!has(Original))
            info.policyOptions &= ~kMediaOriginal;
        if (!has(Quality))
            info.policyOptions &= ~kMediaCustomQuality;
        if (!has(CustomFps))
            info.policyOptions &= ~kMediaCustomFps;
        if (p.fps != UINT32_MAX && (!info.maxFps || p.fps < info.maxFps))
            info.maxFps = static_cast<uint16_t>(std::min<uint32_t>(p.fps, UINT16_MAX));
        if (!info.maxVideoKbps)
            info.maxVideoKbps = uint32_t{info.maxBitrateMbps} * 1000;
        if (p.video && p.video != UINT32_MAX && (!info.maxVideoKbps || p.video < info.maxVideoKbps))
            info.maxVideoKbps = p.video;
        if (info.maxVideoKbps)
            info.maxBitrateMbps = static_cast<uint16_t>(std::clamp<uint32_t>(info.maxVideoKbps / 1000, 1, UINT16_MAX));
        return info;
    }
    static std::array<uint8_t, relay::kResourcePolicyAckSize> acknowledgement(std::span<const uint8_t> bytes,
                                                                              const uint8_t* secretKey, bool applied) {
        std::array<uint8_t, relay::kResourcePolicyAckSize> ack{};
        if (bytes.size() != Size)
            return ack;
        std::memcpy(ack.data(), relay::kMagic, 4);
        ack[4] = static_cast<uint8_t>(relay::Type::ResourcePolicyAck);
        std::memcpy(ack.data() + 5, bytes.data() + 4, relay::kIdSize);
        std::memcpy(ack.data() + 14, bytes.data() + 45, 8);
        ack[22] = applied ? 0 : 1;
        if (!identitySign(ack.data() + 23, std::span(ack).first(23), secretKey))
            return {};
        return ack;
    }
    bool clientCompatible(MediaInfoMsg host, unsigned route, uint8_t caps) const {
        const auto available = media(host, route);
        if (!available.codecCaps || !available.chromaCaps)
            return false;
        if (!caps)
            return (available.codecCaps & (kCodecCapH264 | kCodecCapHevc)) != 0;
        const uint8_t codecs = static_cast<uint8_t>(available.codecCaps & caps);
        if (!codecs)
            return false;
        // When the policy permits 4:2:0 the host can avoid sending 4:4:4 to a
        // client that cannot decode it. If only 4:4:4 is deliverable, the
        // client must advertise 4:4:4 for a codec the host can actually send.
        if (available.chromaCaps & kChromaCapYuv420)
            return true;
        return ((codecs & kCodecCapH264) && codecCapsSupport444(caps, Codec::H264)) ||
               ((codecs & kCodecCapHevc) && codecCapsSupport444(caps, Codec::Hevc));
    }
    template <class Apply>
    std::optional<bool> applyAuthenticated(std::span<const uint8_t> bytes, const GrantBinding& binding, uint64_t now,
                                           uint64_t floor, Apply apply) const {
        auto candidate = *this;
        if (!candidate.install(bytes, binding, now) || candidate.serial < floor)
            return std::nullopt;
        return apply(candidate);
    }
    static constexpr size_t Size = 73 + 60 + Count * 8 + 64;
    bool install(std::span<const uint8_t> bytes, const GrantBinding& binding, uint64_t now) {
        if (bytes.size() != Size || std::memcmp(bytes.data(), "RFP1", 4) ||
            std::memcmp(bytes.data() + 4, binding.device.data(), 9) ||
            grantHash(bytes.subspan(13, 32)) != binding.host ||
            !identityVerify(bytes.data() + Size - 64, bytes.first(Size - 64), binding.issuerKey.data()))
            return false;
        ResourcePolicy next;
        next.serial = relay::readLe64(bytes.data() + 45);
        next.issued = relay::readLe64(bytes.data() + 53);
        next.expires = relay::readLe64(bytes.data() + 61);
        if (!next.live(now) || next.expires - next.issued > 45 || next.serial < serial || next.issued < issued ||
            (next.serial == serial && next.expires < expires))
            return false;
        auto src = bytes.data() + 69;
        auto word = [&]() {
            const uint32_t v = relay::readLe16(src) | (uint32_t{relay::readLe16(src + 2)} << 16);
            src += 4;
            return v;
        };
        next.flags = word();
        for (auto& p : next.paths)
            p = {word(), word(), word(), word(), word()};
        for (auto& n : next.limits) {
            n = relay::readLe64(src);
            src += 8;
        }
        if (serial == next.serial && (flags != next.flags || paths != next.paths || limits != next.limits))
            return false;
        *this = next;
        return true;
    }
};

}  // namespace remoteflash
