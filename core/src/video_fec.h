#pragma once

#include <algorithm>
#include <cstdint>
#include <cstring>
#include <span>

#if defined(__SSE2__) || defined(_M_X64)
#include <emmintrin.h>
#endif

#include "remoteflash/protocol.h"

namespace remoteflash {

// Each group contains full-size fragments, except possibly the last one.
// Every group gets one parity fragment, including a trailing singleton (its
// parity is an exact duplicate of that fragment). Protecting a one-fragment
// frame matters on lossy links: a frame that vanishes entirely cannot be
// NACKed because the receiver never learns its frame id.
inline uint16_t fecParityCount(size_t fragments, uint16_t groupSize) {
    return groupSize >= kFecGroupMin && fragments >= 1 ? static_cast<uint16_t>((fragments + groupSize - 1) / groupSize)
                                                       : 0;
}

// Non-overlapping buffers, possibly unaligned. The shorter input is implicitly
// zero-padded. A short output only needs the prefix of the XOR.
inline void xorVideoBytes(std::span<uint8_t> dst, std::span<const uint8_t> src) {
    const size_t n = std::min(dst.size(), src.size());
    size_t i = 0;
#if defined(__SSE2__) || defined(_M_X64)
    // x64 guarantees SSE2. Never read past the short final fragment.
    for (; i + 16 <= n; i += 16) {
        auto* out = reinterpret_cast<__m128i*>(dst.data() + i);
        const auto* in = reinterpret_cast<const __m128i*>(src.data() + i);
        _mm_storeu_si128(out, _mm_xor_si128(_mm_loadu_si128(out), _mm_loadu_si128(in)));
    }
#endif
    for (; i + sizeof(uint64_t) <= n; i += sizeof(uint64_t)) {
        uint64_t a, b;
        std::memcpy(&a, dst.data() + i, sizeof(a));
        std::memcpy(&b, src.data() + i, sizeof(b));
        a ^= b;
        std::memcpy(dst.data() + i, &a, sizeof(a));
    }
    for (; i < n; ++i)
        dst[i] ^= src[i];
}

}  // namespace remoteflash
