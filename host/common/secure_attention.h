#pragma once

#include <cstdint>

// Pure rules for software Secure Attention Sequence (Ctrl+Alt+Del) support on
// Windows. Kept here so the host, the service and the unit tests agree on the
// same decision.
namespace remoteflash::host {

// HKLM\SOFTWARE\Microsoft\Windows\CurrentVersion\Policies\System
// SoftwareSASGeneration: 0 none, 1 services, 2 Ease of Access, 3 both.
inline bool softwareSasPolicyAllowsServices(std::uint32_t generation) {
    return generation == 1 || generation == 3;
}

// A host launched by the service can only ask for a SAS when the service has
// the relay configured, sas.dll exports SendSAS and the machine policy lets
// services simulate the sequence. The policy is read, never modified.
inline bool secureAttentionAvailable(bool serviceRelayConfigured, bool sasDllAvailable, bool policyAllowsServices) {
    return serviceRelayConfigured && sasDllAvailable && policyAllowsServices;
}

}  // namespace remoteflash::host
