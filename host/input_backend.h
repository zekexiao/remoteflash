#pragma once

#include <algorithm>
#include <cstdint>
#include <string>

#include "input_inject.h"
#include "remoteflash/hid_keyboard.h"

namespace input_backend {

constexpr int pointerPixel(uint16_t normalized, int extent) {
    return static_cast<int>((static_cast<int64_t>(normalized) * std::max(0, extent - 1) + 32767) / 65535);
}

bool available();
void flush();
int keyCodeFor(const remoteflash::HidScanMap& key);
void keyEvent(int code, bool down);
void moveAbsolute(uint16_t x, uint16_t y, const remoteflash::media::DisplayBounds& mon);
void sendMouseButton(uint8_t button, bool down);
void wheel(int clicksX, int clicksY);
void typeUnicode(const std::string& utf8, bool keysHeld);
void editKey(uint8_t action);

// Secure Attention Sequence (Ctrl+Alt+Del). Only the Windows service host can
// raise it: the host asks its parent service over stdout, and the service calls
// SendSAS while impersonating the console session token.
void setSecureAttentionRelay(bool enabled);
bool secureAttentionAvailable();
bool sendSecureAttention();

}  // namespace input_backend
