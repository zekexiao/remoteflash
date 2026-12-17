#include <algorithm>
#include <cstdio>
#include <filesystem>
#include <fstream>
#include <initializer_list>
#include <iterator>
#include <span>
#include <string>
#include <tuple>
#include <vector>

#include "clipboard_worker.h"
#include "common/service_protocol.h"
#include "cursor_shape.h"
#include "file_access.h"
#include "file_browser.h"
#include "ended_grants.h"
#include "file_receiver.h"
#include "host_network.h"
#include "incoming_permissions.h"
#include "session_iteration.h"
#include "input_backend.h"
#include "media_negotiation.h"
#include "monitor_list.h"
#include "passwords.h"
#include "state_dir.h"
#include "video_send_queue.h"

#ifdef _WIN32
#include <objidl.h>
#include <ole2.h>
#include <shellapi.h>
#include <shlobj.h>
#include "remoteflash/win_file_clipboard.h"
#endif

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
void setSecureAttentionRelay(bool) {}
bool secureAttentionAvailable() {
    return true;
}
bool sendSecureAttention() {
    events.emplace_back('s', 0, 0);
    return true;
}

}  // namespace input_backend

namespace {

void expectEvents(std::initializer_list<Event> expected) {
    CHECK(events == std::vector<Event>(expected));
    events.clear();
}

void testInputSessions() {
    // The tag is shared with the Windows client (InjectedInput.IsEcho) so both
    // sides agree on which injected events are loopback echoes.
    CHECK(kInjectedInputTag == 0x52464C4D);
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

    // SecureAttention reaches the platform backend without touching held keys.
    op.kind = InputOpKind::SecureAttention;
    injectInputOp(2, op, {});
    expectEvents({{'s', 0, 0}});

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

    bool write(uint8_t mode, const std::string& text,
               const std::shared_ptr<remoteflash::ClipFileContentSource>& source = {}) {
        if ((mode != static_cast<uint8_t>(ClipMode::Text) && mode != static_cast<uint8_t>(ClipMode::Png) &&
             mode != static_cast<uint8_t>(ClipMode::Files)) ||
            text == "unavailable")
            return false;
        if (mode == static_cast<uint8_t>(ClipMode::Files) && !source)
            return false;
        contents = text;
        return true;
    }
    bool clear() {
        contents.clear();
        return true;
    }
    void remoteHandled() {}
    void clearRemoteFiles() { contents.clear(); }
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
    clip.incoming = {{6, 11, png, binary, nullptr}};
    board.local = LocalClip{png, binary};
    board.run = true;
    runClipboardWorker(clip, board, board.run, 2);
    CHECK(board.contents == binary && clip.lastKnown.mode == png && clip.outgoing.size() == 2);
    CHECK(clip.results.back().data == binary && clip.results.back().status == applied);

    board.local = LocalClip{png, binary + "new"};
    board.run = true;
    runClipboardWorker(clip, board, board.run, 2);
    CHECK(clip.outgoing.back().mode == png && clip.outgoing.back().data == binary + "new");

    // A queued write whose authorization epoch was revoked before the worker
    // reached it must not touch the clipboard and reports Denied.
    board.contents = "keep";
    auto revoked = std::make_shared<std::atomic<bool>>(true);
    revoked->store(false);
    clip.incoming = {{6, 12, text, "must not land", revoked, nullptr}};
    board.run = true;
    runClipboardWorker(clip, board, board.run, 2);
    CHECK(board.contents == "keep");
    CHECK(clip.results.back().clock == 12 && clip.results.back().status == static_cast<uint8_t>(ClipStatus::Denied));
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
    CHECK(input_backend::pointerPixel(center.x, 1920) == 960);
    CHECK(input_backend::pointerPixel(center.y, 1080) == 540);
    CHECK(input_backend::pointerPixel(edge.x, 1920) == 1919);
    CHECK(input_backend::pointerPixel(edge.y, 1080) == 1079);
    CHECK(edge.x == 65535 && edge.y == 65535 && edge.visible);
    CHECK(!cursorPosition({0, 1080, true, shape}, bounds).visible);
    CHECK(!cursorPosition({-960, 540, false, shape}, bounds).visible);
}

std::filesystem::path makeTempDir();

void testPasswordsReconnectCredentials() {
    const auto dir = makeTempDir();
    remoteflash::state::setDir(dir.string());
    constexpr uint64_t kBase = 4'000'000'000ull;  // well ahead of real wall time
    std::string token;
    std::string rotated;
    std::string original;
    {
        Passwords p;
        p.init("");
        CHECK(p.reconnectEnabled());
        const auto initial = p.validPasswords(kBase);
        CHECK(initial.size() == 1 && initial[0].isTemp && !initial[0].isReconnect);
        original = initial[0].value;
        rotated = p.rotateTempAfterUse();
        CHECK(!rotated.empty() && rotated != original);
        token = p.issueReconnect(600, kBase + 2'000);
        CHECK(remoteflash::validReconnectCredential(token));
        const auto valid = p.validPasswords(kBase + 2'000);
        CHECK(valid.size() == 2);  // rotated temporary password + reconnect token
        bool sawToken = false;
        for (const auto& entry : valid) {
            CHECK(entry.value != original);
            if (entry.value == token) {
                sawToken = true;
                CHECK(!entry.isTemp && entry.isReconnect);
            }
        }
        CHECK(sawToken);
        CHECK(p.validPasswords(kBase + 2'599).size() == 2);
        CHECK(p.validPasswords(kBase + 2'600).size() == 1);  // exactly at expiry
        CHECK(p.extendReconnect(token, 600, kBase + 2'500));
        CHECK(p.validPasswords(kBase + 3'099).size() == 2);
        CHECK(p.validPasswords(kBase + 3'100).size() == 1);
        CHECK(!p.extendReconnect("not-a-credential", 600, kBase + 2'500));
    }
    {
        // A host restart reloads the rotated temporary password and live tokens.
        Passwords p;
        p.init("");
        const auto valid = p.validPasswords(kBase + 3'099);
        bool sawRotated = false, sawToken = false;
        for (const auto& entry : valid) {
            if (entry.isTemp && entry.value == rotated)
                sawRotated = true;
            if (entry.value == token && entry.isReconnect)
                sawToken = true;
        }
        CHECK(sawRotated && sawToken);
    }
    {
        // Cap the number of live credentials; the oldest is evicted first.
        Passwords p;
        p.init("");
        for (size_t i = 0; i < Passwords::kMaxReconnectCredentials + 2; ++i)
            CHECK(!p.issueReconnect(60, kBase + 10'000 + i).empty());
        CHECK(p.validPasswords(kBase + 10'000 + Passwords::kMaxReconnectCredentials + 1).size() ==
              1 + Passwords::kMaxReconnectCredentials);
    }
    {
        Passwords fixed;
        fixed.init("fixed1");
        CHECK(!fixed.reconnectEnabled());
        CHECK(fixed.issueReconnect(600, 1'000).empty());
        CHECK(fixed.validPasswords(1'000).size() == 1 && fixed.validPasswords(1'000)[0].isTemp);
    }
    remoteflash::state::setDir("");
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

    HostPermissionCommand request;
    CHECK(parsePermissionCommand("permission 42 control off", request));
    CHECK(request.sessionId == 42 && request.group == kPermissionControl && !request.enabled);
    CHECK(serializePermissionCommand(request) == "permission 42 control off");
    CHECK(parsePermissionCommand("permission 43 display on", request));
    CHECK(request.group == kPermissionDisplay && request.enabled);
    CHECK(!parsePermissionCommand("permission 0 control on", request));
    CHECK(!parsePermissionCommand("permission 42 all off", request));
    CHECK(!parsePermissionCommand("permission 42 control maybe", request));
    CHECK(!parsePermissionCommand("permission 42 control on extra", request));
    CHECK(!parsePermissionCommand("permission -1 control on", request));
    CHECK(!parsePermissionCommand("disconnect 42", request));
    CHECK(serializePermissionCommand({0, kPermissionControl, true}).empty());
    CHECK(serializePermissionCommand({1, kPermissionAll, true}).empty());
    CHECK(sessionCommandAuthorized(2, 2) && !sessionCommandAuthorized(2, 3));
    CHECK(!sessionCommandAuthorized(kInvalidConsoleSession, kInvalidConsoleSession));

    using host::applyLocalPermissions;
    using host::localPermissionAllowBits;
    using host::virtualDisplayEffective;
    const uint32_t allBits = kCapsDefined;
    CHECK(applyLocalPermissions(allBits, kPermissionAll) == allBits);
    // Local switches only restrict: absent capability/policy/grant bits stay absent.
    const uint32_t policyRestricted = kCapKeyPhysical | kCapClipFromHost | kCapFileBrowse;
    CHECK(applyLocalPermissions(policyRestricted, kPermissionAll) == policyRestricted);
    const uint32_t noControl = kPermissionAll & ~kPermissionControl;
    CHECK((localPermissionAllowBits(noControl) & (kCapKeyPhysical | kCapTextEdit | kCapPointer)) == 0);
    CHECK((localPermissionAllowBits(noControl) & kCapPasteVersioned) == 0);
    CHECK((localPermissionAllowBits(noControl) & (kCapClipToHost | kCapClipFromHost)) ==
          (kCapClipToHost | kCapClipFromHost));
    const uint32_t noClipboard = kPermissionAll & ~kPermissionClipboard;
    CHECK((localPermissionAllowBits(noClipboard) & kCapClipToHost) == 0);
    CHECK((localPermissionAllowBits(noClipboard) & kCapClipFromHost) == 0);
    CHECK((localPermissionAllowBits(noClipboard) & kCapPasteVersioned) == 0);
    CHECK((localPermissionAllowBits(noClipboard) & kCapFileUpload) != 0);
    // Display depends on the display switch and effective keyboard+pointer.
    constexpr uint32_t displayControl = kCapKeyPhysical | kCapPointer;
    CHECK(virtualDisplayEffective(kPermissionAll, displayControl));
    CHECK(!virtualDisplayEffective(kPermissionAll & ~kPermissionDisplay, displayControl));
    CHECK(!virtualDisplayEffective(kPermissionAll, displayControl & ~kCapPointer));
    CHECK(!virtualDisplayEffective(kPermissionAll, kCapClipToHost | kCapFileBrowse));
    const uint32_t noBrowse = kPermissionAll & ~kPermissionBrowse;
    CHECK((localPermissionAllowBits(noBrowse) & kCapFileBrowse) == 0);
    CHECK((localPermissionAllowBits(noBrowse) & (kCapFileModify | kCapFileUpload)) ==
          (kCapFileModify | kCapFileUpload));
    const uint32_t noModify = kPermissionAll & ~kPermissionModify;
    CHECK((localPermissionAllowBits(noModify) & kCapFileModify) == 0);
    CHECK((localPermissionAllowBits(noModify) & kCapFileBrowse) != 0);
}

}  // namespace

namespace {

// A transport that keeps every message the file browser produced. The
// browser never writes to a socket, so the whole message flow can be
// inspected here.
class FakeFileTransport final : public FileBrowserTransport {
public:
    uint64_t maxSize = UINT64_MAX;
    bool paced = false;
    bool allowDownload(uint64_t size) override { return size <= maxSize; }
    bool readyForData(size_t) override { return !paced; }
    bool queueMessage(std::span<const uint8_t> msg) override {
        if (refuse)
            return false;  // a full reliable window
        messages.emplace_back(msg.begin(), msg.end());
        return true;
    }
    size_t inFlight() const override { return 0; }

    std::vector<std::vector<uint8_t>> messages;
    bool refuse = false;
};

std::filesystem::path makeTempDir() {
    static int counter = 0;
    const auto dir = std::filesystem::temp_directory_path() / ("remoteflash-host-state-" + std::to_string(++counter));
    std::error_code ec;
    std::filesystem::remove_all(dir, ec);
    std::filesystem::create_directories(dir, ec);
    return dir;
}

void testFilePathRules() {
    // A path has to be absolute, free of embedded NUL and within the wire
    // limit; everything else is refused before it reaches the disk.
    CHECK(resolveHostPath("").status == FilePathStatus::Invalid);
    CHECK(resolveHostPath("relative/dir").status == FilePathStatus::Invalid);
    CHECK(resolveHostPath(std::string("a\0b", 3)).status == FilePathStatus::Invalid);
    CHECK(resolveHostPath(std::string(kFilePathMax + 1, 'a')).status == FilePathStatus::Invalid);

    const auto dir = makeTempDir();
    const FilePathResult ok = resolveHostPath(utf8Path(dir));
    CHECK(ok.status == FilePathStatus::Ok);
    std::error_code ec;
    const auto canonical = std::filesystem::weakly_canonical(dir, ec);
    CHECK(ok.path == canonical);
    CHECK(ok.utf8 == utf8Path(canonical));

    // A name is one path component without separators.
    CHECK(validEntryName("file.txt"));
    CHECK(!validEntryName(""));
    CHECK(!validEntryName("."));
    CHECK(!validEntryName(".."));
    CHECK(!validEntryName("a/b"));
    CHECK(!validEntryName("a\\b"));
    CHECK(validEntryName(std::string(kFileMetaMaxName, 'x')));
    CHECK(!validEntryName(std::string(kFileMetaMaxName + 1, 'x')));
}

void testDirPageBudget() {
    // The entries of a page have to fit into the message cap together with
    // the echoed path.
    CHECK(dirPageEntryBudget(0) + 1 + kDirListResultHeaderSize == kDirListResultMax);
    CHECK(dirPageEntryBudget(100) + 1 + kDirListResultHeaderSize + 100 == kDirListResultMax);

    DirListResultMsg res;
    res.requestId = 3;
    res.status = static_cast<uint8_t>(DirStatus::Ok);
    res.last = true;
    res.entries.push_back({static_cast<uint8_t>(DirEntryType::File), 12, 34, "a.txt"});
    std::vector<uint8_t> buf(kDirListResultMax);
    const size_t n = buildDirListResult(buf, res);
    CHECK(n > 0);
    DirListResultMsg parsed;
    CHECK(parseDirListResult({buf.data(), n}, parsed));
    CHECK(parsed.entries.size() == 1 && parsed.entries[0].name == "a.txt" && parsed.entries[0].size == 12);
}

void testFileBrowserListing() {
    const auto dir = makeTempDir();
    std::filesystem::create_directory(dir / "sub");
    {
        std::ofstream out(dir / "a.txt");
        out << "hello";
    }

    FakeFileTransport tx;
    FileBrowser browser;
    DirListMsg req;
    req.requestId = 7;
    req.path = utf8Path(dir);
    browser.onDirList(req, 1, tx);
    browser.pump(1, tx);

    CHECK(tx.messages.size() == 1);
    DirListResultMsg res;
    CHECK(parseDirListResult(tx.messages[0], res));
    CHECK(res.requestId == 7);
    CHECK(res.status == static_cast<uint8_t>(DirStatus::Ok));
    CHECK(res.last);
    CHECK(res.entries.size() == 2);
    bool sawFile = false, sawDir = false;
    for (const auto& e : res.entries) {
        if (e.name == "a.txt") {
            sawFile = true;
            CHECK(e.type == static_cast<uint8_t>(DirEntryType::File));
            CHECK(e.size == 5);
            CHECK(e.mtimeSec > 0);
        }
        if (e.name == "sub") {
            sawDir = true;
            CHECK(e.type == static_cast<uint8_t>(DirEntryType::Directory));
            CHECK(e.size == 0);
        }
    }
    CHECK(sawFile && sawDir);
    CHECK(!browser.hasListing(1));

    // A missing directory and a file are told apart from an empty one.
    DirListMsg missing;
    missing.requestId = 8;
    missing.path = utf8Path(dir / "nope");
    browser.onDirList(missing, 1, tx);
    CHECK(tx.messages.size() == 2);
    DirListResultMsg miss;
    CHECK(parseDirListResult(tx.messages[1], miss));
    CHECK(miss.requestId == 8 && miss.last);
    CHECK(miss.status == static_cast<uint8_t>(DirStatus::NotFound));

    DirListMsg notDir;
    notDir.requestId = 9;
    notDir.path = utf8Path(dir / "a.txt");
    browser.onDirList(notDir, 1, tx);
    DirListResultMsg file;
    CHECK(parseDirListResult(tx.messages[2], file));
    CHECK(file.status == static_cast<uint8_t>(DirStatus::NotADirectory));

    // A new request supersedes the running listing of the session.
    const auto empty = makeTempDir();
    DirListMsg second;
    second.requestId = 10;
    second.path = utf8Path(empty);
    browser.onDirList(second, 1, tx);
    browser.pump(1, tx);
    DirListResultMsg emptyRes;
    CHECK(parseDirListResult(tx.messages.back(), emptyRes));
    CHECK(emptyRes.requestId == 10 && emptyRes.last && emptyRes.entries.empty());
}

void testFileBrowserOps() {
    const auto dir = makeTempDir();
    FakeFileTransport tx;
    FileBrowser browser;
    FileOpResultMsg res;

    FileOpMsg op;
    op.requestId = 1;
    op.op = static_cast<uint8_t>(FileOpKind::Mkdir);
    op.path = utf8Path(dir / "new");
    browser.onFileOp(op, 1, tx);
    CHECK(parseFileOpResult(tx.messages.back(), res));
    CHECK(res.requestId == 1 && res.status == static_cast<uint8_t>(FileOpStatus::Ok));
    CHECK(std::filesystem::is_directory(dir / "new"));

    // An existing directory is reported, not reused.
    op.requestId = 2;
    browser.onFileOp(op, 1, tx);
    CHECK(parseFileOpResult(tx.messages.back(), res));
    CHECK(res.requestId == 2 && res.status == static_cast<uint8_t>(FileOpStatus::Exists));

    // A second level is not created on demand: the parent has to exist.
    op.requestId = 3;
    op.path = utf8Path(dir / "missing" / "deeper");
    browser.onFileOp(op, 1, tx);
    CHECK(parseFileOpResult(tx.messages.back(), res));
    CHECK(res.requestId == 3 && res.status == static_cast<uint8_t>(FileOpStatus::Failed));
    CHECK(!std::filesystem::exists(dir / "missing"));

    {
        std::ofstream out(dir / "a.txt");
        out << "x";
    }
    op.requestId = 4;
    op.op = static_cast<uint8_t>(FileOpKind::Rename);
    op.path = utf8Path(dir / "a.txt");
    op.arg = "b.txt";
    browser.onFileOp(op, 1, tx);
    CHECK(parseFileOpResult(tx.messages.back(), res));
    CHECK(res.requestId == 4 && res.status == static_cast<uint8_t>(FileOpStatus::Ok));
    CHECK(std::filesystem::exists(dir / "b.txt"));

    // An existing target is never overwritten.
    {
        std::ofstream out(dir / "c.txt");
        out << "y";
    }
    op.requestId = 5;
    op.path = utf8Path(dir / "b.txt");
    op.arg = "c.txt";
    browser.onFileOp(op, 1, tx);
    CHECK(parseFileOpResult(tx.messages.back(), res));
    CHECK(res.requestId == 5 && res.status == static_cast<uint8_t>(FileOpStatus::Exists));
    CHECK(std::filesystem::file_size(dir / "c.txt") == 1);

    // A name with a separator is refused.
    op.requestId = 6;
    op.path = utf8Path(dir / "b.txt");
    op.arg = "sub/x.txt";
    browser.onFileOp(op, 1, tx);
    CHECK(parseFileOpResult(tx.messages.back(), res));
    CHECK(res.requestId == 6 && res.status == static_cast<uint8_t>(FileOpStatus::Failed));

    // A directory that still holds entries is not deleted.
    {
        std::ofstream out(dir / "new" / "f.txt");
        out << "z";
    }
    op.requestId = 7;
    op.op = static_cast<uint8_t>(FileOpKind::Delete);
    op.path = utf8Path(dir / "new");
    browser.onFileOp(op, 1, tx);
    CHECK(parseFileOpResult(tx.messages.back(), res));
    CHECK(res.requestId == 7 && res.status == static_cast<uint8_t>(FileOpStatus::NotEmpty));
    CHECK(std::filesystem::is_directory(dir / "new"));

    // A file is deleted.
    op.requestId = 8;
    op.path = utf8Path(dir / "b.txt");
    browser.onFileOp(op, 1, tx);
    CHECK(parseFileOpResult(tx.messages.back(), res));
    CHECK(res.requestId == 8 && res.status == static_cast<uint8_t>(FileOpStatus::Ok));
    CHECK(!std::filesystem::exists(dir / "b.txt"));

    // Something that is not there is reported as missing.
    op.requestId = 9;
    op.path = utf8Path(dir / "gone.txt");
    browser.onFileOp(op, 1, tx);
    CHECK(parseFileOpResult(tx.messages.back(), res));
    CHECK(res.requestId == 9 && res.status == static_cast<uint8_t>(FileOpStatus::NotFound));
}

void testFileBrowserImpersonationRequired() {
    struct ResetOverride {
        ~ResetOverride() { g_impersonationRequiredOverride = -1; }
    } reset;
    g_impersonationRequiredOverride = 1;

    const auto dir = makeTempDir();
    const auto file = dir / "held.txt";
    {
        std::ofstream out(file);
        out << "x";
    }
    FakeFileTransport tx;
    FileBrowser browser;

    DirListMsg list;
    list.requestId = 30;
    list.path = utf8Path(dir);
    browser.onDirList(list, 1, tx);
    CHECK(tx.messages.size() == 1);
    DirListResultMsg listRes;
    CHECK(parseDirListResult(tx.messages[0], listRes));
    CHECK(listRes.status == static_cast<uint8_t>(DirStatus::Denied));
    CHECK(listRes.last);
    CHECK(!browser.hasListing(1));

    FileGetMsg get;
    get.transferId = 31;
    get.path = utf8Path(file);
    browser.onFileGet(get, 1, tx);
    CHECK(tx.messages.size() == 2);
    FileGetMetaMsg meta;
    CHECK(parseFileGetMeta(tx.messages[1], meta));
    CHECK(meta.status == static_cast<uint8_t>(FileGetStatus::Denied));
    CHECK(browser.downloadCount(1) == 0);

    FileOpMsg op;
    op.requestId = 32;
    op.op = static_cast<uint8_t>(FileOpKind::Delete);
    op.path = utf8Path(file);
    browser.onFileOp(op, 1, tx);
    CHECK(tx.messages.size() == 3);
    FileOpResultMsg opRes;
    CHECK(parseFileOpResult(tx.messages[2], opRes));
    CHECK(opRes.status == static_cast<uint8_t>(FileOpStatus::Denied));
    CHECK(std::filesystem::exists(file));

    CHECK(resolveHostPath(utf8Path(dir)).status == FilePathStatus::Denied);
}

void testFileBrowserSymlinkOps() {
    const auto dir = makeTempDir();
    CHECK(resolveHostEntryPath(utf8Path(dir / "..")).status != FilePathStatus::Ok);
    {
        std::ofstream out(dir / "target.txt");
        out << "target";
    }
    std::error_code ec;
    std::filesystem::create_symlink(dir / "target.txt", dir / "link.txt", ec);
    if (ec) {
        std::printf("SKIP symlink operations: create_symlink failed: %s\n", ec.message().c_str());
        return;
    }

    FakeFileTransport tx;
    FileBrowser browser;
    FileOpResultMsg res;
    FileOpMsg op;
    op.requestId = 40;
    op.op = static_cast<uint8_t>(FileOpKind::Delete);
    op.path = utf8Path(dir / "link.txt");
    browser.onFileOp(op, 1, tx);
    CHECK(parseFileOpResult(tx.messages.back(), res));
    CHECK(res.requestId == 40 && res.status == static_cast<uint8_t>(FileOpStatus::Ok));
    CHECK(std::filesystem::exists(dir / "target.txt"));
    std::error_code linkEc;
    CHECK(!std::filesystem::exists(std::filesystem::symlink_status(dir / "link.txt", linkEc)));

    std::filesystem::create_symlink(dir / "target.txt", dir / "link2.txt", ec);
    CHECK(!ec);
    if (ec)
        return;
    op.requestId = 41;
    op.op = static_cast<uint8_t>(FileOpKind::Rename);
    op.path = utf8Path(dir / "link2.txt");
    op.arg = "renamed.txt";
    browser.onFileOp(op, 1, tx);
    CHECK(parseFileOpResult(tx.messages.back(), res));
    CHECK(res.requestId == 41 && res.status == static_cast<uint8_t>(FileOpStatus::Ok));
    CHECK(std::filesystem::is_symlink(std::filesystem::symlink_status(dir / "renamed.txt", linkEc)));
    CHECK(std::filesystem::exists(dir / "target.txt"));

    // A dangling link still occupies its name.
    {
        std::ofstream out(dir / "rename-me.txt");
        out << "x";
    }
    std::filesystem::create_symlink(dir / "missing.txt", dir / "dangling.txt", ec);
    CHECK(!ec);
    if (ec)
        return;
    op.requestId = 42;
    op.path = utf8Path(dir / "rename-me.txt");
    op.arg = "dangling.txt";
    browser.onFileOp(op, 1, tx);
    CHECK(parseFileOpResult(tx.messages.back(), res));
    CHECK(res.requestId == 42 && res.status == static_cast<uint8_t>(FileOpStatus::Exists));
    CHECK(std::filesystem::exists(dir / "rename-me.txt"));
}

void testDownloadStale() {
    CHECK(!downloadStale(true, 0, kFileBrowserTransferTtlUs * 10));
    CHECK(downloadStale(false, 0, kFileBrowserTransferTtlUs + 1));
    CHECK(!downloadStale(false, 100, 100 + kFileBrowserTransferTtlUs));
}

void testFileBrowserDownload() {
    const auto dir = makeTempDir();
    const auto path = dir / "big.bin";
    const std::string content(kFileChunkSize * 2 + 17, 'x');
    {
        std::ofstream out(path, std::ios::binary);
        out << content;
    }

    FakeFileTransport tx;
    FileBrowser browser;
    FileGetMsg get;
    get.transferId = 5;
    get.path = utf8Path(path);
    tx.maxSize = content.size() - 1;
    browser.onFileGet(get, 1, tx);
    FileGetMetaMsg denied;
    CHECK(tx.messages.size() == 1 && parseFileGetMeta(tx.messages[0], denied));
    CHECK(denied.status == static_cast<uint8_t>(FileGetStatus::Denied) && browser.downloadCount(1) == 0);
    tx.messages.clear();
    tx.maxSize = content.size();
    browser.onFileGet(get, 1, tx);
    tx.paced = true;
    browser.pump(1, tx);
    tx.paced = false;
    CHECK(tx.messages.size() == 1);
    FileGetMetaMsg meta;
    CHECK(parseFileGetMeta(tx.messages[0], meta));
    CHECK(meta.transferId == 5);
    CHECK(meta.status == static_cast<uint8_t>(FileGetStatus::Ok));
    CHECK(meta.chunkCount == 3);
    CHECK(meta.fileSize == content.size());
    CHECK(meta.name == "big.bin");

    browser.pump(1, tx);
    CHECK(tx.messages.size() == 4);
    for (uint32_t i = 0; i < 3; ++i) {
        FileDataMsg data;
        CHECK(parseFileData(tx.messages[1 + i], data));
        CHECK(data.transferId == 5 && data.chunkIndex == i);
        CHECK(data.data.size() == (i == 2 ? 17u : static_cast<size_t>(kFileChunkSize)));
    }
    CHECK(browser.downloadCount(1) == 1);

    // The acknowledgements advance the transfer and finish it.
    for (uint32_t i = 0; i < 3; ++i) {
        FileAckMsg ack;
        ack.transferId = 5;
        ack.chunkIndex = i;
        ack.status = 0;
        browser.onFileAck(ack, 1);
    }
    CHECK(browser.downloadCount(1) == 0);

    // A directory is not a file, and a missing path is reported as such.
    FileGetMsg dirGet;
    dirGet.transferId = 6;
    dirGet.path = utf8Path(dir);
    browser.onFileGet(dirGet, 1, tx);
    FileGetMetaMsg dirMeta;
    CHECK(parseFileGetMeta(tx.messages.back(), dirMeta));
    CHECK(dirMeta.status == static_cast<uint8_t>(FileGetStatus::NotAFile));

    FileGetMsg missing;
    missing.transferId = 7;
    missing.path = utf8Path(dir / "gone.bin");
    browser.onFileGet(missing, 1, tx);
    FileGetMetaMsg missingMeta;
    CHECK(parseFileGetMeta(tx.messages.back(), missingMeta));
    CHECK(missingMeta.status == static_cast<uint8_t>(FileGetStatus::NotFound));

    // Another session may not touch the transfer.
    browser.onFileGet(get, 1, tx);
    CHECK(browser.hasDownload(1, 5));
    CHECK(!browser.hasDownload(2, 5));
}

void testFileReceiverTargetDir() {
    const auto dir = makeTempDir();
    const auto other = makeTempDir();
    IncomingFileMap files;

    FileMetaMsg meta;
    meta.auth = {1, 1};
    meta.fileId = 1;
    meta.chunkCount = 1;
    meta.fileSize = 4;
    meta.name = "note.txt";
    meta.dir = utf8Path(dir);
    meta.hasHash = true;
    std::vector<uint8_t> msg(1 + kFileMetaHeaderSize + meta.name.size() + meta.dir.size() + kFileMetaTailSize +
                             kFileHashSize);
    size_t n = buildFileMeta(msg, meta);
    CHECK(n > 0);

    FileOpResult r = handleFileMeta(files, UploadOwner{42, false}, {msg.data(), n});
    CHECK(r.status == FileStatus::Accepted);
    CHECK(std::filesystem::exists(dir / "note.txt"));

    // The same upload again resumes instead of creating a second file.
    r = handleFileMeta(files, UploadOwner{42, false}, {msg.data(), n});
    CHECK(r.status == FileStatus::Accepted);
    CHECK(!std::filesystem::exists(dir / "note (1).txt"));

    // The target directory belongs to the identity of the upload.
    meta.dir = utf8Path(other);
    std::vector<uint8_t> otherMsg(1 + kFileMetaHeaderSize + meta.name.size() + meta.dir.size() + kFileMetaTailSize +
                                  kFileHashSize);
    n = buildFileMeta(otherMsg, meta);
    CHECK(n > 0);
    r = handleFileMeta(files, UploadOwner{42, false}, {otherMsg.data(), n});
    CHECK(r.status == FileStatus::Accepted);
    CHECK(std::filesystem::exists(other / "note.txt"));
    CHECK(std::filesystem::exists(dir / "note.txt"));

    // A directory that does not exist is refused.
    meta.dir = utf8Path(dir / "missing");
    std::vector<uint8_t> badMsg(1 + kFileMetaHeaderSize + meta.name.size() + meta.dir.size() + kFileMetaTailSize +
                                kFileHashSize);
    n = buildFileMeta(badMsg, meta);
    CHECK(n > 0);
    r = handleFileMeta(files, UploadOwner{42, false}, {badMsg.data(), n});
    CHECK(r.status == FileStatus::Rejected);

    // UTF-8 names keep their high bytes; only real control characters are stripped.
    const std::string unicodeName = "\xE4\xB8\xAD\xE6\x96\x87.bin";
    meta.fileId = 2;
    meta.name = unicodeName;
    meta.dir = utf8Path(dir);
    std::vector<uint8_t> unicodeMsg(1 + kFileMetaHeaderSize + meta.name.size() + meta.dir.size() + kFileMetaTailSize +
                                    kFileHashSize);
    n = buildFileMeta(unicodeMsg, meta);
    CHECK(n > 0);
    r = handleFileMeta(files, UploadOwner{42, false}, {unicodeMsg.data(), n});
    CHECK(r.status == FileStatus::Accepted);
    bool sawUnicodeName = false;
    for (const auto& entry : std::filesystem::directory_iterator(dir)) {
        if (utf8Path(entry.path().filename()) == unicodeName)
            sawUnicodeName = true;
    }
    CHECK(sawUnicodeName);
}

void testFileReceiverOwners() {
    const auto dir = makeTempDir();
    IncomingFileMap files;

    FileMetaMsg meta;
    meta.auth = {1, 1};
    meta.fileId = 1;
    meta.chunkCount = 1;
    meta.fileSize = 4;
    meta.name = "note.txt";
    meta.dir = utf8Path(dir);
    meta.hasHash = true;
    std::vector<uint8_t> msg(1 + kFileMetaHeaderSize + meta.name.size() + meta.dir.size() + kFileMetaTailSize +
                             kFileHashSize);
    const size_t n = buildFileMeta(msg, meta);
    CHECK(n > 0);

    // Two clients without a nonce are keyed by their own session, so the same
    // file id cannot make one of them write into the other's file.
    const UploadOwner first = uploadOwner(0, 7);
    const UploadOwner second = uploadOwner(0, 8);
    CHECK(first != second);
    // A session id never collides with a nonce of the same value.
    CHECK(uploadOwner(7, 7) != uploadOwner(0, 7));
    CHECK(handleFileMeta(files, first, {msg.data(), n}).status == FileStatus::Accepted);
    CHECK(handleFileMeta(files, second, {msg.data(), n}).status == FileStatus::Accepted);
    CHECK(files.size() == 2);
    CHECK(std::filesystem::exists(dir / "note.txt"));
    CHECK(std::filesystem::exists(dir / "note (1).txt"));

    // A session-keyed upload has no resume identity: it is closed and
    // forgotten when the session ends.
    closeIncomingFiles(files, second);
    CHECK(files.size() == 1);
}

void testFileBrowserResume() {
    const auto dir = makeTempDir();
    const auto path = dir / "resume.bin";
    const std::string content(static_cast<size_t>(kFileChunkSize) * 8, 'x');
    {
        std::ofstream out(path, std::ios::binary);
        out << content;
    }

    FakeFileTransport tx;
    FileBrowser browser;
    FileGetMsg get;
    get.transferId = 9;
    get.path = utf8Path(path);
    browser.onFileGet(get, 1, tx);
    browser.pump(1, tx);

    // Acknowledge everything that went out: the transfer now idles exactly at
    // the boundary between sent and unsent chunks.
    for (uint32_t i = 0; i < 5; ++i) {
        FileAckMsg ack;
        ack.transferId = 9;
        ack.chunkIndex = i;
        ack.status = 0;
        browser.onFileAck(ack, 1);
    }

    FileCtlMsg ctl;
    ctl.transferId = 9;
    ctl.action = static_cast<uint8_t>(FileCtlAction::Pause);
    browser.onFileCtl(ctl, 1);
    ctl.action = static_cast<uint8_t>(FileCtlAction::Resume);
    browser.onFileCtl(ctl, 1);

    // The first chunk after a resume is the first one that was never
    // confirmed - not the one behind it, which would leave a hole.
    const size_t before = tx.messages.size();
    browser.pump(1, tx);
    CHECK(tx.messages.size() > before);
    FileDataMsg next;
    CHECK(parseFileData(tx.messages[before], next));
    CHECK(next.chunkIndex == 5);
}

void testFileAdmissionPreflight() {
    const auto dir = makeTempDir();
    IncomingFileMap files;
    FileMetaMsg meta;
    meta.auth = {1, 1};
    meta.fileId = 7;
    meta.fileSize = kFileChunkSize + 10;
    meta.chunkCount = 2;
    meta.name = "admit.bin";
    meta.dir = utf8Path(dir);
    meta.hasHash = true;
    std::vector<uint8_t> msg(1 + kFileMetaHeaderSize + meta.name.size() + meta.dir.size() + kFileMetaTailSize +
                             kFileHashSize);
    const size_t n = buildFileMeta(msg, meta);
    CHECK(n > 0);

    // Preflight validates and computes the declared byte count without
    // creating, truncating or opening the destination.
    const FileUploadPlan fresh = inspectFileMeta(files, UploadOwner{9, false}, {msg.data(), n});
    CHECK(fresh.ok && fresh.fileId == 7 && fresh.chunkCount == 2 && fresh.declared == meta.fileSize);
    CHECK(std::filesystem::is_empty(dir));
    CHECK(files.empty());

    // A partial upload resumes with only the missing bytes in the batch.
    CHECK(handleFileMeta(files, UploadOwner{9, false}, {msg.data(), n}).status == FileStatus::Accepted);
    CHECK(std::filesystem::exists(dir / "admit.bin"));
    FileChunkMsg chunk;
    chunk.fileId = 7;
    chunk.chunkIndex = 0;
    std::vector<uint8_t> chunkMsg(1 + kFileChunkHeaderSize + kFileChunkSize);
    chunk.data = {chunkMsg.data() + 1 + kFileChunkHeaderSize, kFileChunkSize};
    const size_t cn = buildFileChunk(chunkMsg, chunk);
    CHECK(cn > 0);
    CHECK(handleFileChunk(files, UploadOwner{9, false}, {chunkMsg.data(), cn}).status == FileStatus::Accepted);
    const FileUploadPlan resumed = inspectFileMeta(files, UploadOwner{9, false}, {msg.data(), n});
    CHECK(resumed.ok && resumed.chunkCount == 2 && resumed.declared == 10);
    // Invalid metadata and missing targets fail preflight without touching disk state.
    FileMetaMsg bad = meta;
    bad.chunkCount = 1;
    std::vector<uint8_t> badMsg(1 + kFileMetaHeaderSize + bad.name.size() + bad.dir.size() + kFileMetaTailSize +
                                kFileHashSize);
    const size_t bn = buildFileMeta(badMsg, bad);
    CHECK(bn > 0);
    CHECK(!inspectFileMeta(files, UploadOwner{9, false}, {badMsg.data(), bn}).ok);
    FileMetaMsg missing = meta;
    missing.dir = utf8Path(dir / "absent");
    std::vector<uint8_t> missingMsg(1 + kFileMetaHeaderSize + missing.name.size() + missing.dir.size() +
                                    kFileMetaTailSize + kFileHashSize);
    const size_t mn = buildFileMeta(missingMsg, missing);
    CHECK(mn > 0);
    CHECK(!inspectFileMeta(files, UploadOwner{9, false}, {missingMsg.data(), mn}).ok);
    // Finishing the second chunk reports zero remaining bytes.
    chunk.chunkIndex = 1;
    std::vector<uint8_t> lastMsg(1 + kFileChunkHeaderSize + 10);
    chunk.data = {lastMsg.data() + 1 + kFileChunkHeaderSize, 10};
    const size_t ln = buildFileChunk(lastMsg, chunk);
    CHECK(ln > 0);
    CHECK(handleFileChunk(files, UploadOwner{9, false}, {lastMsg.data(), ln}).status == FileStatus::Accepted);
    const FileUploadPlan complete = inspectFileMeta(files, UploadOwner{9, false}, {msg.data(), n});
    CHECK(complete.ok && complete.declared == 0);
    CHECK(incomingRemainingBytes(files.begin()->second) == 0);
}

void testFileUploadContractStrict() {
    const auto dir = makeTempDir();
    const auto other = makeTempDir();
    IncomingFileMap files;
    const UploadOwner owner{77, false};

    FileMetaMsg meta;
    meta.auth = {1, 1};
    meta.fileId = 3;
    meta.fileSize = kFileChunkSize + 10;
    meta.chunkCount = 2;
    meta.name = "contract.bin";
    meta.dir = utf8Path(dir);
    meta.hasHash = true;
    auto buildMeta = [](const FileMetaMsg& m, std::vector<uint8_t>& out) {
        out.resize(1 + kFileMetaHeaderSize + m.name.size() + m.dir.size() + kFileMetaTailSize + kFileHashSize);
        return buildFileMeta(out, m);
    };
    std::vector<uint8_t> msg;
    const size_t n = buildMeta(meta, msg);
    CHECK(n > 0);

    const FileUploadPlan plan = inspectFileMeta(files, owner, {msg.data(), n});
    CHECK(plan.ok && plan.fileSize == meta.fileSize && plan.chunkCount == meta.chunkCount &&
          plan.name == "contract.bin" && plan.targetDir == utf8Path(std::filesystem::weakly_canonical(dir)));
    CHECK(files.empty());

    CHECK(handleFileMetaStrict(files, owner, {msg.data(), n}).status == FileStatus::Accepted);
    CHECK(files.size() == 1);
    const auto firstPath = files.begin()->second.path;
    FileChunkMsg chunk;
    chunk.fileId = meta.fileId;
    chunk.chunkIndex = 0;
    std::vector<uint8_t> chunkMsg(1 + kFileChunkHeaderSize + kFileChunkSize);
    chunk.data = {chunkMsg.data() + 1 + kFileChunkHeaderSize, kFileChunkSize};
    std::fill(chunkMsg.begin() + 1 + kFileChunkHeaderSize, chunkMsg.end(), 0x41);
    const size_t cn = buildFileChunk(chunkMsg, chunk);
    CHECK(cn > 0);
    CHECK(handleFileChunk(files, owner, {chunkMsg.data(), cn}).status == FileStatus::Accepted);
    CHECK(files.begin()->second.received == 1 && incomingRemainingBytes(files.begin()->second) == 10);

    // The same contract is an idempotent retry and keeps the received chunk.
    CHECK(handleFileMetaStrict(files, owner, {msg.data(), n}).status == FileStatus::Accepted);
    CHECK(files.size() == 1);
    CHECK(files.begin()->second.path == firstPath);
    CHECK(files.begin()->second.received == 1 && incomingRemainingBytes(files.begin()->second) == 10);

    // Different declarations for the same owner/fileId are rejected without
    // replacing the original path, progress or bytes.
    auto rejected = [&](const FileMetaMsg& changed, const std::filesystem::path& unexpected) {
        std::vector<uint8_t> bad;
        const size_t bn = buildMeta(changed, bad);
        CHECK(bn > 0);
        CHECK(handleFileMetaStrict(files, owner, {bad.data(), bn}).status == FileStatus::Rejected);
        CHECK(files.size() == 1);
        CHECK(files.begin()->second.path == firstPath);
        CHECK(files.begin()->second.received == 1 && incomingRemainingBytes(files.begin()->second) == 10);
        CHECK(std::filesystem::file_size(firstPath) == meta.fileSize);
        CHECK(!std::filesystem::exists(unexpected));
    };
    FileMetaMsg conflict = meta;
    conflict.name = "renamed.bin";
    rejected(conflict, dir / "renamed.bin");
    conflict = meta;
    conflict.dir = utf8Path(other);
    rejected(conflict, other / "contract.bin");
    conflict = meta;
    conflict.fileSize = 4;
    conflict.chunkCount = 1;
    rejected(conflict, dir / "contract (1).bin");

    // A retired partial record cannot be written bare; the same contract
    // resumes it at its saved bitmap and keeps the already received chunk.
    retireIncomingFiles(files, owner, nowUs());
    CHECK(handleFileChunk(files, owner, {chunkMsg.data(), cn}).status == FileStatus::Rejected);
    CHECK(incomingRemainingBytes(files.begin()->second) == 10);
    CHECK(handleFileMetaStrict(files, owner, {msg.data(), n}).status == FileStatus::Accepted);
    CHECK(files.begin()->second.retiredAtUs == 0 && files.begin()->second.received == 1);
    CHECK(files.begin()->second.path == firstPath && incomingRemainingBytes(files.begin()->second) == 10);

    chunk.chunkIndex = 1;
    std::vector<uint8_t> lastMsg(1 + kFileChunkHeaderSize + 10);
    std::fill(lastMsg.begin() + 1 + kFileChunkHeaderSize, lastMsg.end(), 0x42);
    chunk.data = {lastMsg.data() + 1 + kFileChunkHeaderSize, 10};
    const size_t ln = buildFileChunk(lastMsg, chunk);
    CHECK(ln > 0);
    CHECK(handleFileChunk(files, owner, {lastMsg.data(), ln}).status == FileStatus::Accepted);
    CHECK(files.begin()->second.received == 2 && incomingRemainingBytes(files.begin()->second) == 0);
    CHECK(handleFileMetaStrict(files, owner, {msg.data(), n}).status == FileStatus::Accepted);
    CHECK(files.begin()->second.received == 2 && files.begin()->second.path == firstPath);
    {
        std::ifstream in(firstPath, std::ios::binary);
        std::string bytes((std::istreambuf_iterator<char>(in)), std::istreambuf_iterator<char>());
        CHECK(bytes.size() == meta.fileSize);
        CHECK(bytes.size() == meta.fileSize && bytes[0] == 0x41 && bytes[kFileChunkSize - 1] == 0x41);
        CHECK(bytes.size() == meta.fileSize && bytes[kFileChunkSize] == 0x42 && bytes.back() == 0x42);
    }
}

void testFileBrowserInspect() {
    const auto dir = makeTempDir();
    const auto path = dir / "view.bin";
    const std::string content(static_cast<size_t>(kFileChunkSize) + 123, 'v');
    {
        std::ofstream out(path, std::ios::binary);
        out << content;
    }
    FakeFileTransport tx;
    FileBrowser browser;
    FileGetMsg get;
    get.transferId = 12;
    get.startChunk = 1;
    get.path = utf8Path(path);
    const FileGetInfo info = browser.inspectFileGet(get, tx);
    CHECK(info.status == FileGetStatus::Ok && info.fileSize == content.size());
    CHECK(info.chunkCount == 2 && info.startChunk == 1);
    CHECK(info.remainingChunks() == 1 && info.remainingBytes() == 123);
    CHECK(info.name == "view.bin");
    // Inspecting neither queues metadata/data nor opens a transfer.
    CHECK(tx.messages.empty() && browser.downloadCount(1) == 0 && browser.pendingCount(1) == 0);
    tx.maxSize = content.size() - 1;
    CHECK(browser.inspectFileGet(get, tx).status == FileGetStatus::Denied);
    CHECK(tx.messages.empty());
    FileGetMsg missing = get;
    missing.path = utf8Path(dir / "missing.bin");
    CHECK(browser.inspectFileGet(missing, tx).status == FileGetStatus::NotFound);
    CHECK(tx.messages.empty());
}

void testVideoRetransmitHistory() {
    SendStore::NackEntry cooldown{1, {0, 0}};
    CHECK(cooldown.allow(0, 100));
    CHECK(!cooldown.allow(0, 5099));
    CHECK(cooldown.allow(1, 5099));
    CHECK(cooldown.allow(0, 5100));

    SendStore store;
    SendStore::NackHistory a, b;
    UvSocket socket;
    std::atomic<uint64_t> seq{0};
    const std::vector<uint8_t> data(8 * kMaxVideoPayload + 3);
    const std::array<uint8_t, 2> mask{0x81, 0xff};  // padding bits must be ignored
    auto request = [&](uint32_t id, SendStore::NackHistory& history) {
        return store.retransmit(id, 9, mask, {}, socket, 1, seq, {}, history);
    };
    store.push({0}, data);
    store.push({64}, data);  // frame ids may skip, both must stay cached
    CHECK(request(0, a) == 3);
    CHECK(request(0, b) == 3);
    CHECK(request(64, a) == 3);
    CHECK(seq == 9);
    for (uint32_t i = 65; i <= 127; ++i)
        store.push({i}, data);
    CHECK(request(0, a) == 0);
    CHECK(store.nacksUnknownFrame == 1);
    CHECK(request(64, b) == 3);
    CHECK(request(127, a) == 3);
    CHECK(store.retransmits == 15);
    auto budget = std::make_shared<VideoBudget>();
    budget->rate = 8;
    budget->next = UINT64_MAX;
    CHECK(store.retransmit(127, 9, mask, {}, socket, 1, seq, {}, b, budget) == 0);
    budget->next = 0;
    CHECK(store.retransmit(127, 9, mask, {}, socket, 1, seq, {}, b, budget) == 1);
    CHECK(!budget->reserve(100, nowUs()));
    budget->next = 0;
    uint64_t logicalTime = 1;
    unsigned packets = 0;
    CHECK(packetizeFrame(
        {128}, data, 1, seq,
        [&](std::span<uint8_t> packet) {
            logicalTime = std::max(logicalTime, budget->next);
            CHECK(budget->reserve(packet.size() + kAeadTagSize, logicalTime));
            CHECK(!budget->reserve(1, logicalTime));
            ++packets;
        },
        4));
    CHECK(packets > 9); // data plus FEC, every packet consumed the same budget

    SendStore discarded;
    SendStore::NackHistory discardedHistory;
    discarded.push({300}, data);
    discarded.push({301}, data);
    const std::vector<uint32_t> gone{300};
    discarded.discardFrames({gone.data(), gone.size()});
    CHECK(discarded.retransmit(300, 9, mask, {}, socket, 1, seq, {}, discardedHistory) == 0);
    CHECK(discarded.retransmit(301, 9, mask, {}, socket, 1, seq, {}, discardedHistory) == 3);
    discarded.discardFrame(301);
    CHECK(discarded.retransmit(301, 9, mask, {}, socket, 1, seq, {}, discardedHistory) == 0);
}

struct TestSendFrame {
    FrameInfo info;
    uint64_t enqueuedUs = 0;
};

TestSendFrame sendFrame(uint32_t id, bool key, uint64_t enqueuedUs) {
    return {{id, key ? FrameType::Key : FrameType::Delta, Codec::H264, 0}, enqueuedUs};
}

void testVideoSendQueue() {
    using Queue = remoteflash::host::VideoSendQueue<TestSendFrame>;
    constexpr uint64_t kBudget = remoteflash::host::kVideoQueueDelayBudgetUs;

    // Exact time threshold: a frame at the budget is still fresh, one
    // microsecond past it expires the whole waiting delta chain.
    {
        Queue queue;
        CHECK(queue.pushDelta(sendFrame(0, false, 1'000), 1'000).queued);
        auto fresh = queue.pop(1'000 + kBudget);
        CHECK(fresh.frame && fresh.frame->info.frameId == 0);
        CHECK(!fresh.requestKey && fresh.droppedIds.empty());

        CHECK(queue.pushDelta(sendFrame(1, false, 5'000), 5'000).queued);
        CHECK(queue.pushDelta(sendFrame(2, false, 6'000), 6'000).queued);
        auto stale = queue.pop(5'000 + kBudget + 1);
        CHECK(!stale.frame.has_value());
        CHECK(stale.requestKey);
        CHECK(stale.droppedIds.size() == 2);
        CHECK(queue.chainBroken() && queue.empty());
        CHECK(!remoteflash::host::videoFrameExpired(2'000, 1'000, kBudget));
    }

    // Breaking the chain drops later deltas without re-requesting a key, and a
    // new key recovers a complete decodable chain in frame order.
    {
        Queue queue;
        for (uint32_t i = 0; i < 4; ++i)
            CHECK(queue.pushDelta(sendFrame(i, false, 10'000 + i), 10'000 + i).queued);
        auto expired = queue.pop(10'000 + kBudget + 10);
        CHECK(!expired.frame.has_value());
        CHECK(expired.requestKey && expired.droppedIds.size() == 4);
        for (uint32_t i = 4; i < 7; ++i) {
            auto dropped = queue.pushDelta(sendFrame(i, false, 12'000), 12'000);
            CHECK(!dropped.queued && !dropped.requestKey && dropped.droppedIds.empty());
        }

        auto pushedKey = queue.pushKey(sendFrame(7, true, 20'000), 20'000);
        CHECK(pushedKey.queued && pushedKey.droppedIds.empty());
        CHECK(!queue.chainBroken());
        CHECK(queue.pushDelta(sendFrame(8, false, 20'100), 20'100).queued);
        CHECK(queue.pushDelta(sendFrame(9, false, 20'200), 20'200).queued);
        auto key = queue.pop(20'300);
        CHECK(key.frame && key.frame->info.frameId == 7 && queue.keyInFlight());

        // Deltas queued behind an in-flight key are not expired while the key
        // is still serializing.
        CHECK(queue.pushDelta(sendFrame(10, false, 20'400), 20'400).queued);
        const uint64_t late = 20'300 + 2 * kBudget;
        auto queuedLate = queue.pushDelta(sendFrame(11, false, 20'500), late);
        CHECK(queuedLate.queued && queuedLate.droppedIds.empty() && !queuedLate.requestKey);

        // Completing the key rebases the waiting chain, so the full chain is
        // delivered without another key request.
        const uint64_t keyDoneUs = 50'000;
        queue.finishFrame(true, true, keyDoneUs);
        CHECK(!queue.keyInFlight());
        for (uint32_t expected = 8; expected <= 11; ++expected) {
            auto frame = queue.pop(keyDoneUs + kBudget);
            CHECK(frame.frame && frame.frame->info.frameId == expected);
            CHECK(!frame.requestKey && frame.droppedIds.empty());
        }
        CHECK(queue.empty());
    }

    // A queued key supersedes every waiting frame, including an older queued
    // key; an aborted key does not rebase the old timestamps.
    {
        Queue queue;
        CHECK(queue.pushKey(sendFrame(20, true, 30'000), 30'000).queued);
        CHECK(queue.pushDelta(sendFrame(21, false, 30'100), 30'100).queued);
        auto replacement = queue.pushKey(sendFrame(22, true, 30'200), 30'200);
        CHECK(replacement.queued && replacement.droppedIds.size() == 2);
        CHECK(queue.size() == 1 && !queue.chainBroken());
        auto key = queue.pop(30'300);
        CHECK(key.frame && key.frame->info.frameId == 22);

        CHECK(queue.pushDelta(sendFrame(23, false, 30'400), 30'400).queued);
        queue.finishFrame(true, false, 90'000);
        CHECK(!queue.keyInFlight());
        auto stale = queue.pop(30'400 + kBudget + 1);
        CHECK(!stale.frame.has_value() && stale.requestKey && stale.droppedIds.size() == 1);
    }

    // Capacity is a memory bound; time remains the freshness policy.
    {
        Queue queue;
        for (size_t i = 0; i < remoteflash::host::kMaxPendingVideoFrames; ++i)
            CHECK(queue.pushDelta(sendFrame(static_cast<uint32_t>(i), false, 100), 100).queued);
        auto full = queue.pushDelta(sendFrame(100, false, 101), 101);
        CHECK(!full.queued && full.requestKey && full.droppedIds.empty());
        CHECK(queue.chainBroken());
    }

    // Capture-side admission expires the old chain before copying the new
    // payload, and the sender can still break the chain while that payload is
    // being prepared.
    {
        Queue queue;
        CHECK(queue.pushDelta(sendFrame(30, false, 1'000), 1'000).queued);
        CHECK(queue.pushDelta(sendFrame(31, false, 1'016), 1'016).queued);
        auto stale = queue.admitDelta(1'000 + kBudget + 1);
        CHECK(!stale.queued && stale.requestKey && stale.droppedIds.size() == 2);
        CHECK(queue.chainBroken() && queue.empty());
        CHECK(!queue.pushAdmittedDelta(sendFrame(32, false, 2'000)));

        Queue raced;
        CHECK(raced.admitDelta(3'000).queued);
        raced.markChainBroken();
        CHECK(!raced.pushAdmittedDelta(sendFrame(33, false, 3'000)));
        CHECK(raced.chainBroken());
    }

    // A long in-flight key can let its waiting delta suffix fill the queue.
    // Capacity overflow must preserve the sendable prefix, break the chain for
    // later deltas, and keep that break across the in-flight key's completion.
    {
        Queue queue;
        CHECK(queue.pushKey(sendFrame(40, true, 1'000), 1'000).queued);
        auto key = queue.pop(1'001);
        CHECK(key.frame && key.frame->info.frameId == 40 && queue.keyInFlight() && queue.outstandingKey());

        const uint64_t enqBase = 2'000;
        for (size_t i = 0; i < remoteflash::host::kMaxPendingVideoFrames; ++i) {
            const uint32_t id = static_cast<uint32_t>(41 + i);
            CHECK(queue.pushDelta(sendFrame(id, false, enqBase + i), enqBase + i).queued);
        }
        CHECK(queue.size() == remoteflash::host::kMaxPendingVideoFrames);
        auto overflow = queue.pushDelta(sendFrame(41 + 64, false, enqBase + 100), enqBase + 100);
        CHECK(!overflow.queued && overflow.requestKey && overflow.droppedIds.empty());
        CHECK(queue.chainBroken() && queue.size() == remoteflash::host::kMaxPendingVideoFrames);
        auto more = queue.pushDelta(sendFrame(42 + 64, false, enqBase + 101), enqBase + 101);
        CHECK(!more.queued && !more.requestKey && more.droppedIds.empty());

        const uint64_t keyDoneUs = enqBase + 500;
        queue.finishFrame(true, true, keyDoneUs);
        CHECK(!queue.keyInFlight());
        CHECK(queue.chainBroken());
        auto stillBroken = queue.pushDelta(sendFrame(43 + 64, false, keyDoneUs + 1), keyDoneUs + 1);
        CHECK(!stillBroken.queued && !stillBroken.requestKey && stillBroken.droppedIds.empty());

        // A new key appends after the still-fresh prefix instead of throwing
        // it away; one old tail delta is dropped to keep the hard bound, so
        // the gap sits immediately before the independent key. The earlier
        // prefix stays decodable, and the new chain resumes after the key.
        const uint32_t tailOldId = 41 + 63;
        auto newKey = queue.pushKey(sendFrame(50, true, keyDoneUs + 2), keyDoneUs + 2);
        CHECK(newKey.queued && !queue.chainBroken());
        CHECK(queue.size() == remoteflash::host::kMaxPendingVideoFrames);
        CHECK(newKey.droppedIds.size() == 1 && newKey.droppedIds.front() == tailOldId);
        for (uint32_t expected = 41; expected < tailOldId; ++expected) {
            auto pending = queue.pop(keyDoneUs + 10);
            CHECK(pending.frame && pending.frame->info.frameId == expected);
            CHECK(!pending.requestKey && pending.droppedIds.empty());
        }
        auto secondKey = queue.pop(keyDoneUs + 10);
        CHECK(secondKey.frame && secondKey.frame->info.frameId == 50 && queue.keyInFlight());
        queue.finishFrame(true, true, keyDoneUs + 20);
        CHECK(queue.pushDelta(sendFrame(51, false, keyDoneUs + 21), keyDoneUs + 21).queued);
        auto tail = queue.pop(keyDoneUs + 21);
        CHECK(tail.frame && tail.frame->info.frameId == 51);
    }

    // A queued key survives a stale delta prefix; only the expired prefix is
    // dropped before the key is sent.
    {
        Queue queue;
        CHECK(queue.pushDelta(sendFrame(60, false, 1'000), 1'000).queued);
        CHECK(queue.pushKey(sendFrame(61, true, 1'001), 1'001).queued);
        CHECK(queue.outstandingKey());
        auto popped = queue.pop(1'000 + kBudget + 1);
        CHECK(popped.frame && popped.frame->info.frameId == 61);
        CHECK(popped.droppedIds.size() == 1 && popped.droppedIds.front() == 60);
        CHECK(!popped.requestKey && queue.keyInFlight());
    }

    // A packetize failure abandons every waiting dependent frame and leaves
    // the chain broken until a new key.
    {
        Queue queue;
        CHECK(queue.pushDelta(sendFrame(70, false, 100), 100).queued);
        CHECK(queue.pushKey(sendFrame(71, true, 101), 101).queued);
        CHECK(queue.pushDelta(sendFrame(72, false, 102), 102).queued);
        auto abandoned = queue.abandonChain();
        CHECK(abandoned.size() == 3 && queue.empty() && queue.chainBroken());
        CHECK(!queue.outstandingKey());
    }
}

void testKeyFrameRequest() {
    using Request = remoteflash::host::KeyFrameRequest;
    constexpr uint64_t kCooldown = remoteflash::host::kKeyFrameCooldownUs;
    Request request;
    CHECK(!request.consume(1'000, 0, false, false));
    request.request();
    CHECK(request.ready(1'000, 0, true, false) == false);
    CHECK(request.ready(1'000, 0, false, false));
    CHECK(request.consume(1'000, 0, false, false));
    CHECK(!request.pending() && request.lastProducedUs() == 1'000);
    CHECK(!request.consume(1'000, 0, false, false));

    // Inside the cooldown the request stays pending and coalesces, then is
    // served when the cooldown expires (the static timeout keeps retrying).
    request.request();
    CHECK(!request.consume(1'000 + kCooldown - 1, 0, false, false));
    CHECK(request.pending());
    request.request();
    CHECK(request.consume(1'000 + kCooldown, 0, false, false));
    CHECK(!request.pending());

    // An outstanding queued/in-flight key defers production even after the
    // cooldown, without dropping the pending request.
    request.request();
    CHECK(!request.consume(1'000 + 2 * kCooldown, 0, true, false));
    CHECK(request.pending());
    CHECK(request.consume(1'000 + 2 * kCooldown + 1, 0, false, false));

    // Windows forced display/policy requests bypass the cooldown but still
    // wait for an outstanding key; Linux passes bypass=false.
    request.request(true);
    CHECK(request.forced() && request.pending());
    CHECK(!request.consume(1'000 + 2 * kCooldown + 2, 0, true, true));
    CHECK(request.pending() && request.forced());
    CHECK(request.consume(1'000 + 2 * kCooldown + 2, 0, false, true));
    CHECK(!request.pending() && !request.forced());

    request.request(true);
    const uint64_t forcedAt = 1'000 + 2 * kCooldown + 2;
    CHECK(!request.consume(forcedAt + 3, 0, false, false));
    CHECK(request.pending() && request.forced());
    CHECK(request.consume(forcedAt + kCooldown, 0, false, false));

    // Encoder reinit timestamp throttles like a produced key.
    const uint64_t reinitUs = 100'000'000;
    request.request();
    CHECK(!request.consume(reinitUs + 1, reinitUs, false, false));
    CHECK(request.pending());

    // A naturally produced key that is actually enqueued satisfies the
    // pending request and starts the cooldown at its enqueue time.
    const uint64_t naturalEnqueueUs = reinitUs + 50'000;
    request.produced(naturalEnqueueUs);
    CHECK(!request.pending() && !request.forced());
    CHECK(request.lastProducedUs() == naturalEnqueueUs);
    request.request();
    CHECK(!request.consume(naturalEnqueueUs + kCooldown - 1, 0, false, false));
    CHECK(request.pending());
    CHECK(request.consume(naturalEnqueueUs + kCooldown, 0, false, false));

    // A slow encode's earlier consume timestamp must not shorten the cooldown
    // once the key reaches the send queue.
    const uint64_t consumeAt = naturalEnqueueUs + 2 * kCooldown;
    request.request();
    CHECK(request.consume(consumeAt, 0, false, false));
    const uint64_t enqueuedUs = consumeAt + 2 * kCooldown;
    request.produced(enqueuedUs);
    CHECK(request.lastProducedUs() == enqueuedUs);
    request.request();
    CHECK(!request.consume(enqueuedUs + kCooldown - 1, 0, false, false));
    CHECK(request.pending());
    CHECK(request.consume(enqueuedUs + kCooldown, 0, false, false));
}

void testFileBrowserHeldBack() {
    const auto dir = makeTempDir();
    {
        std::ofstream out(dir / "a.txt");
        out << "hello";
    }

    FakeFileTransport tx;
    FileBrowser browser;
    DirListMsg req;
    req.requestId = 21;
    req.path = utf8Path(dir);
    tx.refuse = true;  // the reliable window is full
    browser.onDirList(req, 1, tx);
    browser.pump(1, tx);
    CHECK(tx.messages.empty());
    CHECK(browser.pendingCount(1) == 1);

    // The page is not lost: it goes out as soon as the channel has room.
    tx.refuse = false;
    browser.pump(1, tx);
    CHECK(browser.pendingCount(1) == 0);
    CHECK(tx.messages.size() == 1);
    DirListResultMsg res;
    CHECK(parseDirListResult(tx.messages[0], res));
    CHECK(res.requestId == 21 && res.last && res.entries.size() == 1);
}

void testUploadHashAndPersistence() {
    using namespace remoteflash;
    const auto dir = makeTempDir();
    const UploadOwner owner{42, false};
    const std::string content(kFileChunkSize + 17, 'z');
    const CryptoKey digest = fileHash(content);
    FileMetaMsg meta;
    meta.auth = {1, 1};
    meta.fileId = 9;
    meta.chunkCount = 2;
    meta.fileSize = content.size();
    meta.name = "persist.bin";
    meta.hasHash = true;
    meta.hash = digest;
    IncomingFileMap files;
    std::vector<uint8_t> metaBuf(1 + kFileMetaHeaderSize + meta.name.size() + kFileMetaTailSize + kFileHashSize);
    size_t n = buildFileMeta(metaBuf, meta);
    CHECK(n != 0 && handleFileMetaStrict(files, owner, {metaBuf.data(), n}).status == FileStatus::Accepted);

    auto sendChunk = [&](IncomingFileMap& map, uint32_t index, const std::string& data) {
        FileChunkMsg chunk;
        chunk.auth = {1, 1};
        chunk.fileId = 9;
        chunk.chunkIndex = index;
        chunk.data = {reinterpret_cast<const uint8_t*>(data.data()), data.size()};
        std::vector<uint8_t> buf(1 + kFileChunkHeaderSize + data.size());
        const size_t len = buildFileChunk(buf, chunk);
        CHECK(len != 0);
        return handleFileChunk(map, owner, {buf.data(), len});
    };
    CHECK(sendChunk(files, 0, content.substr(0, kFileChunkSize)).status == FileStatus::Accepted);

    // Persist the partial upload and a nonce-less session record; only the
    // nonce-keyed record survives a host restart.
    const auto statePath = (dir / "uploads.state").string();
    const UploadOwner sessionOwner{77, true};
    FileMetaMsg sessionMeta = meta;
    sessionMeta.fileId = 10;
    std::vector<uint8_t> sessionBuf(metaBuf.size());
    CHECK(buildFileMeta(sessionBuf, sessionMeta) != 0);
    CHECK(handleFileMetaStrict(files, sessionOwner, {sessionBuf.data(), sessionBuf.size()}).status ==
          FileStatus::Accepted);
    CHECK(saveIncomingFiles(files, statePath));

    IncomingFileMap restored;
    CHECK(loadIncomingFiles(restored, statePath, 1'000'000));
    CHECK(restored.find(FileKey{sessionOwner, 10}) == restored.end());
    const auto resumed = restored.find(FileKey{owner, 9});
    CHECK(resumed != restored.end());
    CHECK(resumed->second.received == 1 && resumed->second.hasHash && resumed->second.hash == digest &&
          resumed->second.retiredAtUs == 1'000'000);
    CHECK(handleFileMetaStrict(restored, owner, {metaBuf.data(), n}).status == FileStatus::Accepted);
    CHECK(sendChunk(restored, 1, content.substr(kFileChunkSize)).status == FileStatus::Accepted);
    IncomingFile& f = restored.find(FileKey{owner, 9})->second;
    CHECK(f.received == 2 && f.verifying && f.out.is_open() == false);
    bool done = false;
    bool matched = false;
    while (!done)
        CHECK(verifyIncomingFile(f, 64 * 1024, done, matched));
    CHECK(done && matched && f.verified);

    // A mismatching declared hash reports failure instead of success.
    FileMetaMsg bad = meta;
    bad.fileId = 11;
    bad.fileSize = kFileChunkSize;
    bad.chunkCount = 1;
    bad.hash[0] ^= 0xFF;
    std::vector<uint8_t> badBuf(metaBuf.size());
    CHECK(buildFileMeta(badBuf, bad) != 0);
    IncomingFileMap badFiles;
    CHECK(handleFileMetaStrict(badFiles, owner, {badBuf.data(), badBuf.size()}).status == FileStatus::Accepted);
    FileChunkMsg c0;
    c0.auth = {1, 1};
    c0.fileId = 11;
    c0.chunkIndex = 0;
    c0.data = {reinterpret_cast<const uint8_t*>(content.data()), kFileChunkSize};
    std::vector<uint8_t> c0Buf(1 + kFileChunkHeaderSize + kFileChunkSize);
    CHECK(buildFileChunk(c0Buf, c0) != 0);
    CHECK(handleFileChunk(badFiles, owner, {c0Buf.data(), c0Buf.size()}).status == FileStatus::Accepted);
    IncomingFile& badFile = badFiles.find(FileKey{owner, 11})->second;
    done = false;
    while (!done) {
        CHECK(verifyIncomingFile(badFile, 64 * 1024, done, matched));
        if (!badFile.verifying && !done)
            break;
    }
    CHECK(done && !matched && !badFile.verified);
}

void testFileUploadHashRules() {
    using namespace remoteflash;
    const auto staging = makeTempDir();
    const UploadOwner owner{88, false};
    IncomingFileMap files;

    FileMetaMsg meta;
    meta.auth = {1, 1};
    meta.fileId = 1;
    meta.chunkCount = 1;
    meta.fileSize = 4;
    meta.name = "nohash.bin";
    std::vector<uint8_t> buf(1 + kFileMetaHeaderSize + meta.name.size() + kFileMetaTailSize + kFileHashSize);
    size_t n = buildFileMeta(buf, meta);  // hasHash = false: valid wire layout, invalid for normal uploads
    CHECK(n == 1 + kFileMetaHeaderSize + meta.name.size() + kFileMetaTailSize);
    CHECK(!inspectFileMeta(files, owner, {buf.data(), n}).ok);
    CHECK(handleFileMeta(files, owner, {buf.data(), n}).status == FileStatus::Rejected);
    CHECK(files.empty());

    // Clipboard staging accepts FileMeta without a hash (optional real hash).
    FileMetaMsg clip = meta;
    clip.fileId = 2;
    clip.name = "clip.bin";
    clip.flags = kFileMetaFlagClipboard;
    n = buildFileMeta(buf, clip);
    CHECK(n > 0);
    CHECK(handleFileMetaStaged(files, owner, {buf.data(), n}, staging).status == FileStatus::Accepted);
    FileChunkMsg chunk;
    chunk.auth = {1, 1};
    chunk.fileId = 2;
    chunk.chunkIndex = 0;
    const std::string data = "data";
    chunk.data = {reinterpret_cast<const uint8_t*>(data.data()), data.size()};
    std::vector<uint8_t> chunkBuf(1 + kFileChunkHeaderSize + data.size());
    const size_t cn = buildFileChunk(chunkBuf, chunk);
    CHECK(cn > 0);
    CHECK(handleFileChunk(files, owner, {chunkBuf.data(), cn}).status == FileStatus::Accepted);
    const auto plain = files.find(FileKey{owner, 2});
    CHECK(plain != files.end() && plain->second.flags == kFileMetaFlagClipboard && !plain->second.hasHash &&
          plain->second.received == 1 && !plain->second.verifying);

    // When clipboard staging carries a real hash, it is verified as usual.
    clip.fileId = 3;
    clip.hasHash = true;
    clip.hash = fileHash(data);
    n = buildFileMeta(buf, clip);
    CHECK(n == 1 + kFileMetaHeaderSize + clip.name.size() + kFileMetaTailSize + kFileHashSize);
    CHECK(handleFileMetaStaged(files, owner, {buf.data(), n}, staging).status == FileStatus::Accepted);
    chunk.fileId = 3;
    CHECK(buildFileChunk(chunkBuf, chunk) == cn);
    CHECK(handleFileChunk(files, owner, {chunkBuf.data(), cn}).status == FileStatus::Accepted);
    auto hashed = files.find(FileKey{owner, 3});
    CHECK(hashed != files.end() && hashed->second.hasHash && hashed->second.verifying);
    bool done = false;
    bool matched = false;
    while (!done)
        CHECK(verifyIncomingFile(hashed->second, 64, done, matched));
    CHECK(done && matched && hashed->second.verified);
}

void testClipboardWorkerFiles() {
    using namespace remoteflash;
    ClipboardState clip;
    Clipboard board;
    auto token = std::make_shared<std::atomic<bool>>(true);
    std::vector<ClipFileDesc> descriptors{{0, 5, "a.txt"}};
    std::vector<uint8_t> encoded(kClipTextMaxBytes);
    const size_t n = buildClipFileList(encoded, descriptors);
    CHECK(n != 0);
    std::string data(reinterpret_cast<const char*>(encoded.data()), n);
    auto bridge = std::make_shared<ClipFileBridge>(7, token, descriptors);
    clip.incoming.push_back({5, 7, static_cast<uint8_t>(ClipMode::Files), data, token, bridge});
    runClipboardWorker(clip, board, board.run, 2);
    CHECK(clip.results.size() == 1 && clip.results.back().status == static_cast<uint8_t>(ClipStatus::Applied));
    CHECK(board.contents == data && clip.activeFileBridge == bridge && clip.activeFileSessionId == 5);
    CHECK(!bridge->acquire(1, data));  // out of range never blocks
}

#ifdef _WIN32
class TestClipSource final : public ClipFileContentSource {
public:
    explicit TestClipSource(std::string path) : path_(std::move(path)) {}
    bool authorized() const override { return allowed; }
    bool acquire(uint32_t index, std::string& localPathUtf8) override {
        if (!allowed || index != 1)
            return false;
        localPathUtf8 = path_;
        return true;
    }
    std::string path_;
    bool allowed = true;
};

void testWindowsFileClipboard() {
    const bool coInit = SUCCEEDED(CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED));
    const auto root = makeTempDir() / "cliproot";
    std::filesystem::create_directories(root / "sub");
    std::filesystem::create_directories(root / "empty");
    const auto file = root / "sub" / "inner.txt";
    {
        std::ofstream out(file, std::ios::binary);
        out << "hello";
    }

    // CF_HDROP with a nested folder: relative names use '/' on the wire and
    // must pass MAX_PATH after conversion to FILEDESCRIPTORW's '\'.
    std::wstring widePath = root.native();
    std::vector<wchar_t> dropData;
    dropData.insert(dropData.end(), widePath.begin(), widePath.end());
    dropData.push_back(L'\0');
    dropData.push_back(L'\0');
    const size_t dropBytes = sizeof(DROPFILES) + dropData.size() * sizeof(wchar_t);
    HGLOBAL drop = GlobalAlloc(GHND, dropBytes);
    CHECK(drop != nullptr);
    if (drop) {
        auto* header = static_cast<DROPFILES*>(GlobalLock(drop));
        CHECK(header != nullptr);
        if (header) {
            *header = DROPFILES{};
            header->pFiles = sizeof(DROPFILES);
            header->fWide = TRUE;
            std::memcpy(reinterpret_cast<uint8_t*>(header) + sizeof(DROPFILES), dropData.data(),
                        dropData.size() * sizeof(wchar_t));
            GlobalUnlock(drop);
            WinClipboardFileSnapshot snapshot;
            std::string error;
            CHECK(winClipboardParseFileDrop(drop, snapshot, error));
            const std::string base = utf8Path(root.filename());
            auto findName = [&](const std::string& name) -> const ClipFileDesc* {
                for (const auto& desc : snapshot.descriptors)
                    if (desc.name == name)
                        return &desc;
                return nullptr;
            };
            const auto* top = findName(base);
            const auto* sub = findName(base + "/sub");
            const auto* empty = findName(base + "/empty");
            const auto* inner = findName(base + "/sub/inner.txt");
            CHECK(top && top->isDirectory() && sub && sub->isDirectory() && empty && empty->isDirectory());
            CHECK(inner && !inner->isDirectory() && inner->size == 5);
            if (inner) {
                for (size_t i = 0; i < snapshot.descriptors.size(); ++i) {
                    if (&snapshot.descriptors[i] == inner)
                        CHECK(snapshot.paths[i] == utf8Path(file));
                }
            }
            CHECK(snapshot.descriptors.size() == 4);
        }
        GlobalFree(drop);
    }

    // A valid single-component name longer than MAX_PATH WCHARs is rejected
    // before the clipboard thread is touched.
    {
        std::vector<ClipFileDesc> tooLong{{0, 1, std::string(300, 'x')}};
        std::string error;
        CHECK(!winClipboardPublishFiles(tooLong, std::make_shared<TestClipSource>(utf8Path(file)), error));
        CHECK(!error.empty());
    }

    // Virtual delayed file IDataObject: enumeration, descriptor layout,
    // TYMED bitmask consistency, ISequentialStream QI and IStream EOF rules.
    std::vector<ClipFileDesc> descriptors{
        {kClipFileFlagDirectory, 0, "folder"},
        {0, 5, "folder/inner.txt"},
    };
    auto source = std::make_shared<TestClipSource>(utf8Path(file));
    IDataObject* object = winClipboardCreateFileDataObject(descriptors, source);
    CHECK(object != nullptr);
    if (!object) {
        if (coInit)
            CoUninitialize();
        return;
    }
    IEnumFORMATETC* formats = nullptr;
    CHECK(SUCCEEDED(object->EnumFormatEtc(DATADIR_GET, &formats)) && formats);
    if (formats) {
        FORMATETC listed[4]{};
        ULONG fetched = 0;
        CHECK(formats->Next(4, listed, &fetched) == S_FALSE && fetched == 3);
        formats->Release();
    }
    const CLIPFORMAT groupFormat = static_cast<CLIPFORMAT>(RegisterClipboardFormatW(L"FileGroupDescriptorW"));
    const CLIPFORMAT contentsFormat = static_cast<CLIPFORMAT>(RegisterClipboardFormatW(L"FileContents"));
    const CLIPFORMAT nameFormat = static_cast<CLIPFORMAT>(RegisterClipboardFormatW(L"FileNameW"));
    FORMATETC groupFmt{};
    groupFmt.cfFormat = groupFormat;
    groupFmt.dwAspect = DVASPECT_CONTENT;
    groupFmt.lindex = -1;
    groupFmt.tymed = TYMED_HGLOBAL | TYMED_ISTREAM;
    CHECK(object->QueryGetData(&groupFmt) == S_OK);
    STGMEDIUM medium{};
    CHECK(SUCCEEDED(object->GetData(&groupFmt, &medium)) && medium.tymed == TYMED_HGLOBAL);
    if (medium.tymed == TYMED_HGLOBAL && medium.hGlobal) {
        auto* group = static_cast<FILEGROUPDESCRIPTORW*>(GlobalLock(medium.hGlobal));
        CHECK(group && group->cItems == 2);
        if (group && group->cItems == 2) {
            CHECK((group->fgd[0].dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) != 0);
            CHECK(std::wcscmp(group->fgd[0].cFileName, L"folder") == 0);
            CHECK((group->fgd[1].dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0);
            CHECK(group->fgd[1].nFileSizeLow == 5);
            CHECK(std::wcscmp(group->fgd[1].cFileName, L"folder\\inner.txt") == 0);
        }
        GlobalUnlock(medium.hGlobal);
        ReleaseStgMedium(&medium);
    }
    FORMATETC contentFmt{};
    contentFmt.cfFormat = contentsFormat;
    contentFmt.dwAspect = DVASPECT_CONTENT;
    contentFmt.lindex = 1;
    contentFmt.tymed = TYMED_ISTREAM | TYMED_HGLOBAL;
    CHECK(object->QueryGetData(&contentFmt) == S_OK);
    medium = {};
    CHECK(SUCCEEDED(object->GetData(&contentFmt, &medium)) && medium.tymed == TYMED_ISTREAM && medium.pstm);
    if (medium.tymed == TYMED_ISTREAM && medium.pstm) {
        IStream* stream = medium.pstm;
        ISequentialStream* sequential = nullptr;
        CHECK(SUCCEEDED(stream->QueryInterface(IID_ISequentialStream, reinterpret_cast<void**>(&sequential))) &&
              sequential);
        if (sequential)
            sequential->Release();
        IStream* streamAgain = nullptr;
        CHECK(SUCCEEDED(stream->QueryInterface(IID_IStream, reinterpret_cast<void**>(&streamAgain))) && streamAgain);
        if (streamAgain)
            streamAgain->Release();
        char buffer[16]{};
        ULONG got = 0;
        CHECK(stream->Read(buffer, sizeof(buffer), &got) == S_FALSE);
        CHECK(got == 5 && std::memcmp(buffer, "hello", 5) == 0);
        CHECK(stream->Read(buffer, 1, &got) == S_FALSE && got == 0);
        LARGE_INTEGER zero{};
        ULARGE_INTEGER pos{};
        CHECK(SUCCEEDED(stream->Seek(zero, STREAM_SEEK_SET, &pos)) && pos.QuadPart == 0);
        CHECK(stream->Read(buffer, 5, &got) == S_OK && got == 5);
        CHECK(SUCCEEDED(stream->Seek(zero, STREAM_SEEK_SET, &pos)));
        IStream* dest = nullptr;
        CHECK(SUCCEEDED(CreateStreamOnHGlobal(nullptr, TRUE, &dest)) && dest);
        if (dest) {
            ULARGE_INTEGER count{};
            count.QuadPart = 100;
            ULARGE_INTEGER readCount{}, written{};
            CHECK(SUCCEEDED(stream->CopyTo(dest, count, &readCount, &written)));
            CHECK(readCount.QuadPart == 5 && written.QuadPart == 5);
            dest->Release();
        }
        ReleaseStgMedium(&medium);
    }
    FORMATETC dirFmt = contentFmt;
    dirFmt.lindex = 0;
    CHECK(object->QueryGetData(&dirFmt) == S_FALSE);
    medium = {};
    CHECK(object->GetData(&dirFmt, &medium) == STG_E_INVALIDFUNCTION);
    FORMATETC badIndex = contentFmt;
    badIndex.lindex = 2;
    CHECK(object->QueryGetData(&badIndex) == DV_E_LINDEX);
    FORMATETC badTymed = contentFmt;
    badTymed.tymed = TYMED_HGLOBAL;
    CHECK(object->QueryGetData(&badTymed) == DV_E_TYMED);
    FORMATETC nameFmt{};
    nameFmt.cfFormat = nameFormat;
    nameFmt.dwAspect = DVASPECT_CONTENT;
    nameFmt.lindex = 1;
    nameFmt.tymed = TYMED_HGLOBAL | TYMED_ISTREAM;
    CHECK(object->QueryGetData(&nameFmt) == S_OK);
    medium = {};
    CHECK(SUCCEEDED(object->GetData(&nameFmt, &medium)) && medium.tymed == TYMED_HGLOBAL);
    if (medium.tymed == TYMED_HGLOBAL && medium.hGlobal) {
        const auto* name = static_cast<const wchar_t*>(GlobalLock(medium.hGlobal));
        CHECK(name && std::wcscmp(name, L"folder\\inner.txt") == 0);
        if (name)
            GlobalUnlock(medium.hGlobal);
        ReleaseStgMedium(&medium);
    }
    object->Release();
    if (coInit)
        CoUninitialize();
}
#endif

}  // namespace

static void testResourceLimits() {
    using P = ResourcePolicy;
    P p;
    CHECK(p.allow() == kCapsDefined);
    p.flags &= ~((1u << P::Keyboard) | (1u << P::ClipboardRead) | (1u << P::Hevc) | (1u << P::Chroma444) |
                 (1u << P::RelayAudio));
    CHECK(!(p.allow() & (kCapKeyPhysical | kCapPasteVersioned | kCapClipFromHost)));
    CHECK((p.allow() & grantAllow(kGrantView)) == 0);
    CHECK((p.allow() & grantAllow(kGrantInput)) == (kCapPointer | kCapTextEdit));
    CHECK(p.audio(0) && !p.audio(2));
    p.paths[2] = {2500, 24, 1280, 720, 800};
    const MediaInfoMsg info{kCodecCapH264 | kCodecCapHevc, kChromaCapYuv420 | kChromaCapYuv444, 60, 10};
    const MediaInfoMsg infoNew{kCodecCapH264 | kCodecCapHevc | kCodecCapAv1 | kCodecCapVp9,
                               kChromaCapYuv420 | kChromaCapYuv444, 60, 10};
    CHECK((p.media(infoNew, 0).codecCaps & kCodecCapNewCodecs) == kCodecCapNewCodecs);
    P noNew;
    noNew.flags &= ~((1u << P::Av1) | (1u << P::Vp9));
    CHECK((noNew.media(infoNew, 0).codecCaps & kCodecCapNewCodecs) == 0);
    CHECK((noNew.media(infoNew, 0).codecCaps & (kCodecCapH264 | kCodecCapHevc)) == (kCodecCapH264 | kCodecCapHevc));
    CHECK(p.media(info, 0).maxFps == 60 && p.media(info, 0).maxBitrateMbps == 10);
    const auto capped = p.media(info, 2);
    CHECK(capped.maxFps == 24 && capped.maxBitrateMbps == 2);
    CHECK(capped.maxVideoKbps == 2500 && capped.policyOptions == 7);
    CHECK(p.media(info, 0).maxVideoKbps == 10000);
    P menu;
    menu.paths[1].video = 35500;
    menu.flags &= ~(1u << P::Original);
    CHECK(menu.media({}, 1).maxVideoKbps == 35500 && menu.media({}, 1).policyOptions == 6);
    CHECK(menu.media(info, 1).maxVideoKbps == 10000);
    menu.flags &= ~(1u << P::Quality);
    CHECK(menu.media({}, 1).policyOptions == 4);
    menu.flags &= ~(1u << P::CustomFps);
    CHECK(menu.media({}, 1).policyOptions == 0);
    CHECK(menu.media({}, 0).maxVideoKbps == 0);
    CHECK(menu.videoEnabled(0));
    menu.paths[0].video = 0;
    CHECK(!menu.videoEnabled(0));
    menu.limits[P::SessionKbps] = 0;
    CHECK(!menu.videoEnabled(2));
    CHECK(capped.codecCaps == kCodecCapH264 && capped.chromaCaps == kChromaCapYuv420);
    p.limits[P::SessionKbps] = 700;
    CHECK(p.media(info, 2).maxVideoKbps == 700);
    CHECK(p.ceiling(2).video == 700 && p.ceiling(0).video == UINT32_MAX);
    const auto [width, height] = p.ceiling(2).scaledSize(2560, 1600);
    CHECK(width == 1152 && height == 720);
    p.flags &= ~(1u << P::Original);
    const auto [smallWidth, smallHeight] = p.ceiling(0).scaledSize(1920, 1080);
    CHECK(smallWidth == 1920 && smallHeight == 1080);
    p.limits[P::UploadKbps] = 400;
    p.limits[P::DailyBytes] = 5000;
    p.limits[P::MonthlyBytes] = 6000;
    p.limits[P::BatchBytes] = 4000;
    FileBudget b;
    b.roll(86400);
    CHECK(b.permits(p, 0, 4000) && !b.permits(p, 1, 4000));
    const auto checkpoint = (makeTempDir() / "quota").string();
    b.checkpoint = checkpoint;
    CHECK(b.charge(p, 2, true, 4000, 1000, 34));
    FileBudget immediate;
    CHECK(immediate.load(checkpoint) && immediate.daily == 4000 && immediate.monthly == 4000);
    immediate.checkpoint = checkpoint + "/bad";
    CHECK(!immediate.charge(p, 2, false, 10, 90000, 34) && immediate.failed);
    immediate.checkpoint = checkpoint;
    CHECK(!immediate.charge(p, 2, false, 10, 100000, 34));
    ClientState state;
    state.policyGeneration = 2;
    state.mediaAppliedGeneration = 1;
    CHECK(!state.mediaResult(true, false).has_value());
    CHECK(state.mediaResult(true, true) == false);
    state.mediaAppliedGeneration = 2;
    CHECK(state.mediaResult(true, false) == true);
    state.mediaFailedGeneration = 2;
    CHECK(state.mediaResult(true, false) == false);
    CHECK(state.mediaResult(false, false) == true);
    CHECK(!b.ready(2, false, 40999) && b.ready(2, false, 41000));
    CHECK(!b.ready(0, true, 80999) && b.ready(2, true, 81000));
    CHECK(!b.permits(p, 0, 1001));
    CHECK(b.save(34) && !b.save(32) && b.save(35));
    FileBudget restored;
    CHECK(restored.load(checkpoint) && restored.serialFloor == 35 && restored.daily == 4000);
    CHECK(!restored.permits(p, 0, 1001));
    b.roll(2 * 86400);
    CHECK(b.permits(p, 0, 2000) && !b.permits(p, 0, 2001));
    b.roll(32 * 86400);
    CHECK(b.permits(p, 0, 4000));
}

static void testMediaNegotiation() {
    using host::MediaNegotiationPolicy;
    using media::ChromaMode;
    const media::EncoderCaps full{kCodecCapH264 | kCodecCapHevc, true, true};
    const media::EncoderCaps no444{kCodecCapH264 | kCodecCapHevc, false, true};
    const media::EncoderCaps withNew{kCodecCapH264 | kCodecCapHevc | kCodecCapAv1 | kCodecCapVp9, true, true};
    const uint8_t android = kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444;
    const uint8_t reserved444 = kCodecCapH264 | kCodecCapHevc | (1u << 2);
    const uint8_t desktop = kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444 | kCodecCapHevcChroma444;
    const uint8_t no444Caps = kCodecCapH264 | kCodecCapHevc;
    const uint8_t newDesktop =
        kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444 | kCodecCapHevcChroma444 | kCodecCapAv1 | kCodecCapVp9;
    MediaNegotiationPolicy all;
    MediaNegotiationPolicy no420;
    no420.allowChroma420 = false;

    const auto resolve = [&](uint8_t clientCaps, uint8_t codecPref, uint8_t chromaPref, const media::EncoderCaps& caps,
                             const MediaNegotiationPolicy& policy) {
        return host::resolveMediaRequirement(false, Codec::Hevc, false, ChromaMode::Yuv420, caps, clientCaps, codecPref,
                                             chromaPref, policy);
    };

    // Automatic codec selection prefers HEVC; an Android client advertising
    // H.264 4:4:4 only falls back to 4:2:0 on HEVC when 4:2:0 is permitted.
    auto req = resolve(android, kMediaCodecAuto, kMediaChromaYuv444, full, all);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Yuv420);
    req = resolve(android, kMediaCodecAuto, kMediaChromaAuto, full, all);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Yuv420);
    req = resolve(android, static_cast<uint8_t>(Codec::H264), kMediaChromaYuv444, full, all);
    CHECK(req && req->codec == Codec::H264 && req->chroma == ChromaMode::Yuv444);

    // Removing 4:2:0 requires choosing a codec this client can decode in 4:4:4
    // even though its preference/default would otherwise pick HEVC.
    req = resolve(android, kMediaCodecAuto, kMediaChromaAuto, full, no420);
    CHECK(req && req->codec == Codec::H264 && req->chroma == ChromaMode::Yuv444);
    req = resolve(android, static_cast<uint8_t>(Codec::Hevc), kMediaChromaYuv444, full, no420);
    CHECK(req && req->codec == Codec::H264 && req->chroma == ChromaMode::Yuv444);
    req = host::resolveMediaRequirement(true, Codec::Hevc, false, ChromaMode::Yuv420, full, android, kMediaCodecAuto,
                                        kMediaChromaAuto, no420);
    CHECK(req && req->codec == Codec::H264 && req->chroma == ChromaMode::Yuv444);

    // Gray stays Gray when 4:2:0 is removed; it is not promoted to 4:4:4 and
    // does not require a client 4:4:4 decoder.
    req = resolve(no444Caps, kMediaCodecAuto, kMediaChromaGray, full, no420);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Gray);
    req = host::resolveMediaRequirement(false, Codec::Hevc, true, ChromaMode::Gray, full, no444Caps, kMediaCodecAuto,
                                        kMediaChromaAuto, no420);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Gray);

    // No legal 4:4:4 path yields no requirement rather than prohibited 4:2:0.
    CHECK(!resolve(no444Caps, kMediaCodecAuto, kMediaChromaAuto, full, no420).has_value());
    CHECK(!resolve(android, kMediaCodecAuto, kMediaChromaAuto, no444, no420).has_value());
    MediaNegotiationPolicy no444Policy = no420;
    no444Policy.allowChroma444 = false;
    CHECK(!resolve(desktop, kMediaCodecAuto, kMediaChromaAuto, full, no444Policy).has_value());

    // Only the per-codec bits grant 4:4:4; the removed global bit grants none.
    CHECK(!resolve(reserved444, kMediaCodecAuto, kMediaChromaAuto, full, no420).has_value());
    req = resolve(desktop, kMediaCodecAuto, kMediaChromaAuto, full, no420);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Yuv444);
    req = resolve(desktop, kMediaCodecAuto, kMediaChromaYuv444, full, all);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Yuv444);

    // Policy codec restrictions are part of selection, not an after-the-fact
    // override, so an unavailable codec is never selected.
    MediaNegotiationPolicy noH264 = no420;
    noH264.allowH264 = false;
    CHECK(!resolve(android, kMediaCodecAuto, kMediaChromaAuto, full, noH264).has_value());
    const uint8_t hevc444Caps = kCodecCapH264 | kCodecCapHevc | kCodecCapHevcChroma444;
    req = resolve(hevc444Caps, kMediaCodecAuto, kMediaChromaAuto, full, noH264);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Yuv444);
    MediaNegotiationPolicy noHevc;
    noHevc.allowHevc = false;
    req = resolve(desktop, kMediaCodecAuto, kMediaChromaAuto, full, noHevc);
    CHECK(req && req->codec == Codec::H264 && req->chroma == ChromaMode::Yuv420);
    MediaNegotiationPolicy noHevcOnly444 = noHevc;
    noHevcOnly444.allowChroma420 = false;
    req = resolve(android, kMediaCodecAuto, kMediaChromaAuto, full, noHevcOnly444);
    CHECK(req && req->codec == Codec::H264 && req->chroma == ChromaMode::Yuv444);

    // Explicit host chroma clamps to 4:2:0 when 4:4:4 is unusable and 4:2:0
    // is allowed; without a legal codec it yields no requirement.
    req = host::resolveMediaRequirement(false, Codec::Hevc, true, ChromaMode::Yuv444, full, no444Caps, kMediaCodecAuto,
                                        kMediaChromaAuto, all);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Yuv420);

    // Unknown client caps (0) remain unrestricted for 4:4:4.
    req = resolve(0, kMediaCodecAuto, kMediaChromaYuv444, full, all);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Yuv444);

    // An empty encoder probe still tries a codec when 4:2:0 is allowed, but
    // cannot satisfy a 4:4:4-only policy.
    const media::EncoderCaps emptyProbe{0, false, true};
    req = resolve(android, kMediaCodecAuto, kMediaChromaAuto, emptyProbe, all);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Yuv420);
    CHECK(!resolve(android, kMediaCodecAuto, kMediaChromaAuto, emptyProbe, no420).has_value());

    // AV1/VP9 are only selected for an explicit requirement; automatic stays
    // HEVC/H.264. Legacy caps==0 clients never imply the new explicit bits.
    req = resolve(newDesktop, kMediaCodecAuto, kMediaChromaAuto, withNew, all);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Yuv420);
    req = resolve(newDesktop, static_cast<uint8_t>(Codec::Av1), kMediaChromaAuto, withNew, all);
    CHECK(req && req->codec == Codec::Av1 && req->chroma == ChromaMode::Yuv420);
    req = resolve(newDesktop, static_cast<uint8_t>(Codec::Vp9), kMediaChromaAuto, withNew, all);
    CHECK(req && req->codec == Codec::Vp9 && req->chroma == ChromaMode::Yuv420);
    req = host::resolveMediaRequirement(true, Codec::Av1, false, ChromaMode::Yuv420, withNew, newDesktop,
                                        kMediaCodecAuto, kMediaChromaAuto, all);
    CHECK(req && req->codec == Codec::Av1);
    // Unadvertised new codec requests fall back to a legal legacy codec,
    // and a legacy caps==0 client never receives a new codec.
    req = resolve(0, static_cast<uint8_t>(Codec::Av1), kMediaChromaYuv444, withNew, all);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Yuv444);
    req = resolve(android, static_cast<uint8_t>(Codec::Av1), kMediaChromaAuto, withNew, all);
    CHECK(req && req->codec == Codec::Hevc);
    req = resolve(kCodecCapH264, static_cast<uint8_t>(Codec::Av1), kMediaChromaAuto, withNew, all);
    CHECK(req && req->codec == Codec::H264);
    // New codecs are 4:2:0 only: 4:4:4 request clamps to 4:2:0 when allowed;
    // without 4:2:0 policy the codec is not deliverable (unless Gray).
    req = resolve(newDesktop, static_cast<uint8_t>(Codec::Av1), kMediaChromaYuv444, withNew, all);
    CHECK(req && req->codec == Codec::Av1 && req->chroma == ChromaMode::Yuv420);
    req = resolve(newDesktop, static_cast<uint8_t>(Codec::Av1), kMediaChromaAuto, withNew, no420);
    CHECK(req && req->codec == Codec::Hevc && req->chroma == ChromaMode::Yuv444);
    CHECK(!resolve(kCodecCapAv1, static_cast<uint8_t>(Codec::Av1), kMediaChromaAuto, withNew, no420).has_value());
    req = resolve(kCodecCapVp9, static_cast<uint8_t>(Codec::Vp9), kMediaChromaGray, withNew, no420);
    CHECK(req && req->codec == Codec::Vp9 && req->chroma == ChromaMode::Gray);
    // Policy codec permissions gate new codecs like legacy ones.
    MediaNegotiationPolicy noNew = all;
    noNew.allowAv1 = false;
    req = resolve(newDesktop, static_cast<uint8_t>(Codec::Av1), kMediaChromaAuto, withNew, noNew);
    CHECK(req && req->codec == Codec::Hevc);
    MediaNegotiationPolicy noNew2 = all;
    noNew2.allowVp9 = false;
    req = resolve(newDesktop, static_cast<uint8_t>(Codec::Vp9), kMediaChromaAuto, withNew, noNew2);
    CHECK(req && req->codec == Codec::Hevc);
    // Host probe bits must be real: a host without AV1 never selects it.
    req = resolve(newDesktop, static_cast<uint8_t>(Codec::Av1), kMediaChromaAuto, full, all);
    CHECK(req && req->codec == Codec::Hevc);
    // Auto falls through to new codecs only when neither legacy codec can
    // deliver (explicit av1-only policy/client). Old caps==0 still stays legacy.
    MediaNegotiationPolicy av1Only = all;
    av1Only.allowH264 = av1Only.allowHevc = false;
    req = resolve(kCodecCapAv1, kMediaCodecAuto, kMediaChromaAuto, withNew, av1Only);
    CHECK(req && req->codec == Codec::Av1 && req->chroma == ChromaMode::Yuv420);
    CHECK(!resolve(0, kMediaCodecAuto, kMediaChromaAuto, withNew, av1Only).has_value());
}

void testMonitorList() {
    using namespace remoteflash;
    using namespace remoteflash::media;
    CHECK(host::sanitizeMonitorName("", 3) == "Display 4");
    CHECK(host::sanitizeMonitorName("A\xFF\x01"
                                    "B",
                                    0) == "AB");
    CHECK(host::sanitizeMonitorName(std::string(80, 'x'), 0).size() == kMonitorNameMaxBytes);
    CHECK(host::monitorSelectionMatches(2, 2, "DP-1", "DP-1", "", ""));
    CHECK(host::monitorSelectionMatches(2, 2, "", "anything", "DISPLAY#A", "DISPLAY#A"));
    CHECK(host::monitorSelectionMatches(2, 2, "", "", "", ""));
    CHECK(!host::monitorSelectionMatches(2, 1, "DP-1", "DP-1", "", ""));
    CHECK(!host::monitorSelectionMatches(-1, -1, "", "", "", ""));
    CHECK(!host::monitorSelectionMatches(2, 2, "DP-1", "DP-2", "", ""));
    CHECK(!host::monitorSelectionMatches(2, 2, "", "DP-1", "DISPLAY#A", "DISPLAY#B"));
    std::string wideChars;
    for (int i = 0; i < 22; ++i)
        wideChars += "\xE6\x98\xBE";  // 3-byte codepoint, 66 bytes total
    CHECK(host::sanitizeMonitorName(wideChars, 0).size() == 63);

    MonitorInfo primary;
    primary.index = 0;
    primary.bounds = {0, 0, 1920, 1080};
    primary.width = 1920;
    primary.height = 1080;
    primary.primary = true;
    MonitorInfo right;
    right.index = 1;
    right.name = "Right";
    right.bounds = {1920, -100, 4480, 1340};
    right.width = 2560;
    right.height = 1440;
    MonitorInfo invalid;
    invalid.index = 2;
    invalid.name = "Zero";
    invalid.bounds = {10, 10, 10, 20};
    invalid.width = 0;
    invalid.height = 10;
    const std::vector<MonitorInfo> monitors{primary, right, invalid};
    MonitorListResultMsg result =
        host::buildMonitorListResult(7, monitors, [](const MonitorInfo& m) { return m.index == 1; });
    CHECK(result.requestId == 7 && result.status == MonitorListStatus::Ok && result.monitors.size() == 2);
    CHECK(result.monitors[0].index == 0 && result.monitors[0].flags == kMonitorFlagPrimary &&
          result.monitors[0].name == "Display 1" && result.monitors[0].width == 1920 &&
          result.monitors[0].height == 1080);
    CHECK(result.monitors[1].index == 1 && result.monitors[1].flags == kMonitorFlagCurrent &&
          result.monitors[1].name == "Right" && result.monitors[1].top == -100 && result.monitors[1].bottom == 1340 &&
          result.monitors[1].width == 2560 && result.monitors[1].height == 1440);
    std::vector<uint8_t> wire(kMonitorListResultMax);
    const size_t written = writeMonitorListResult(wire, result);
    CHECK(written > 0);
    MonitorListResultMsg parsed;
    CHECK(readMonitorListResult({wire.data(), written}, parsed) && parsed.monitors.size() == 2 &&
          parsed.monitors[1].name == "Right" && parsed.monitors[1].flags == kMonitorFlagCurrent);

    // Non-increasing capture indices cannot be represented on the wire; the
    // builder skips them while keeping the earlier entry.
    const std::vector<MonitorInfo> unordered{right, primary};
    const auto filtered = host::buildMonitorListResult(9, unordered, {});
    CHECK(filtered.monitors.size() == 1 && filtered.monitors[0].index == 1);
    CHECK(filtered.status == MonitorListStatus::Ok && filtered.monitors[0].flags == 0);

    const auto empty = host::buildMonitorListResult(10, {}, {});
    CHECK(empty.status == MonitorListStatus::Failed && empty.monitors.empty());
    CHECK(writeMonitorListResult(wire, empty) > 0);

    std::vector<MonitorInfo> many;
    for (int i = 0; i < 20; ++i) {
        MonitorInfo m;
        m.index = i;
        m.name = "M" + std::to_string(i);
        m.bounds = {i * 100, 0, i * 100 + 100, 100};
        m.width = 100;
        m.height = 100;
        many.push_back(m);
    }
    const auto capped = host::buildMonitorListResult(11, many, {});
    CHECK(capped.monitors.size() == kMonitorMaxCount && capped.monitors.back().index == kMonitorMaxCount - 1);
}

int main() {
    testResourceLimits();
    testMediaNegotiation();
    uint64_t touched = 1;
    CHECK(!transferExpired(false, touched, 459'000'000, true));
    CHECK(touched == 459'000'000);
    CHECK(!transferExpired(false, touched, 459'000'001, false));
    CHECK(transferExpired(false, touched, 520'000'001, false));
    struct TestSession {
        uint64_t id;
    };
    std::vector<std::unique_ptr<TestSession>> staging;
    staging.push_back(std::make_unique<TestSession>(TestSession{1}));
    staging.push_back(std::make_unique<TestSession>(TestSession{2}));
    int after = 0;
    visitSessionsSafely(
        staging,
        [&](auto& s) {
            if (s.id == 1)
                staging.erase(staging.begin());
        },
        [&](auto& s) {
            CHECK(s.id == 2);
            ++after;
        });
    CHECK(after == 1);
    ResourcePolicy isolated;
    isolated.flags &= ~(1u << ResourcePolicy::H264);
    MediaInfoMsg hostInfo{kCodecCapH264 | kCodecCapHevc, kChromaCapYuv420, 60, 0};
    CHECK(!isolated.clientCompatible(hostInfo, 0, kCodecCapH264));
    CHECK(isolated.clientCompatible(hostInfo, 0, kCodecCapHevc));
    // A policy that forbids 4:2:0 can only deliver 4:4:4, so the client must
    // decode 4:4:4 for a codec the host can still send.
    ResourcePolicy only444;
    only444.flags &= ~(1u << ResourcePolicy::Chroma420);
    const MediaInfoMsg colorful{kCodecCapH264 | kCodecCapHevc, kChromaCapYuv420 | kChromaCapYuv444, 60, 0};
    CHECK(!only444.clientCompatible(colorful, 0, kCodecCapH264 | kCodecCapHevc | (1u << 2)));
    CHECK(only444.clientCompatible(colorful, 0, kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444));
    CHECK(only444.clientCompatible(colorful, 0, kCodecCapH264 | kCodecCapHevc | kCodecCapHevcChroma444));
    CHECK(!only444.clientCompatible(colorful, 0, kCodecCapH264 | kCodecCapHevc));
    // H.264 4:4:4 does not help if policy removed H.264 from the host; only
    // the remaining HEVC stream can be delivered and the client lacks HEVC 4:4:4.
    ResourcePolicy only444Hevc = only444;
    only444Hevc.flags &= ~(1u << ResourcePolicy::H264);
    CHECK(!only444Hevc.clientCompatible(colorful, 0, kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444));
    CHECK(only444Hevc.clientCompatible(colorful, 0, kCodecCapH264 | kCodecCapHevc | kCodecCapHevcChroma444));
    // Allowing 4:2:0 lets the host fall back for a client with no 4:4:4 claim.
    ResourcePolicy bothChroma;
    CHECK(bothChroma.clientCompatible(colorful, 0, kCodecCapH264 | kCodecCapHevc));
    // Unknown client caps (0) remain unrestricted.
    CHECK(only444.clientCompatible(colorful, 0, 0));
    // Disjoint codecs are still rejected.
    CHECK(!only444.clientCompatible(colorful, 0, kCodecCapH264Chroma444));
    // The host pipeline's codec/chroma choice and policy session admission
    // agree on whether a client can be served under 4:4:4-only policy.
    const auto policyFor = [](const ResourcePolicy& flags) {
        host::MediaNegotiationPolicy result;
        result.allowH264 = flags.has(ResourcePolicy::H264);
        result.allowHevc = flags.has(ResourcePolicy::Hevc);
        result.allowChroma420 = flags.has(ResourcePolicy::Chroma420);
        result.allowChroma444 = flags.has(ResourcePolicy::Chroma444);
        return result;
    };
    const media::EncoderCaps negotiatedCaps{kCodecCapH264 | kCodecCapHevc, true, true};
    const auto resolveFor = [&](const ResourcePolicy& flags, uint8_t caps) {
        return host::resolveMediaRequirement(false, Codec::Hevc, false, media::ChromaMode::Yuv420, negotiatedCaps, caps,
                                             kMediaCodecAuto, kMediaChromaAuto, policyFor(flags));
    };
    const uint8_t androidCaps = kCodecCapH264 | kCodecCapHevc | kCodecCapH264Chroma444;
    CHECK(only444.clientCompatible(colorful, 0, androidCaps));
    const auto android444 = resolveFor(only444, androidCaps);
    CHECK(android444 && android444->codec == Codec::H264 && android444->chroma == media::ChromaMode::Yuv444);
    const uint8_t plainCodecCaps = kCodecCapH264 | kCodecCapHevc;
    CHECK(!only444.clientCompatible(colorful, 0, plainCodecCaps));
    CHECK(!resolveFor(only444, plainCodecCaps).has_value());
    CHECK(!only444Hevc.clientCompatible(colorful, 0, androidCaps));
    CHECK(!resolveFor(only444Hevc, androidCaps).has_value());
    const uint8_t hevc444Caps = kCodecCapH264 | kCodecCapHevc | kCodecCapHevcChroma444;
    CHECK(only444Hevc.clientCompatible(colorful, 0, hevc444Caps));
    const auto hevc444 = resolveFor(only444Hevc, hevc444Caps);
    CHECK(hevc444 && hevc444->codec == Codec::Hevc && hevc444->chroma == media::ChromaMode::Yuv444);
    CHECK(bothChroma.clientCompatible(colorful, 0, plainCodecCaps));
    CHECK(resolveFor(bothChroma, plainCodecCaps).has_value());
    CHECK(only444.clientCompatible(colorful, 0, 0));
    CHECK(resolveFor(only444, 0).has_value());
    ClientState recovery;
    recovery.policyGeneration = 4;
    recovery.mediaFailedGeneration = 4;
    recovery.captureLost(100);
    CHECK(!recovery.mediaResultAt(true, true, 10'000'099).has_value());
    CHECK(recovery.mediaResultAt(true, false, 10'000'100) == false);
    recovery.encodedKey(3);
    CHECK(recovery.mediaFailedGeneration == 4);
    recovery.encodedKey(4);
    CHECK(recovery.mediaResultAt(true, false, 10'000'101) == true);
    CHECK(recovery.mediaFailedGeneration == 0);
    CHECK(!downloadStale(true, 0, 30ull * 60 * 1'000'000));
    CHECK(downloadStale(true, 0, 30ull * 60 * 1'000'000 + 1));
    CHECK(!downloadStale(false, 0, 459'000'000, true));
    CHECK(downloadStale(false, 0, 459'000'000, false));
    VideoBudget sharedBudget;
    sharedBudget.rate = 8000;
    CHECK(sharedBudget.reserve(1000, 1000));
    CHECK(!sharedBudget.reserve(1000, 1001));
    CHECK(!sharedBudget.reserve(1000, 1000999));
    CHECK(sharedBudget.reserve(1000, 1001000));
    sharedBudget.rate = 0;
    CHECK(!sharedBudget.reserve(1, 2000000));
    EndedGrants ledger, restarted;
    const auto path = (makeTempDir() / "ended").string();
    relay::Jti a{}, b{};
    b[0] = 42;
    CHECK(ledger.load(path, 100));
    CHECK(ledger.end(a, 100) && ledger.end(a, 110));
    CHECK(ledger.blocked(a, 130) && !ledger.blocked(b, 130));
    CHECK(restarted.load(path, 131) && restarted.blocked(a, 131) && !restarted.blocked(b, 131));
    CHECK(!restarted.blocked(a, 160));
    restarted.path = path + "/invalid";
    CHECK(!restarted.end(b, 161) && restarted.blocked(b, 161));
    testVideoRetransmitHistory();
    testVideoSendQueue();
    testKeyFrameRequest();
    testInputSessions();
    testClipboard();
    testCursorPosition();
    testPasswordsReconnectCredentials();
    testServiceSettings();
    testFilePathRules();
    testDirPageBudget();
    testFileBrowserListing();
    testFileBrowserOps();
    testFileBrowserImpersonationRequired();
    testFileBrowserSymlinkOps();
    testDownloadStale();
    testFileBrowserDownload();
    testFileBrowserResume();
    testFileBrowserHeldBack();
    testFileReceiverTargetDir();
    testFileReceiverOwners();
    testFileAdmissionPreflight();
    testFileUploadContractStrict();
    testFileBrowserInspect();
    testUploadHashAndPersistence();
    testFileUploadHashRules();
    testClipboardWorkerFiles();
#ifdef _WIN32
    testWindowsFileClipboard();
#endif
    testMonitorList();
    return failures ? 1 : 0;
}
