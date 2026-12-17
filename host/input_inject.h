#pragma once

#include <atomic>
#include <cstdint>

#include "media/media.h"

namespace remoteflash {
struct InputOpMsg;
}

// Tag written into dwExtraInfo of every injected input event. A client running
// on the same desktop as the host (loopback testing) receives the host's own
// injected clicks and input; without the tag the client would send them
// straight back and the two sides would ping-pong clicks forever. Avalonia
// leaves the extra info untouched, so InjectedInput.IsEcho() can recognise
// and drop the echo.
inline constexpr uintptr_t kInjectedInputTag = 0x52464C4D;  // 'RFLM'

extern std::atomic<uint64_t> g_inpMoves;
extern std::atomic<uint64_t> g_inpButtons;
extern std::atomic<uint64_t> g_inpKeys;

// v3 injection: the network thread owns the InputPipeline and calls these on
// the host. Coordinates are normalized 0..65535 over the captured monitor
// `mon` (pixel space shared with the capture backend; on Windows thanks to
// Per-Monitor V2 awareness). Shared state calls SendInput on Windows and
// XTest on Linux/X11.

// One executed InputOp of a session.
void injectInputOp(uint64_t sessionId, const remoteflash::InputOpMsg& op, const remoteflash::media::DisplayBounds& mon);

// Realtime pointer move already normalized to 0..65535 over the monitor.
void injectPointerMove(uint16_t x, uint16_t y, const remoteflash::media::DisplayBounds& mon);

// Release every key/button held down by `sessionId` that no other session still
// holds (activation change, focus loss, session teardown).
void injectReleaseAllHeld(uint64_t sessionId);

// Ctrl+V for a validated versioned paste.
void injectPasteShortcut();
