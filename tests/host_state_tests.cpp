#include <cstdio>
#include <filesystem>
#include <fstream>
#include <initializer_list>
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
#include "session_iteration.h"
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
    CHECK(input_backend::pointerPixel(center.x, 1920) == 960);
    CHECK(input_backend::pointerPixel(center.y, 1080) == 540);
    CHECK(input_backend::pointerPixel(edge.x, 1920) == 1919);
    CHECK(input_backend::pointerPixel(edge.y, 1080) == 1079);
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
    std::vector<uint8_t> msg(1 + kFileMetaHeaderSize + meta.name.size() + meta.dir.size() + 8);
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
    std::vector<uint8_t> otherMsg(1 + kFileMetaHeaderSize + meta.name.size() + meta.dir.size() + 8);
    n = buildFileMeta(otherMsg, meta);
    CHECK(n > 0);
    r = handleFileMeta(files, UploadOwner{42, false}, {otherMsg.data(), n});
    CHECK(r.status == FileStatus::Accepted);
    CHECK(std::filesystem::exists(other / "note.txt"));
    CHECK(std::filesystem::exists(dir / "note.txt"));

    // A directory that does not exist is refused.
    meta.dir = utf8Path(dir / "missing");
    std::vector<uint8_t> badMsg(1 + kFileMetaHeaderSize + meta.name.size() + meta.dir.size() + 8);
    n = buildFileMeta(badMsg, meta);
    CHECK(n > 0);
    r = handleFileMeta(files, UploadOwner{42, false}, {badMsg.data(), n});
    CHECK(r.status == FileStatus::Rejected);

    // UTF-8 names keep their high bytes; only real control characters are stripped.
    const std::string unicodeName = "\xE4\xB8\xAD\xE6\x96\x87.bin";
    meta.fileId = 2;
    meta.name = unicodeName;
    meta.dir = utf8Path(dir);
    std::vector<uint8_t> unicodeMsg(1 + kFileMetaHeaderSize + meta.name.size() + meta.dir.size() + 8);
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
    std::vector<uint8_t> msg(1 + kFileMetaHeaderSize + meta.name.size() + meta.dir.size() + 8);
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

int main() {
    testResourceLimits();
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
    testInputSessions();
    testClipboard();
    testCursorPosition();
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
    return failures ? 1 : 0;
}
