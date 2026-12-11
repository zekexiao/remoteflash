#include <cstdio>
#include <initializer_list>
#include <tuple>
#include <vector>

#include "clipboard_worker.h"
#include "common/service_protocol.h"
#include "cursor_shape.h"
#include "input_backend.h"

using namespace remoteflash;

namespace {

int failures = 0;

#define CHECK(cond)                                                     \
    do {                                                                \
        if (!(cond)) {                                                  \
            std::printf("FAIL %s:%d: %s\n", __FILE__, __LINE__, #cond); \
            ++failures;                                                 \
        }                                                               \
    } while (0)

using Event = std::tuple<char, int, int>;
std::vector<Event> events;
std::string typed;

}  // namespace

namespace input_backend {

bool available() {
    return true;
}
void flush() {}
int keyCodeFor(const HidScanMap& key) {
    return key.scan;
}
void keyEvent(int code, bool down) {
    events.emplace_back('k', code, down);
}
void moveAbsolute(uint16_t x, uint16_t y, const media::DisplayBounds&) {
    events.emplace_back('m', x, y);
}
void sendMouseButton(uint8_t button, bool down) {
    events.emplace_back('b', button, down);
}
void wheel(int x, int y) {
    events.emplace_back('w', x, y);
}
void typeUnicode(const std::string& text, bool keysHeld) {
    typed = text;
    events.emplace_back('t', keysHeld, 0);
}
void editKey(uint8_t action) {
    events.emplace_back('e', action, 0);
}

}  // namespace input_backend

namespace {

void expectEvents(std::initializer_list<Event> expected) {
    CHECK(events == std::vector<Event>(expected));
    events.clear();
}

void testInputSessions() {
    InputOpMsg op;
    op.page = kHidPageKeyboard;
    op.usage = 0xE0;  // left Ctrl
    op.down = 1;
    injectInputOp(1, op, {});
    injectInputOp(1, op, {});
    injectInputOp(2, op, {});
    expectEvents({{'k', 0x1D, 1}, {'k', 0x1D, 1}});

    op.kind = InputOpKind::Button;
    op.x = 10;
    op.y = 20;
    injectInputOp(1, op, {});
    injectInputOp(2, op, {});
    injectReleaseAllHeld(1);
    expectEvents({{'m', 10, 20}, {'b', 0, 1}, {'m', 10, 20}});

    const uint8_t text[] = {0xC3, 0xA9};
    op.kind = InputOpKind::CommitText;
    op.text = text;
    injectInputOp(2, op, {});
    CHECK(typed == "\xC3\xA9");
    op.kind = InputOpKind::Edit;
    op.action = static_cast<uint8_t>(EditAction::Tab);
    injectInputOp(2, op, {});
    op.kind = InputOpKind::Paste;
    injectInputOp(2, op, {});
    op.kind = InputOpKind::ReleaseAll;
    injectInputOp(2, op, {});
    expectEvents({{'t', 1, 0}, {'e', op.action, 0}, {'k', 0x2F, 1}, {'k', 0x2F, 0}, {'k', 0x1D, 0}, {'b', 0, 0}});

    op.kind = InputOpKind::Wheel;
    op.dx = 60;
    op.dy = -70;
    injectInputOp(1, op, {});
    injectInputOp(2, op, {});
    injectReleaseAllHeld(1);
    injectInputOp(1, op, {});
    injectInputOp(2, op, {});
    expectEvents({{'m', 10, 20},
                  {'w', 0, 0},
                  {'m', 10, 20},
                  {'w', 0, 0},
                  {'m', 10, 20},
                  {'w', 0, 0},
                  {'m', 10, 20},
                  {'w', 1, -1}});
}

struct Clipboard {
    std::atomic<bool> run{true};
    std::optional<LocalClip> local;
    std::string contents;

