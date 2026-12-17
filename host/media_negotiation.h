#pragma once

#include <cstdint>
#include <optional>

#include "media/media.h"
#include "remoteflash/protocol.h"

namespace remoteflash::host {

// Host policy/state relevant to selecting a deliverable media requirement.
// allowChroma444 includes both policy and runtime availability.
struct MediaNegotiationPolicy {
    bool allowH264 = true;
    bool allowHevc = true;
    bool allowChroma420 = true;
    bool allowChroma444 = true;
};

struct MediaRequirement {
    Codec codec = Codec::Hevc;
    media::ChromaMode chroma = media::ChromaMode::Yuv420;
};

inline bool codecAllowedByPolicy(Codec codec, const MediaNegotiationPolicy& policy) {
    return codec == Codec::Hevc ? policy.allowHevc : policy.allowH264;
}

inline bool hostEncoderSupportsCodec(Codec codec, const media::EncoderCaps& caps) {
    return (caps.codecs & (codec == Codec::Hevc ? kCodecCapHevc : kCodecCapH264)) != 0;
}

inline bool clientSupportsCodec(Codec codec, uint8_t clientCaps) {
    return clientCaps == 0 || (clientCaps & (codec == Codec::Hevc ? kCodecCapHevc : kCodecCapH264)) != 0;
}

// 4:4:4 needs an encoder that can produce it, policy/runtime permission, and a
// client claim for the codec that was actually selected.
inline bool chroma444Usable(const media::EncoderCaps& caps, uint8_t clientCaps, bool allowed, Codec codec) {
    return allowed && caps.chroma444 && codecCapsSupport444(clientCaps, codec);
}

inline bool grayChromaRequested(bool configured, media::ChromaMode configuredChroma, uint8_t pref) {
    return configured ? configuredChroma == media::ChromaMode::Gray : pref == kMediaChromaGray;
}

inline bool codecCanDeliver(Codec codec, const media::EncoderCaps& caps, uint8_t clientCaps,
                            const MediaNegotiationPolicy& policy, bool grayRequested) {
    if (!codecAllowedByPolicy(codec, policy) || !hostEncoderSupportsCodec(codec, caps) ||
        !clientSupportsCodec(codec, clientCaps))
        return false;
    // Removing 4:2:0 forces a 4:4:4 stream, except when the client explicitly
    // selected Gray (which remains Gray). Otherwise the codec must be one the
    // client can decode in 4:4:4.
    if (policy.allowChroma420 || grayRequested)
        return true;
    return chroma444Usable(caps, clientCaps, policy.allowChroma444, codec);
}

// Resolves the client's codec requirement against the host encoder probe,
// policy restrictions and the codec capability bits advertised in Hello
// (0 = unrestricted). Returns nullopt when no codec can deliver a legal stream.
inline std::optional<Codec> resolveMediaCodec(bool configured, Codec configuredCodec, const media::EncoderCaps& caps,
                                              uint8_t clientCaps, uint8_t pref, const MediaNegotiationPolicy& policy,
                                              bool grayRequested) {
    const auto tryCodec = [&](Codec codec) -> std::optional<Codec> {
        if (codecCanDeliver(codec, caps, clientCaps, policy, grayRequested))
            return codec;
        return std::nullopt;
    };
    if (configured) {
        if (auto picked = tryCodec(configuredCodec))
            return picked;
    }
    if (pref == static_cast<uint8_t>(Codec::H264) || pref == static_cast<uint8_t>(Codec::Hevc)) {
        if (auto picked = tryCodec(static_cast<Codec>(pref)))
            return picked;
    }
    if (auto picked = tryCodec(Codec::Hevc))
        return picked;
    if (auto picked = tryCodec(Codec::H264))
        return picked;
    // An empty probe mask means probing produced no codec bits; keep trying the
    // configured/default codec when 4:2:0 is permitted and policy/client allow it.
    if (caps.codecs == 0 && policy.allowChroma420) {
        const auto fallbackOk = [&](Codec codec) {
            return codecAllowedByPolicy(codec, policy) && clientSupportsCodec(codec, clientCaps);
        };
        if (configured && fallbackOk(configuredCodec))
            return configuredCodec;
        if (pref == static_cast<uint8_t>(Codec::H264) || pref == static_cast<uint8_t>(Codec::Hevc)) {
            const Codec want = static_cast<Codec>(pref);
            if (fallbackOk(want))
                return want;
        }
        if (fallbackOk(Codec::Hevc))
            return Codec::Hevc;
        if (fallbackOk(Codec::H264))
            return Codec::H264;
    }
    return std::nullopt;
}

// Resolves chroma for the already-selected codec. Returns nullopt when policy
// removed 4:2:0 and 4:4:4 cannot be delivered; Gray remains Gray.
inline std::optional<media::ChromaMode> resolveMediaChroma(bool configured, media::ChromaMode configuredChroma,
                                                           const media::EncoderCaps& caps, uint8_t clientCaps,
                                                           uint8_t pref, const MediaNegotiationPolicy& policy,
                                                           Codec codec) {
    const bool usable444 = chroma444Usable(caps, clientCaps, policy.allowChroma444, codec);
    const auto finalize = [&](media::ChromaMode requested) -> std::optional<media::ChromaMode> {
        if (requested == media::ChromaMode::Yuv444)
            requested = usable444 ? media::ChromaMode::Yuv444 : media::ChromaMode::Yuv420;
        if (requested == media::ChromaMode::Yuv420 && !policy.allowChroma420)
            return usable444 ? std::optional<media::ChromaMode>{media::ChromaMode::Yuv444} : std::nullopt;
        return requested;
    };
    if (configured)
        return finalize(configuredChroma);
    switch (pref) {
    case kMediaChromaGray: return media::ChromaMode::Gray;
    case kMediaChromaYuv444: return finalize(media::ChromaMode::Yuv444);
    default: return finalize(media::ChromaMode::Yuv420);
    }
}

inline std::optional<MediaRequirement> resolveMediaRequirement(bool codecConfigured, Codec configuredCodec,
                                                               bool chromaConfigured,
                                                               media::ChromaMode configuredChroma,
                                                               const media::EncoderCaps& caps, uint8_t clientCaps,
                                                               uint8_t codecPref, uint8_t chromaPref,
                                                               const MediaNegotiationPolicy& policy) {
    const bool gray = grayChromaRequested(chromaConfigured, configuredChroma, chromaPref);
    const auto codec = resolveMediaCodec(codecConfigured, configuredCodec, caps, clientCaps, codecPref, policy, gray);
    if (!codec)
        return std::nullopt;
    const auto chroma =
        resolveMediaChroma(chromaConfigured, configuredChroma, caps, clientCaps, chromaPref, policy, *codec);
    if (!chroma)
        return std::nullopt;
    return MediaRequirement{*codec, *chroma};
}

}  // namespace remoteflash::host
