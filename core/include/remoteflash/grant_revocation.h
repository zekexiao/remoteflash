#pragma once
#include "remoteflash/session_grant.h"

namespace remoteflash::relay {
using Jti = std::array<uint8_t, 16>;
using LeaseRecord = std::array<uint8_t, 103>;
// TFR3 | type | device[9] | JTI[16] | active | unix LE64 | signature[64].
inline LeaseRecord leaseRecord(Type type, const std::array<uint8_t, kIdSize>& device, const Jti& id, bool active,
                               uint64_t issued, const uint8_t* secret) {
    LeaseRecord record{};
    std::memcpy(record.data(), kMagic, 4);
    record[4] = static_cast<uint8_t>(type);
    std::memcpy(record.data() + 5, device.data(), device.size());
    std::memcpy(record.data() + 14, id.data(), id.size());
    record[30] = active;
    for (unsigned i = 0; i < 8; ++i)
        record[31 + i] = static_cast<uint8_t>(issued >> (i * 8));
    if (!identitySign(record.data() + 39, std::span(record).first(39), secret))
        return {};
    return record;
}
inline bool readRevocation(std::span<const uint8_t> record, const GrantBinding& binding, uint64_t now, Jti& id) {
    if (record.size() != 103 || !isControl(record.data(), record.size()) ||
        record[4] != static_cast<uint8_t>(Type::RevokeGrant) || record[30] != 0 ||
        std::memcmp(record.data() + 5, binding.device.data(), kIdSize))
        return false;
    const auto issued = readLe64(record.data() + 31);
    if ((issued > now ? issued - now : now - issued) > 30 ||
        !identityVerify(record.data() + 39, record.first(39), binding.issuerKey.data()))
        return false;
    std::memcpy(id.data(), record.data() + 14, id.size());
    return true;
}
} // namespace remoteflash::relay
