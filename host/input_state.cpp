#include "input_backend.h"

#include <set>
#include <unordered_map>
#include <utility>

#include "remoteflash/protocol.h"

using namespace remoteflash;

std::atomic<uint64_t> g_inpMoves{0}, g_inpButtons{0}, g_inpKeys{0};

namespace {

template <typename Code>
class HeldInputs {
public:
    bool any() const { return !held_.empty(); }

    bool contains(Code code) const {
        for (const auto& entry : held_) {
            if (entry.second.contains(code))
                return true;
        }
        return false;
    }

    bool press(uint64_t sessionId, Code code) { return held_[sessionId].insert(code).second; }

    bool release(uint64_t sessionId, Code code) {
        if (auto it = held_.find(sessionId); it != held_.end()) {
            it->second.erase(code);
            if (it->second.empty())
                held_.erase(it);
        }
        return !contains(code);
    }

    void releaseSession(uint64_t sessionId, void (*send)(Code, bool)) {
        auto session = held_.extract(sessionId);
        if (session.empty())
            return;
        for (const Code code : session.mapped()) {
            if (!contains(code))
                send(code, false);
        }
    }

private:
    std::unordered_map<uint64_t, std::set<Code>> held_;
};

HeldInputs<int> g_heldKeys;
HeldInputs<uint8_t> g_heldButtons;
std::unordered_map<uint64_t, std::pair<int, int>> g_wheelRem;
constexpr int kWheelDelta = 120;

void mouseButton(uint64_t sessionId, uint8_t button, bool down) {
    if (button > kInputMouseButtonMax || !input_backend::available())
        return;
    if (down) {
        const bool alreadyHeld = g_heldButtons.contains(button);
        g_heldButtons.press(sessionId, button);
        if (!alreadyHeld)
            input_backend::sendMouseButton(button, true);
    } else if (g_heldButtons.release(sessionId, button)) {
        input_backend::sendMouseButton(button, false);
    }
}

void wheel(uint64_t sessionId, int dx, int dy) {
    if (!input_backend::available())
        return;
    // Preserve fractional 120-unit remainders independently for each session.
    auto& [x, y] = g_wheelRem[sessionId];
    x += dx;
    y += dy;
    const int clicksX = x / kWheelDelta, clicksY = y / kWheelDelta;
    x %= kWheelDelta;
    y %= kWheelDelta;
    if (!x && !y)
        g_wheelRem.erase(sessionId);
    input_backend::wheel(clicksX, clicksY);
}

}  // namespace

void injectPointerMove(uint16_t x, uint16_t y, const media::DisplayBounds& mon) {
    input_backend::moveAbsolute(x, y, mon);
    ++g_inpMoves;
}

void injectInputOp(uint64_t sessionId, const InputOpMsg& op, const media::DisplayBounds& mon) {
    switch (op.kind) {
    case InputOpKind::Key: {
        if (op.page != kHidPageKeyboard)
            return;
        const auto mapped = hidUsageToScan(op.usage);
        const int code = mapped ? input_backend::keyCodeFor(*mapped) : 0;
        if (!code)
            return;
        if (op.down) {
            if (!g_heldKeys.press(sessionId, code))
                return;  // duplicate down adds no held state (host repeats itself)
            input_backend::keyEvent(code, true);
        } else if (g_heldKeys.release(sessionId, code)) {
            input_backend::keyEvent(code, false);
        }
        input_backend::flush();
        return;
    }
    case InputOpKind::CommitText:
        input_backend::typeUnicode(std::string(reinterpret_cast<const char*>(op.text.data()), op.text.size()),
                                   g_heldKeys.any());
        return;
    case InputOpKind::Edit: input_backend::editKey(op.action); return;
    case InputOpKind::Button:
        injectPointerMove(op.x, op.y, mon);
        mouseButton(sessionId, op.button, op.down != 0);
        return;
    case InputOpKind::Wheel:
        injectPointerMove(op.x, op.y, mon);
        wheel(sessionId, op.dx, op.dy);
        return;
    case InputOpKind::ReleaseAll: injectReleaseAllHeld(sessionId); return;
    case InputOpKind::Paste: injectPasteShortcut(); return;
    case InputOpKind::SecureAttention: input_backend::sendSecureAttention(); return;
    }
}

void injectReleaseAllHeld(uint64_t sessionId) {
    g_heldKeys.releaseSession(sessionId, input_backend::keyEvent);
    g_heldButtons.releaseSession(sessionId, input_backend::sendMouseButton);
    g_wheelRem.erase(sessionId);
    input_backend::flush();
}

void injectPasteShortcut() {
    static const HidScanMap ctrl{0xE0, 0x1D, 0};
    static const HidScanMap v{0x19, 0x2F, 0};
    const int ctrlCode = input_backend::keyCodeFor(ctrl), vCode = input_backend::keyCodeFor(v);
    // Synthesize only the transitions no user is already holding.
    const bool ctrlHeld = g_heldKeys.contains(ctrlCode);
    if (!ctrlHeld)
        input_backend::keyEvent(ctrlCode, true);
    if (!g_heldKeys.contains(vCode)) {
        input_backend::keyEvent(vCode, true);
        input_backend::keyEvent(vCode, false);
    }
    if (!ctrlHeld)
        input_backend::keyEvent(ctrlCode, false);
    input_backend::flush();
}