    bool write(uint8_t mode, const std::string& text) {
        if ((mode != static_cast<uint8_t>(ClipMode::Text) && mode != static_cast<uint8_t>(ClipMode::Png)) ||
            text == "unavailable")
            return false;
        contents = text;
        return true;
    }
    bool clear() {
        contents.clear();
        return true;
    }
    void remoteHandled() {}
    std::optional<LocalClip> pollLocalChange() { return std::exchange(local, {}); }
    void finishPoll() { run = false; }
};

void testClipboard() {
    const auto text = static_cast<uint8_t>(ClipMode::Text);
    const auto clear = static_cast<uint8_t>(ClipMode::Clear);
    const auto applied = static_cast<uint8_t>(ClipStatus::Applied);
    const auto failed = static_cast<uint8_t>(ClipStatus::Failed);
    ClipboardState clip;
    Clipboard board;
    clip.incoming = {{5, 7, text, "copy"}, {6, 8, text, "unavailable"}, {6, 9, 0xff, ""}};
    runClipboardWorker(clip, board, board.run, 2);
    CHECK(clip.incoming.empty() && clip.results.size() == 2);
    CHECK(clip.results[0].status == failed && clip.results[0].clock == 8 && clip.results[1].status == failed);
    CHECK(board.contents == "copy" && clip.lastKnown.data == "copy" && clip.outgoing.empty());
    CHECK(clip.appliedSessionId == 5 && clip.appliedClock == 7 && clip.appliedOrigin == ClipOrigin::Client);
    CHECK(clip.localGen == clip.appliedLocalGen);

    board.local = LocalClip{text, "copy"};
    board.run = true;
    runClipboardWorker(clip, board, board.run, 2);
    CHECK(clip.outgoing.empty() && clip.appliedLocalGen != clip.localGen);

    clip.incoming = {{6, 10, clear, ""}};
    board.local = LocalClip{text, "new local text"};
    board.run = true;
    runClipboardWorker(clip, board, board.run, 2);
    CHECK(board.contents.empty() && clip.results.back().status == applied && clip.appliedClock == 10);
    CHECK(clip.outgoing.size() == 1 && clip.outgoing.front().mode == text && clip.lastKnown.data == "new local text");

    board.local = LocalClip{clear, ""};
    board.run = true;
    runClipboardWorker(clip, board, board.run, 2);
    CHECK(clip.outgoing.size() == 2 && clip.outgoing.back().mode == clear && clip.lastKnown.data.empty());

    const auto png = static_cast<uint8_t>(ClipMode::Png);
    const std::string binary("PNG\0data", 8);
    clip.incoming = {{6, 11, png, binary}};
    board.local = LocalClip{png, binary};
    board.run = true;
    runClipboardWorker(clip, board, board.run, 2);
    CHECK(board.contents == binary && clip.lastKnown.mode == png && clip.outgoing.size() == 2);
    CHECK(clip.results.back().data == binary && clip.results.back().status == applied);

    board.local = LocalClip{png, binary + "new"};
    board.run = true;
    runClipboardWorker(clip, board, board.run, 2);
    CHECK(clip.outgoing.back().mode == png && clip.outgoing.back().data == binary + "new");
}

void testCursorPosition() {
    // A 1280x720 logical desktop at 150% has a 1920x1080 capture.
    // Sample its center in physical pixels, on a monitor left of primary.
    const media::DisplayBounds bounds{-1920, 0, 0, 1080};
    const uint8_t shape = static_cast<uint8_t>(CursorShape::IBeam);
    const auto center = cursorPosition({-960, 540, true, shape}, bounds);
    CHECK(center.x == 32784 && center.y == 32797);
    CHECK(center.visible && center.shape == shape);
    const auto edge = cursorPosition({-1, 1079, true, shape}, bounds);
    CHECK(edge.x == 65535 && edge.y == 65535 && edge.visible);
    CHECK(!cursorPosition({0, 1080, true, shape}, bounds).visible);
    CHECK(!cursorPosition({-960, 540, false, shape}, bounds).visible);
}

void testServiceSettings() {
    using namespace service;
    HostConfig config;
    CHECK(config.serverMode == "direct-ip");
    CHECK(parseStart("start serverMode=forward port=47900 relay=127.0.0.1 relayKey=test-key forceRelay=2 adaptive=0",
                     config));
    CHECK(config.port == 47900 && config.forceRelay && !config.adaptive);
    HostConfig roundTrip;
    CHECK(parseStart(serializeStart(config), roundTrip) && roundTrip.sameHostArgs(config));
    CHECK(!parseStart("start unknown=1", roundTrip));
    CHECK(!parseStart("start serverMode=legacy relay=127.0.0.1", roundTrip));
    CHECK(!parseStart("start serverMode=forward relay=127.0.0.1", roundTrip));
    CHECK(parseStart("start serverMode=forward relay=127.0.0.1 relayKey=test-key", roundTrip));
    CHECK(!parseStart("start serverMode=direct-ip relay=127.0.0.1", roundTrip));
    CHECK(!parseStart("start serverMode=enterprise relay=127.0.0.1 relayKey=test-key", roundTrip));

    std::ostringstream ini;
    writeConfigFields(ini, config, ConfigFormat::Ini);
    CHECK(ini.str().find("relayKey") == std::string::npos && ini.str().find("test-key") == std::string::npos);
    CHECK(ini.str().find("adaptive=0\n") != std::string::npos);
    CHECK(ini.str().find("forceRelay=1\n") != std::string::npos);
    CHECK(!readConfigField(roundTrip, "relayKey", "ignored", ConfigFormat::Ini));
    CHECK(readConfigField(roundTrip, "forceRelay", "2", ConfigFormat::Ini) && !roundTrip.forceRelay);

    auto args = hostArgs(config);
    CHECK(args == (std::vector<std::string>{"--port", "47900", "--monitor", "0", "--no-adaptive", "--relay",
                                            "127.0.0.1", "--relay-key", "test-key", "--server-mode", "forward",
                                            "--force-relay", "--temp-password-mode", "after-use"}));
    std::vector<char*> argv;
    for (auto& arg : args)
        argv.push_back(arg.data());
    roundTrip = {};
    for (int i = 0; i + 2 < static_cast<int>(argv.size()); ++i)
        CHECK(readHostArg(roundTrip, static_cast<int>(argv.size()), argv.data(), i,
                          [](std::string_view, std::string_view) { return true; }));
    CHECK(roundTrip.sameHostArgs(config));

    std::string pending;
    std::vector<std::string> lines;
    const auto onLine = [&](std::string line) { lines.push_back(line); };
    consumeLines(pending, "part", onLine);
    CHECK(lines.empty());
    consumeLines(pending, "ial\r\n\nnext", onLine);
    CHECK(lines == (std::vector<std::string>{"partial\r", ""}));
    CHECK(pending == "next");
}

}  // namespace

int main() {
    testInputSessions();
    testClipboard();
    testCursorPosition();
    testServiceSettings();
    return failures ? 1 : 0;
}
