#pragma once

#include <cstdint>

#include "remoteflash/protocol.h"
#include "service_protocol.h"

namespace remoteflash::host {

// Transient host-local switch mask for one active session. A switch is only a
// restriction: the effective permission is always the intersection of host
// capabilities, the client's Allow, enterprise policy/grant and this mask.
inline constexpr uint32_t kLocalPermissionsDefault = service::kPermissionAll;

inline uint32_t localPermissionAllowBits(uint32_t groups) {
    uint32_t allow = 0;
    if (groups & service::kPermissionControl)
        allow |= kCapKeyPhysical | kCapTextEdit | kCapPointer;
    if (groups & service::kPermissionClipboard)
        allow |= kCapClipToHost | kCapClipFromHost;
    // Versioned paste injects a keyboard shortcut: it depends on both the
    // control and clipboard switches, mirroring the enterprise policy rule.
    if ((groups & service::kPermissionControl) && (groups & service::kPermissionClipboard))
        allow |= kCapPasteVersioned;
    if (groups & service::kPermissionUpload)
        allow |= kCapFileUpload;
    if (groups & service::kPermissionBrowse)
        allow |= kCapFileBrowse;
    if (groups & service::kPermissionModify)
        allow |= kCapFileModify;
    return allow;
}

inline uint32_t applyLocalPermissions(uint32_t baseAllow, uint32_t groups) {
    return baseAllow & localPermissionAllowBits(groups);
}

inline bool localVirtualDisplayAllowed(uint32_t groups) {
    return (groups & service::kPermissionDisplay) != 0;
}

// Virtual display also requires effective keyboard + pointer control; the
// caller passes the intersected effective bits (without the capability-only
// display bit, which never travels in Allow).
inline bool virtualDisplayEffective(uint32_t groups, uint32_t effectiveAllow) {
    constexpr uint32_t required = kCapKeyPhysical | kCapPointer;
    return localVirtualDisplayAllowed(groups) && (effectiveAllow & required) == required;
}

}  // namespace remoteflash::host
