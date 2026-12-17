#include <X11/XKBlib.h>
#include <X11/Xlib.h>
#include <X11/Xutil.h>
#include <X11/extensions/XTest.h>
#include <X11/keysym.h>
// X.h defines CursorShape as a plain macro, which collides with the protocol enum.
#undef CursorShape

#include <algorithm>
#include <cstdint>
#include <string>

#include "input_backend.h"
#include "remoteflash/log.h"
#include "remoteflash/protocol.h"
#include "x11_display.h"

using namespace remoteflash;

namespace {

// XTest injection on the network thread's own X connection. Keys are sent as
// physical keycodes (evdev code + 8, the layout every current Xorg/Xvfb uses),
// so the host's keyboard layout decides the produced character exactly like
// it does for a local keyboard.
struct XInput {
    x11::DisplayConnection dpy;
    bool usable = false;
    KeyCode scratch = 0;  // unmapped keycode borrowed to type arbitrary Unicode

    XInput() {
        if (!dpy) {
            remoteflash::log::error("input: cannot open X display\n");
            return;
        }
        int ev = 0, err = 0, major = 0, minor = 0;
        if (!XTestQueryExtension(dpy.get(), &ev, &err, &major, &minor)) {
            remoteflash::log::error("input: the X server has no XTEST extension\n");
            return;
        }
        usable = true;
        int minCode = 0, maxCode = 0;
        XDisplayKeycodes(dpy.get(), &minCode, &maxCode);
        int perCode = 0;
        KeySym* syms = XGetKeyboardMapping(dpy.get(), static_cast<KeyCode>(minCode), maxCode - minCode + 1, &perCode);
        if (syms) {
            for (int code = maxCode; code >= minCode && !scratch; --code) {
                bool empty = true;
                for (int i = 0; i < perCode; ++i)
                    empty &= syms[(code - minCode) * perCode + i] == NoSymbol;
                if (empty)
                    scratch = static_cast<KeyCode>(code);
            }
            XFree(syms);
        }
    }
};

XInput& x() {
    static XInput input;
    return input;
}

}  // namespace

