#include "input_backend.h"

#include <windows.h>

#include <algorithm>
#include <atomic>
#include <cstdint>
#include <vector>

#include "remoteflash/log.h"
#include "remoteflash/protocol.h"
#include "secure_attention.h"
#include "utf8_conv.h"

using namespace remoteflash;

namespace input_backend {

namespace {

std::atomic<bool> g_serviceSasRelay{false};

bool softwareSasAllowed() {
    DWORD value = 0;
    DWORD size = sizeof(value);
    const LSTATUS status =
        RegGetValueW(HKEY_LOCAL_MACHINE, L"SOFTWARE\\Microsoft\\Windows\\CurrentVersion\\Policies\\System",
                     L"SoftwareSASGeneration", RRF_RT_REG_DWORD, nullptr, &value, &size);
    return status == ERROR_SUCCESS && remoteflash::host::softwareSasPolicyAllowsServices(value);
}

bool sasDllAvailable() {
    const HMODULE module = LoadLibraryExW(L"sas.dll", nullptr, LOAD_LIBRARY_SEARCH_SYSTEM32);
    if (!module)
        return false;
    const bool available = GetProcAddress(module, "SendSAS") != nullptr;
    FreeLibrary(module);
    return available;
}

}  // namespace

bool available() {
    return true;
}

void setSecureAttentionRelay(bool enabled) {
    g_serviceSasRelay.store(enabled);
}

bool secureAttentionAvailable() {
    return remoteflash::host::secureAttentionAvailable(g_serviceSasRelay.load(), sasDllAvailable(),
                                                       softwareSasAllowed());
}

bool sendSecureAttention() {
    if (!secureAttentionAvailable())
        return false;
    // The service process owns the actual SendSAS call: Windows only honours
    // the sequence when it comes from the service itself (or a uiAccess app),
    // not from a SYSTEM worker launched into the console session.
    remoteflash::log::consoleOnly("@service sas");
    return true;
}

void flush() {}

int keyCodeFor(const HidScanMap& m) {
    return m.scan | (m.ext ? 0x100 : 0);
}

void moveAbsolute(uint16_t x, uint16_t y, const media::DisplayBounds& mon) {
    const LONG vx = GetSystemMetrics(SM_XVIRTUALSCREEN), vy = GetSystemMetrics(SM_YVIRTUALSCREEN);
    const LONG vw = GetSystemMetrics(SM_CXVIRTUALSCREEN), vh = GetSystemMetrics(SM_CYVIRTUALSCREEN);
    const LONG px = mon.left + pointerPixel(x, mon.right - mon.left);
    const LONG py = mon.top + pointerPixel(y, mon.bottom - mon.top);
    const auto absolute = [](LONG pixel, LONG extent) {
        extent = std::max<LONG>(1, extent);
        pixel = std::clamp<LONG>(pixel, 0, extent - 1);
        return static_cast<LONG>((2LL * pixel + 1) * 32768 / extent);
    };
    const LONG ax = absolute(px - vx, vw);
    const LONG ay = absolute(py - vy, vh);
    INPUT in{};
    in.type = INPUT_MOUSE;
    in.mi.dwFlags = MOUSEEVENTF_MOVE | MOUSEEVENTF_ABSOLUTE | MOUSEEVENTF_VIRTUALDESK;
    in.mi.dx = ax;
    in.mi.dy = ay;
    in.mi.dwExtraInfo = kInjectedInputTag;
    SendInput(1, &in, sizeof(in));
}

void sendMouseButton(uint8_t button, bool down) {
    static const DWORD downFlags[] = {MOUSEEVENTF_LEFTDOWN, MOUSEEVENTF_RIGHTDOWN, MOUSEEVENTF_MIDDLEDOWN,
                                      MOUSEEVENTF_XDOWN, MOUSEEVENTF_XDOWN};
    static const DWORD upFlags[] = {MOUSEEVENTF_LEFTUP, MOUSEEVENTF_RIGHTUP, MOUSEEVENTF_MIDDLEUP, MOUSEEVENTF_XUP,
                                    MOUSEEVENTF_XUP};
    INPUT in{};
    in.type = INPUT_MOUSE;
    in.mi.dwFlags = down ? downFlags[button] : upFlags[button];
    in.mi.mouseData = button >= 3 ? (button == 3 ? XBUTTON1 : XBUTTON2) : 0;
    in.mi.dwExtraInfo = kInjectedInputTag;
    SendInput(1, &in, sizeof(in));
    ++g_inpButtons;
}

void keyEvent(int code, bool down) {
    INPUT in{};
    in.type = INPUT_KEYBOARD;
    in.ki.wScan = static_cast<WORD>(code & 0xff);
    in.ki.dwFlags = KEYEVENTF_SCANCODE;
    if (code & 0x100)
        in.ki.dwFlags |= KEYEVENTF_EXTENDEDKEY;
    if (!down)
        in.ki.dwFlags |= KEYEVENTF_KEYUP;
    in.ki.dwExtraInfo = kInjectedInputTag;
    SendInput(1, &in, sizeof(in));
    ++g_inpKeys;
}

void typeUnicode(const std::string& utf8, bool) {
    const std::wstring wide = utf8ToWide(utf8);
    std::vector<INPUT> batch;
    batch.reserve(wide.size() * 2);
    for (const wchar_t ch : wide) {
        WORD vk = 0;
        if (ch == L'\b')
            vk = VK_BACK;
        else if (ch == L'\t')
            vk = VK_TAB;
        else if (ch == L'\r' || ch == L'\n')
            vk = VK_RETURN;
        for (int up = 0; up < 2; ++up) {
            INPUT in{};
            in.type = INPUT_KEYBOARD;
            if (vk) {
                in.ki.wVk = vk;
                in.ki.wScan = static_cast<WORD>(MapVirtualKeyW(vk, MAPVK_VK_TO_VSC));
                in.ki.dwFlags = up ? KEYEVENTF_KEYUP : 0;
            } else {
                in.ki.wScan = ch;
                in.ki.dwFlags = KEYEVENTF_UNICODE | (up ? KEYEVENTF_KEYUP : 0);
            }
            in.ki.dwExtraInfo = kInjectedInputTag;
            batch.push_back(in);
        }
        ++g_inpKeys;
    }
    if (!batch.empty())
        SendInput(static_cast<UINT>(batch.size()), batch.data(), sizeof(INPUT));
}

void editKey(uint8_t action) {
    WORD vk = VK_BACK;
    if (action == static_cast<uint8_t>(EditAction::Enter))
        vk = VK_RETURN;
    else if (action == static_cast<uint8_t>(EditAction::Tab))
        vk = VK_TAB;
    INPUT seq[2]{};
    for (int i = 0; i < 2; ++i) {
        seq[i].type = INPUT_KEYBOARD;
        seq[i].ki.wVk = vk;
        seq[i].ki.wScan = static_cast<WORD>(MapVirtualKeyW(vk, MAPVK_VK_TO_VSC));
        seq[i].ki.dwFlags = i ? KEYEVENTF_KEYUP : 0;
        seq[i].ki.dwExtraInfo = kInjectedInputTag;
    }
    SendInput(2, seq, sizeof(INPUT));
    ++g_inpKeys;
}

void wheel(int clicksX, int clicksY) {
    if (clicksY) {
        INPUT in{};
        in.type = INPUT_MOUSE;
        in.mi.dwFlags = MOUSEEVENTF_WHEEL;
        in.mi.mouseData = static_cast<DWORD>(clicksY * WHEEL_DELTA);
        in.mi.dwExtraInfo = kInjectedInputTag;
        SendInput(1, &in, sizeof(in));
    }
    if (clicksX) {
        INPUT in{};
        in.type = INPUT_MOUSE;
        in.mi.dwFlags = MOUSEEVENTF_HWHEEL;
        in.mi.mouseData = static_cast<DWORD>(clicksX * WHEEL_DELTA);
        in.mi.dwExtraInfo = kInjectedInputTag;
        SendInput(1, &in, sizeof(in));
    }
}

}  // namespace input_backend