namespace input_backend {

bool available() {
    return x().usable;
}

void setSecureAttentionRelay(bool) {}

bool secureAttentionAvailable() {
    return false;
}

bool sendSecureAttention() {
    return false;
}

int keyCodeFor(const HidScanMap& m) {
    const int evdev = hidScanToEvdev(m.scan, m.ext != 0);
    return evdev > 0 ? static_cast<KeyCode>(evdev + 8) : 0;
}

void flush() {
    if (x().usable)
        XFlush(x().dpy.get());
}

void moveAbsolute(uint16_t px, uint16_t py, const media::DisplayBounds& mon) {
    if (!x().usable)
        return;
    const int ax = mon.left + pointerPixel(px, mon.right - mon.left);
    const int ay = mon.top + pointerPixel(py, mon.bottom - mon.top);
    // Screen -1 means "the screen the pointer is on"; root coordinates span
    // every monitor of the X screen.
    XTestFakeMotionEvent(x().dpy.get(), -1, ax, ay, CurrentTime);
    flush();
}

static void rawButton(unsigned xButton, bool down) {
    XTestFakeButtonEvent(x().dpy.get(), xButton, down ? True : False, CurrentTime);
}

void sendMouseButton(uint8_t button, bool down) {
    // left, right, middle, back (X1), forward (X2)
    static const unsigned xButtons[] = {1, 3, 2, 8, 9};
    rawButton(xButtons[button], down);
    flush();
    ++g_inpButtons;
}

void keyEvent(int code, bool down) {
    if (!code || !x().usable)
        return;
    XTestFakeKeyEvent(x().dpy.get(), code, down ? True : False, CurrentTime);
    ++g_inpKeys;
}

static void tapKeySym(KeySym sym) {
    Display* d = x().dpy.get();
    if (const KeyCode code = XKeysymToKeycode(d, sym)) {
        XTestFakeKeyEvent(d, code, True, CurrentTime);
        XTestFakeKeyEvent(d, code, False, CurrentTime);
    }
}

// Types one Unicode scalar. Characters reachable on the current layout use
// their own key (with Shift for level 2); anything else is bound to the spare
// keycode for the duration of the tap, the same technique xdotool uses.
static void typeCodepoint(uint32_t cp, bool keysHeld) {
    Display* d = x().dpy.get();
    if (cp == '\b') {
        tapKeySym(XK_BackSpace);
        return;
    }
    if (cp == '\t') {
        tapKeySym(XK_Tab);
        return;
    }
    if (cp == '\r' || cp == '\n') {
        tapKeySym(XK_Return);
        return;
    }
    if (cp < 0x20 || cp == 0x7F)
        return;
    const KeySym sym = (cp < 0x100) ? static_cast<KeySym>(cp) : static_cast<KeySym>(0x01000000u | cp);
    const KeyCode code = XKeysymToKeycode(d, sym);
    if (code && !keysHeld) {
        const KeySym level0 = XkbKeycodeToKeysym(d, code, 0, 0);
        const KeySym level1 = XkbKeycodeToKeysym(d, code, 0, 1);
        // Caps Lock swaps the levels of a lower/upper case pair.
        KeySym lower = 0, upper = 0;
        XConvertCase(level0, &lower, &upper);
        XkbStateRec state{};
        const bool capsSwap = lower != upper && level0 == lower && level1 == upper &&
                              XkbGetState(d, XkbUseCoreKbd, &state) == Success && (state.locked_mods & LockMask);
        const KeySym plain = capsSwap ? level1 : level0;
        const KeySym shifted = capsSwap ? level0 : level1;
        if (plain == sym) {
            XTestFakeKeyEvent(d, code, True, CurrentTime);
            XTestFakeKeyEvent(d, code, False, CurrentTime);
            return;
        }
        if (shifted == sym) {
            const KeyCode shift = XKeysymToKeycode(d, XK_Shift_L);
            XTestFakeKeyEvent(d, shift, True, CurrentTime);
            XTestFakeKeyEvent(d, code, True, CurrentTime);
            XTestFakeKeyEvent(d, code, False, CurrentTime);
            XTestFakeKeyEvent(d, shift, False, CurrentTime);
            return;
        }
    }
    const KeyCode scratch = x().scratch;
    if (!scratch)
        return;
    KeySym pair[2] = {sym, sym};
    XChangeKeyboardMapping(d, scratch, 2, pair, 1);
    XSync(d, False);
    XTestFakeKeyEvent(d, scratch, True, CurrentTime);
    XTestFakeKeyEvent(d, scratch, False, CurrentTime);
    XSync(d, False);
    KeySym none[2] = {NoSymbol, NoSymbol};
    XChangeKeyboardMapping(d, scratch, 2, none, 1);
}

void typeUnicode(const std::string& utf8, bool keysHeld) {
    if (!x().usable)
        return;
    const auto* s = reinterpret_cast<const unsigned char*>(utf8.data());
    const size_t n = utf8.size();
    for (size_t i = 0; i < n;) {
        uint32_t cp = s[i];
        int len = 1;
        if (cp >= 0xF0 && i + 3 < n) {
            cp = ((cp & 0x07) << 18) | ((s[i + 1] & 0x3F) << 12) | ((s[i + 2] & 0x3F) << 6) | (s[i + 3] & 0x3F);
            len = 4;
        } else if (cp >= 0xE0 && i + 2 < n) {
            cp = ((cp & 0x0F) << 12) | ((s[i + 1] & 0x3F) << 6) | (s[i + 2] & 0x3F);
            len = 3;
        } else if (cp >= 0xC0 && i + 1 < n) {
            cp = ((cp & 0x1F) << 6) | (s[i + 1] & 0x3F);
            len = 2;
        } else if (cp >= 0x80) {
            cp = 0xFFFD;
        }
        i += static_cast<size_t>(len);
        typeCodepoint(cp, keysHeld);
        ++g_inpKeys;
    }
    flush();
}

void editKey(uint8_t action) {
    if (!x().usable)
        return;
    KeySym sym = XK_BackSpace;
    if (action == static_cast<uint8_t>(EditAction::Enter))
        sym = XK_Return;
    else if (action == static_cast<uint8_t>(EditAction::Tab))
        sym = XK_Tab;
    tapKeySym(sym);
    flush();
    ++g_inpKeys;
}

static void wheelClicks(int clicks, unsigned positiveButton, unsigned negativeButton) {
    const unsigned b = clicks > 0 ? positiveButton : negativeButton;
    for (int i = 0; i < std::abs(clicks); ++i) {
        rawButton(b, true);
        rawButton(b, false);
    }
}

void wheel(int clicksX, int clicksY) {
    // Positive dy scrolls away from the user (X button 4), positive dx to the right (7).
    wheelClicks(clicksY, 4, 5);
    wheelClicks(clicksX, 7, 6);
    flush();
}

}  // namespace input_backend
