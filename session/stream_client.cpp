#include "stream_client.h"

#include <algorithm>
#include <charconv>
#include <chrono>
#include <cstdio>
#include <cstring>
#include <filesystem>

#include "remoteflash/clipboard_transfer.h"
#include "remoteflash/log.h"
#include "remoteflash/crypto.h"
#include "remoteflash/clock.h"
#include "remoteflash/protocol.h"
#include "remoteflash/relay_protocol.h"
#include "remoteflash/session_grant.h"
#include "remoteflash/utf8_path.h"

namespace remoteflash {

namespace {

uint16_t normCoord(float v) {
    return static_cast<uint16_t>(std::clamp(v, 0.0f, 1.0f) * 65535.0f);
}

bool deploymentLabel(std::string_view value) {
    return !value.empty() && value.size() <= 253 && std::ranges::all_of(value, [](char c) {
        return (c >= 'a' && c <= 'z') || (c >= 'A' && c <= 'Z') || (c >= '0' && c <= '9') || c == '-' || c == '.';
    });
}

std::string canonicalForward(std::string_view spec) {
    const auto colon = spec.find(':');
    auto host = spec.substr(0, colon);
    if (host.ends_with('.'))
        host.remove_suffix(1);
    uint16_t port = relay::kDefaultForwarderPort;
    if (!deploymentLabel(host))
        return {};
    if (colon != std::string_view::npos) {
        const auto portText = spec.substr(colon + 1);
        const auto [end, error] = std::from_chars(portText.data(), portText.data() + portText.size(), port);
        if (error != std::errc{} || end != portText.data() + portText.size() || port == 0)
            return {};
    }
    std::string result(host);
    for (char& c : result)
        if (c >= 'A' && c <= 'Z')
            c += 'a' - 'A';
    return result + ":" + std::to_string(port);
}

}  // namespace

bool StreamClient::prepareManagedController(std::span<uint8_t> publicKey) {
    if (publicKey.size() != kIdentityPublicKeySize)
        return false;
    stop();
    managedController_.valid = generateIdentityKeyPair(managedController_.pk, managedController_.sk);
    if (managedController_.valid)
        std::copy_n(managedController_.pk, publicKey.size(), publicKey.begin());
    return managedController_.valid;
}

bool StreamClient::start(const std::string& host, uint16_t port, std::string password, const std::string& relay,
                         const std::string& id, bool forceRelay, bool relayTcpOnly, TcpProxy proxy,
                         RelayProxyResolver relayProxyResolver, Deployment deployment, std::string deploymentId) {
    stop();
    idMode_ = !id.empty();
    forceRelay_ = forceRelay;
    relayTcpOnly_ = idMode_ && relayTcpOnly;
    relayProxy_ = relayTcpOnly_ ? std::move(proxy) : TcpProxy{};
    relayProxyResolver_ = relayTcpOnly_ ? relayProxyResolver : nullptr;
    deviceId_ = id;
    if ((deployment != Deployment::Enterprise && password.empty()) || (!idMode_ && port == 0) || !cryptoInit()) {
        remoteflash::log::error("client: missing password/port or crypto initialization failed\n");
        return false;
    }
    relayEnabled_ = !relay.empty();
    if (forceRelay_ && !relayEnabled_) {
        remoteflash::log::error("client: forced relay mode requires a discovery server\n");
        return false;
    }
    if (idMode_ && !relayEnabled_) {
        remoteflash::log::error("client: connecting by device id requires a discovery server\n");
        return false;
    }
    if (idMode_ && (deviceId_.size() != 9 ||
                    !std::all_of(deviceId_.begin(), deviceId_.end(), [](char c) { return c >= '0' && c <= '9'; }))) {
        remoteflash::log::error("client: device ids are exactly 9 digits\n");
        return false;
    }
    if (forceRelay_ && !idMode_) {
        remoteflash::log::warn("client: forced relay needs a device id; connecting direct instead\n");
        forceRelay_ = false;
    }
    hostName_ = host;
    hostPort_ = port;
    deployment_ = deployment;
    relaySpec_ = deployment_ == Deployment::Forward ? canonicalForward(relay) : relay;
    if ((deployment_ == Deployment::DirectIp && (idMode_ || relayEnabled_ || !relayKey_.empty())) ||
        (deployment_ == Deployment::Forward &&
         (!idMode_ || relaySpec_.empty() || relayKey_.empty() || !sessionGrantSnapshot().empty())) ||
        (deployment_ == Deployment::Enterprise && (!idMode_ || !deploymentLabel(deploymentId) || !relayKey_.empty())))
        return false;
    if (deployment_ == Deployment::Enterprise) {
        SessionGrant grant;
        const auto bytes = sessionGrantSnapshot();
        if (!managedController_.valid || !parseSessionGrant(bytes, grant) ||
            !std::equal(grant.device.begin(), grant.device.end(), deviceId_.begin()) ||
            !std::equal(grant.controller.begin(), grant.controller.end(), managedController_.pk) ||
            grant.deployment != grantHash({reinterpret_cast<const uint8_t*>(deploymentId.data()), deploymentId.size()}))
            return false;
    }
    password_ = std::move(password);
    if (deployment_ == Deployment::Forward)
        pinKey_ = "forward:" + relaySpec_ + "#" + deviceId_;
    else if (deployment_ == Deployment::Enterprise)
        pinKey_ = "enterprise:" + deploymentId + "#" + deviceId_;
    else
        pinKey_ = idMode_ ? deviceId_ : "ip:" + hostName_ + ":" + std::to_string(hostPort_);
    {
        const std::string nonceKey = pinKey_ + "|" + password_;
        if (sessionNonce_ == 0 || nonceKey != sessionNonceKey_) {
            sessionNonce_ = (static_cast<uint64_t>(cryptoRandomUniform(0x7FFFFFFFu)) << 32) |
                            cryptoRandomUniform(0xFFFFFFFFu);
            if (sessionNonce_ == 0)
                sessionNonce_ = 1;
            sessionNonceKey_ = nonceKey;
        }
    }
    {
        std::lock_guard lk(credentialMutex_);
        const uint64_t now = nowUs();
        const bool reusable = !reconnectCredential_.empty() && reconnectPinKey_ == pinKey_ &&
                              reconnectBasePassword_ == password_ && now < reconnectExpiresUs_;
        if (!reusable) {
            reconnectCredential_.clear();
            reconnectBasePassword_.clear();
            reconnectPinKey_.clear();
            reconnectExpiresUs_ = 0;
        }
        sessionCredential_ = reusable ? reconnectCredential_ : password_;
    }
    clearHostKeyPrompt();
    hostKeyDecision_ = 0;
    stats.failReason = kSessionFailNone;
    stats.connectStage = kConnectResolving;
    stats.activated = false;
    stats.overTcp = false;
    {
        std::lock_guard lk(runtimeMutex_);
        runtimeInfo_ = {};
        lastPublishedPathId_ = 0;
        lastPublishedPeer_ = {};
    }
    effectiveAllow_ = 0;
    fileFailReason = kFileFailNone;
    fileBytesDone = 0;
    fileBytesTotal = 0;
    {
        std::lock_guard lk(clipMutex_);
        lastLocalClipFilesData_.clear();
        lastLocalFileSequence_ = 0;
    }
    {
        std::lock_guard lk(clipFilesMutex_);
        activeClipFileBridge_.reset();
        lastIncomingFilesClock_ = 0;
        lastIncomingFiles_.clear();
    }
    clipInGate_->store(true, std::memory_order_relaxed);
    if (deployment_ == Deployment::Enterprise && sessionGrantSnapshot().empty())
        return false;
    run_ = true;
    net_ = std::thread(&StreamClient::netLoop, this);
    return true;
}

void StreamClient::setStateDir(std::string dir) {
    stateDir_ = std::move(dir);
}

void StreamClient::setHostKeyPrompt(HostKeyPrompt prompt) {
    std::lock_guard lk(hostKeyMutex_);
    hostKeyPrompt_ = std::move(prompt);
}

void StreamClient::clearHostKeyPrompt() {
    std::lock_guard lk(hostKeyMutex_);
    hostKeyPrompt_.reset();
}

std::optional<StreamClient::HostKeyPrompt> StreamClient::hostKeyPrompt() const {
    std::lock_guard lk(hostKeyMutex_);
    return hostKeyPrompt_;
}

void StreamClient::respondHostKey(bool accept) {
    hostKeyDecision_.store(accept ? 1 : -1);
}

void StreamClient::stop() {
    // The net thread may exit on its own (socket failure, fatal session error)
    // leaving run_ false; the join must not depend on the flag.
    run_ = false;
    queueCv_.notify_all();
    if (net_.joinable())
        net_.join();
    {
        std::lock_guard lk(runtimeMutex_);
        clearHostStatus(runtimeInfo_.hostStatus, runtimeInfo_.hostStatusReceivedUs);
    }
    sock_.close();
    setDisplayAllowed(false);
    setMonitorAllowed(false);
    queue_.clear();
    {
        std::lock_guard lk(inputMutex_);
        opIn_.clear();
    }
    {
        std::lock_guard lk(moveMutex_);
        moveDirty_ = false;
    }
    {
        std::lock_guard lk(clipMutex_);
        clipIn_.clear();
        clipOut_.clear();
        lastLocalClipFilesData_.clear();
    }
    dropIncomingClipboardFiles();
    clipFilesSupported_.store(false);
    {
        std::lock_guard lk(fileBrowserMutex_);
        // Clipboard file bridges are per session; drop cached local file
        // lists too so a later paste cannot read stale files.
    }
    {
        std::lock_guard lk(resultMutex_);
        pasteIn_.clear();
        clipResults_.clear();
    }
    {
        std::lock_guard lk(fileMutex_);
        fileActiveName_.clear();
        fileQueue_.clear();
    }
    {
        // The file browser queues and the transfer table are per session:
        // a new session starts with an empty table.
        std::lock_guard lk(fileBrowserMutex_);
        dirRequests_.clear();
        dirResults_.clear();
        fileOpRequests_.clear();
        fileOpResults_.clear();
        transferCommands_.clear();
        transferRows_.clear();
    }
    fileFailReason = kFileFailNone;
    fileBytesDone = 0;
    fileBytesTotal = 0;
    fileQueueCount = 0;
    hostCaps_ = 0;
    stats.cursorReceived = false;
    stats.cursorVisible = false;
    stats.activated = false;
    stats.connectStage = kConnectIdle;
    clearHostKeyPrompt();
    hostKeyDecision_ = 0;
}

std::string StreamClient::currentSessionCredential() const {
    std::lock_guard lk(credentialMutex_);
    return sessionCredential_;
}

void StreamClient::noteReconnectCredential(std::string token, uint32_t ttlSec) {
    if (ttlSec == 0 || ttlSec > kReconnectCredentialMaxTtlSec || !validReconnectCredential(token))
        return;
    std::lock_guard lk(credentialMutex_);
    reconnectCredential_ = token;
    reconnectBasePassword_ = password_;
    reconnectPinKey_ = pinKey_;
    reconnectExpiresUs_ = nowUs() + static_cast<uint64_t>(ttlSec) * 1'000'000;
    sessionCredential_ = std::move(token);
}

bool StreamClient::popCompressedFrame(CompleteFrame& out, int timeoutMs) {
    std::unique_lock lk(queueMutex_);
    queueCv_.wait_for(lk, std::chrono::milliseconds(timeoutMs), [&] { return !queue_.empty() || !run_; });
    if (!run_ || queue_.empty())
        return false;
    out = std::move(queue_.front());
    queue_.pop_front();
    return true;
}

// ----------------------------------------------------------------------
// Input: every discrete action is an ordered InputOp; the sequence number
// is assigned by the net thread when the reliable layer accepts the op.
// ----------------------------------------------------------------------

void StreamClient::postKey(uint16_t page, uint16_t usage, bool down) {
    OpDesc d;
    d.kind = InputOpKind::Key;
    d.page = page;
    d.usage = usage;
    d.down = down ? 1 : 0;
    std::lock_guard lk(inputMutex_);
    opIn_.push_back(std::move(d));
    while (opIn_.size() > 256)  // typing faster than the wire: oldest is worthless
        opIn_.pop_front();
}

void StreamClient::postCommitText(std::string utf8) {
    if (utf8.empty() || utf8.size() > kCommitTextMaxBytes)
        return;
    OpDesc d;
    d.kind = InputOpKind::CommitText;
    d.text = std::move(utf8);
    std::lock_guard lk(inputMutex_);
    opIn_.push_back(std::move(d));
    while (opIn_.size() > 256)
        opIn_.pop_front();
}

void StreamClient::postEdit(uint8_t action) {
    if (action < static_cast<uint8_t>(EditAction::Backspace) || action > static_cast<uint8_t>(EditAction::Tab))
        return;
    OpDesc d;
    d.kind = InputOpKind::Edit;
    d.action = action;
    std::lock_guard lk(inputMutex_);
    opIn_.push_back(std::move(d));
}

void StreamClient::postMouseButton(int button, bool down, float x, float y) {
    if (button < 0 || button > kInputMouseButtonMax)
        return;
    OpDesc d;
    d.kind = InputOpKind::Button;
    d.button = static_cast<uint8_t>(button);
    d.down = down ? 1 : 0;
    d.x = normCoord(x);
    d.y = normCoord(y);
    std::lock_guard lk(inputMutex_);
    opIn_.push_back(std::move(d));
    while (opIn_.size() > 256)
        opIn_.pop_front();
}

void StreamClient::postWheel(int dxUnits, int dyUnits, float x, float y) {
    OpDesc d;
    d.kind = InputOpKind::Wheel;
    d.dx = static_cast<int16_t>(std::clamp(dxUnits, -1200, 1200));
    d.dy = static_cast<int16_t>(std::clamp(dyUnits, -1200, 1200));
    d.x = normCoord(x);
    d.y = normCoord(y);
    std::lock_guard lk(inputMutex_);
    opIn_.push_back(std::move(d));
    while (opIn_.size() > 256)
        opIn_.pop_front();
}

void StreamClient::postMouseMove(float x, float y) {
    // Realtime slot: latest wins, never ordered, never reliable.
    std::lock_guard lk(moveMutex_);
    moveX_ = normCoord(x);
    moveY_ = normCoord(y);
    moveDirty_ = true;
}

void StreamClient::postReleaseAll() {
    OpDesc d;
    d.kind = InputOpKind::ReleaseAll;
    std::lock_guard lk(inputMutex_);
    opIn_.push_back(std::move(d));
}

void StreamClient::postPaste() {
    postPasteClock(clipPublishClock_.load());
}

bool StreamClient::canSendSecureAttention() const {
    if (!run_ || !(hostCaps_.load() & kCapSecureAttention) || !(effectiveAllow_.load() & kCapKeyPhysical))
        return false;
    std::lock_guard lk(displayMutex_);
    return !displayWatch_;
}

bool StreamClient::postSecureAttention() {
    if (!canSendSecureAttention())
        return false;
    OpDesc d;
    d.kind = InputOpKind::SecureAttention;
    std::lock_guard lk(inputMutex_);
    opIn_.push_back(std::move(d));
    return true;
}

void StreamClient::postPasteClock(uint64_t clock) {
    if (clock == 0)
        return;  // nothing published by this client yet
    OpDesc d;
    d.kind = InputOpKind::Paste;
    d.clock = clock;
    std::lock_guard lk(inputMutex_);
    opIn_.push_back(std::move(d));
}

// ----------------------------------------------------------------------
// Clipboard sync over the reliable layer.
// ----------------------------------------------------------------------

bool StreamClient::postClipboardText(std::string text) {
    if (text.empty() || text.size() > kClipTextMaxBytes)
        return false;
    std::lock_guard cfgLock(cfgMutex_);
    if (!cfgClipboard_)
        return false;
    std::lock_guard lk(clipMutex_);
    if (!(effectiveAllow_.load() & kCapClipToHost))
        return false;
    const auto mode = static_cast<uint8_t>(ClipMode::Text);
    lastLocalClipFilesData_.clear();
    lastLocalFileSequence_ = 0;
    if (clipOut_.empty() || clipOut_.back().mode != mode || clipOut_.back().data != text)
        clipOut_.push_back({0, mode, std::move(text)});
    while (clipOut_.size() > 4)
        clipOut_.pop_front();
    return true;
}

int StreamClient::postClipboardPng(std::string png) {
    if (!clipPngSupported_.load())
        return 0;
    if (png.size() > kClipPngMaxBytes || !isClipboardPng(png))
        return -1;
    std::lock_guard cfgLock(cfgMutex_);
    if (!cfgClipboard_)
        return 0;
    std::lock_guard lk(clipMutex_);
    if (!(effectiveAllow_.load() & kCapClipToHost))
        return 0;
    const auto mode = static_cast<uint8_t>(ClipMode::Png);
    lastLocalClipFilesData_.clear();
    lastLocalFileSequence_ = 0;
    std::erase_if(clipOut_, [mode](const auto& item) { return item.mode == mode; });
    clipOut_.push_back({0, mode, std::move(png)});
    while (clipOut_.size() > 4)
        clipOut_.pop_front();
    return 1;
}

bool StreamClient::postClipboardHtml(std::string payload) {
    std::string plain;
    std::string html;
    if (payload.empty() || payload.size() > kClipTextMaxBytes ||
        !parseClipHtmlPayload({reinterpret_cast<const uint8_t*>(payload.data()), payload.size()}, plain, html))
        return false;
    std::lock_guard cfgLock(cfgMutex_);
    if (!cfgClipboard_)
        return false;
    if (!(effectiveAllow_.load() & kCapClipToHost) || !clipHtmlSupported_.load())
        return false;
    std::lock_guard lk(clipMutex_);
    lastLocalClipFilesData_.clear();
    lastLocalFileSequence_ = 0;
    const auto mode = static_cast<uint8_t>(ClipMode::Html);
    std::erase_if(clipOut_, [mode](const auto& item) { return item.mode == mode; });
    clipOut_.push_back({0, mode, std::move(payload)});
    while (clipOut_.size() > 4)
        clipOut_.pop_front();
    return true;
}

int StreamClient::postClipboardFiles(std::vector<ClipFileDesc> files, std::vector<std::string> localPaths,
                                    uint64_t clipboardSequence) {
    if (files.empty() || files.size() != localPaths.size())
        return -1;
    std::vector<uint8_t> encoded(kClipTextMaxBytes);
    const size_t n = buildClipFileList(encoded, files);
    if (!n)
        return -1;
    std::string data(reinterpret_cast<const char*>(encoded.data()), n);
    std::lock_guard cfgLock(cfgMutex_);
    if (!cfgClipboard_)
        return 0;
    if (!(effectiveAllow_.load() & kCapClipToHost) || !clipFilesSupported_.load())
        return 0;
    std::lock_guard lk(clipMutex_);
    if ((clipboardSequence != 0 && lastLocalFileSequence_ == clipboardSequence) ||
        (lastLocalClipFilesData_ == data && (clipboardSequence == 0 || lastLocalFileSequence_ == 0)))
        return 1;  // the same local selection is already published
    // Verify every file still matches its advertised size before publishing;
    // a vanished or changed source degrades to no queue rather than a stale
    // descriptor the host could paste with wrong metadata.
    for (size_t i = 0; i < files.size(); ++i) {
        if (files[i].isDirectory())
            continue;
        std::error_code ec;
        if (!std::filesystem::is_regular_file(pathFromUtf8(localPaths[i]), ec) || ec ||
            std::filesystem::file_size(pathFromUtf8(localPaths[i]), ec) != files[i].size)
            return 0;
    }
    std::erase_if(clipOut_, [](const IncomingClip& item) {
        return item.mode == static_cast<uint8_t>(ClipMode::Files);
    });
    IncomingClip item;
    item.mode = static_cast<uint8_t>(ClipMode::Files);
    item.data = std::move(data);
    item.files = std::move(files);
    item.localPaths = std::move(localPaths);
    lastLocalClipFilesData_ = item.data;
    lastLocalFileSequence_ = clipboardSequence;
    clipOut_.push_back(std::move(item));
    while (clipOut_.size() > 4)
        clipOut_.pop_front();
    return 1;
}

std::shared_ptr<ClipFileBridge> StreamClient::prepareIncomingClipboardFiles(uint64_t clock,
                                                                           std::span<const uint8_t> data) {
    if (clock == 0 || !clipInGate_->load(std::memory_order_relaxed) ||
        !(effectiveAllow_.load() & kCapClipFromHost) || !clipFilesSupported_.load())
        return nullptr;
    std::vector<ClipFileDesc> files;
    if (!parseClipFileList(data, files) || files.empty())
        return nullptr;
    std::lock_guard lk(clipFilesMutex_);
    if (clock != lastIncomingFilesClock_ || files != lastIncomingFiles_)
        return nullptr;
    if (activeClipFileBridge_)
        activeClipFileBridge_->cancelAll();
    {
        // Best-effort cleanup of staged downloads from the previous remote
        // file clipboard; open paste streams keep their handles on Windows.
        std::error_code ec;
        const auto dir = std::filesystem::temp_directory_path(ec) / "remoteflash-clipboard-client";
        if (!ec)
            std::filesystem::remove_all(dir, ec);
    }
    auto bridge = std::make_shared<ClipFileBridge>(clock, clipInGate_, files);
    activeClipFileBridge_ = bridge;
    return bridge;
}

void StreamClient::dropIncomingClipboardFiles() {
    std::shared_ptr<ClipFileBridge> bridge;
    {
        std::lock_guard lk(clipFilesMutex_);
        bridge = std::exchange(activeClipFileBridge_, nullptr);
    }
    if (bridge)
        bridge->cancelAll();
    {
        std::error_code ec;
        const auto dir = std::filesystem::temp_directory_path(ec) / "remoteflash-clipboard-client";
        if (!ec)
            std::filesystem::remove_all(dir, ec);
    }
}

std::optional<IncomingClip> StreamClient::fetchClipboardUpdate() {
    std::lock_guard cfgLock(cfgMutex_);
    if (!cfgClipboard_)
        return std::nullopt;
    std::lock_guard lk(clipMutex_);
    if (clipIn_.empty())
        return std::nullopt;
    auto out = std::move(clipIn_.front());
    clipIn_.pop_front();
    return out;
}

void StreamClient::reportClipboardResult(uint64_t clock, ClipStatus status) {
    uint8_t m[32];
    const size_t n = buildClipResult(m, clock, status);
    if (!n)
        return;
    std::lock_guard cfgLock(cfgMutex_);
    if (!cfgClipboard_)
        return;
    std::lock_guard lk(resultMutex_);
    clipResultOut_.emplace_back(m, m + n);
    while (clipResultOut_.size() > 8)
        clipResultOut_.pop_front();
}

std::optional<IncomingPaste> StreamClient::fetchPasteResult() {
    std::lock_guard lk(resultMutex_);
    if (pasteIn_.empty())
        return std::nullopt;
    auto out = pasteIn_.front();
    pasteIn_.pop_front();
    return out;
}

std::optional<ClipResultMsg> StreamClient::fetchClipResult() {
    std::lock_guard lk(resultMutex_);
    if (clipResults_.empty())
        return std::nullopt;
    auto out = clipResults_.front();
    clipResults_.pop_front();
    return out;
}

// ----------------------------------------------------------------------
// Session configuration (media caps; clipboard lives in the auth layer).
// ----------------------------------------------------------------------

void StreamClient::setSessionConfig(uint32_t bitrateCapMbps, int fpsCap, uint8_t codec, uint8_t chroma) {
    std::lock_guard lk(cfgMutex_);
    cfgBitrateMbps_ = bitrateCapMbps;
    cfgFps_ = fpsCap;
    cfgCodec_ = codec;
    cfgChroma_ = chroma;
    ++cfgGeneration_;
}

std::optional<MediaInfoMsg> StreamClient::mediaInfo() const {
    std::lock_guard lk(mediaMutex_);
    return mediaInfo_;
}

StreamClient::RuntimeInfo StreamClient::runtimeInfo() const {
    std::lock_guard lk(runtimeMutex_);
    auto info = runtimeInfo_;
    info.hostStatus = freshHostStatus(info.hostStatus, info.hostStatusReceivedUs, nowUs());
    return info;
}

void StreamClient::setDecoderInfo(std::string decoder, std::string codec) {
    std::lock_guard lk(runtimeMutex_);
    runtimeInfo_.localDecoder = std::move(decoder);
    runtimeInfo_.localCodec = std::move(codec);
}

void StreamClient::setClipboardSyncEnabled(bool enabled) {
    std::lock_guard lk(cfgMutex_);
    if (cfgClipboard_ == enabled)
        return;
    cfgClipboard_ = enabled;
    ++cfgClipGeneration_;
    if (!enabled) {
        std::lock_guard clipLock(clipMutex_);
        clipIn_.clear();
        clipOut_.clear();
        lastLocalClipFilesData_.clear();
        lastLocalFileSequence_ = 0;
        std::lock_guard resultLock(resultMutex_);
        clipResultOut_.clear();
        dropIncomingClipboardFiles();
    }
}

void StreamClient::setCodecCaps(uint8_t caps) {
    codecCaps_.store(caps);
}

void StreamClient::sendFile(std::string path) {
    // The legacy entry point is an upload into the host's default receive
    // directory: the transfer table takes it from here.
    startUpload(std::move(path), {});
}

std::string StreamClient::currentFileName() {
    std::lock_guard lk(fileMutex_);
    return fileActiveName_;
}

// ----------------------------------------------------------------------
// Remote file browser: listings, transfers and host-side file operations
// ----------------------------------------------------------------------

void StreamClient::trimTransferRows() {
    // The table keeps finished rows until the UI clears them. A session that
    // never does must not grow it without bound: the oldest finished rows go
    // first and running transfers are never touched.
    constexpr size_t kMaxRows = 256;
    if (transferRows_.size() < kMaxRows)
        return;
    size_t excess = transferRows_.size() - kMaxRows + 1;
    std::erase_if(transferRows_, [&excess](const TransferRow& r) {
        if (excess == 0)
            return false;
        const bool finished = r.state == kTransferDone || r.state == kTransferFailed || r.state == kTransferCancelled;
        if (!finished)
            return false;
        --excess;
        return true;
    });
}

uint32_t StreamClient::allocTransferId() {
    uint32_t id = nextTransferId_.fetch_add(1, std::memory_order_relaxed);
    if (id == 0 || id >= 0x80000000u)  // 0 is "no transfer"; high bit is host clipboard pull ids
        id = nextTransferId_.fetch_add(1, std::memory_order_relaxed);
    return id;
}

uint32_t StreamClient::requestDirList(std::string path) {
    std::lock_guard lk(fileBrowserMutex_);
    uint32_t id = nextRequestId_++;
    if (id == 0)
        id = nextRequestId_++;
    dirRequests_.push_back({id, std::move(path)});
    // Only the newest request matters: the network thread drops the one
    // before it, so a burst of requests cannot pile up here.
    while (dirRequests_.size() > 8)
        dirRequests_.pop_front();
    return id;
}

std::optional<StreamClient::DirListing> StreamClient::fetchDirListing() {
    std::lock_guard lk(fileBrowserMutex_);
    if (dirResults_.empty())
        return std::nullopt;
    DirListing out = std::move(dirResults_.front());
    dirResults_.pop_front();
    return out;
}

uint32_t StreamClient::startUpload(std::string localPath, std::string remoteDir) {
    std::lock_guard lk(fileBrowserMutex_);
    const uint32_t id = allocTransferId();
    TransferRow row;
    row.id = id;
    row.state = kTransferQueued;
    row.localPath = std::move(localPath);
    row.remotePath = std::move(remoteDir);
    row.name = pathToUtf8(pathFromUtf8(row.localPath).filename());
    if (row.name.size() > kFileMetaMaxName)
        row.name.resize(kFileMetaMaxName);
    trimTransferRows();
    transferRows_.push_back(std::move(row));
    return id;
}

uint32_t StreamClient::startDownload(std::string remotePath, std::string localPath) {
    std::lock_guard lk(fileBrowserMutex_);
    const uint32_t id = allocTransferId();
    TransferRow row;
    row.id = id;
    row.download = true;
    row.state = kTransferQueued;
    row.remotePath = std::move(remotePath);
    row.localPath = std::move(localPath);
    row.name = std::string(lastPathComponent(row.remotePath));
    if (row.name.size() > kFileMetaMaxName)
        row.name.resize(kFileMetaMaxName);
    trimTransferRows();
    transferRows_.push_back(std::move(row));
    return id;
}

void StreamClient::pauseTransfer(uint32_t id) {
    std::lock_guard lk(fileBrowserMutex_);
    transferCommands_.push_back({static_cast<uint8_t>(FileCtlAction::Pause), id});
}

void StreamClient::resumeTransfer(uint32_t id) {
    std::lock_guard lk(fileBrowserMutex_);
    transferCommands_.push_back({static_cast<uint8_t>(FileCtlAction::Resume), id});
}

void StreamClient::cancelTransfer(uint32_t id) {
    std::lock_guard lk(fileBrowserMutex_);
    transferCommands_.push_back({static_cast<uint8_t>(FileCtlAction::Cancel), id});
}

std::vector<StreamClient::TransferInfo> StreamClient::transfers() const {
    std::lock_guard lk(fileBrowserMutex_);
    std::vector<TransferInfo> out;
    out.reserve(transferRows_.size());
    for (const auto& r : transferRows_) {
        TransferInfo info;
        info.id = r.id;
        info.download = r.download;
        info.state = r.state;
        info.fail = r.fail;
        info.name = r.name;
        info.localPath = r.localPath;
        info.remotePath = r.remotePath;
        info.size = r.size;
        info.done = r.done;
        out.push_back(std::move(info));
    }
    return out;
}

void StreamClient::clearFinishedTransfers() {
    std::lock_guard lk(fileBrowserMutex_);
    std::erase_if(transferRows_, [](const TransferRow& r) {
        return r.state == kTransferDone || r.state == kTransferFailed || r.state == kTransferCancelled;
    });
}

uint32_t StreamClient::queueFileOp(uint8_t op, std::string path, std::string arg) {
    std::lock_guard lk(fileBrowserMutex_);
    uint32_t id = nextRequestId_++;
    if (id == 0)
        id = nextRequestId_++;
    fileOpRequests_.push_back({id, op, std::move(path), std::move(arg)});
    while (fileOpRequests_.size() > 32)
        fileOpRequests_.pop_front();
    return id;
}

uint32_t StreamClient::requestDelete(std::string path) {
    return queueFileOp(static_cast<uint8_t>(FileOpKind::Delete), std::move(path), {});
}

uint32_t StreamClient::requestRename(std::string path, std::string newName) {
    return queueFileOp(static_cast<uint8_t>(FileOpKind::Rename), std::move(path), std::move(newName));
}

uint32_t StreamClient::requestMkdir(std::string path) {
    return queueFileOp(static_cast<uint8_t>(FileOpKind::Mkdir), std::move(path), {});
}

void StreamClient::clearDisplayQueuesLocked() {
    displayRequests_.clear();
    displayOutstanding_.clear();
    displayResults_.clear();
}

void StreamClient::clearMonitorQueuesLocked() {
    monitorListRequests_.clear();
    monitorListOutstanding_.clear();
    monitorListResult_.reset();
    monitorSwitchRequests_.clear();
    monitorSwitchOutstanding_.clear();
    monitorSwitchResults_.clear();
}

void StreamClient::setDisplayAllowed(bool allowed) {
    std::lock_guard lk(displayMutex_);
    displayAllowed_ = allowed;
    if (!allowed) {
        displayRevoke_ = false;
        clearDisplayQueuesLocked();
    }
}

void StreamClient::setMonitorAllowed(bool allowed) {
    std::lock_guard lk(displayMutex_);
    monitorAllowed_ = allowed;
    if (!allowed)
        clearMonitorQueuesLocked();
}

void StreamClient::setVirtualDisplayWatchMode(bool watch) {
    std::lock_guard lk(displayMutex_);
    displayWatch_ = watch;
    if (watch) {
        displayRevoke_ |= displayAllowed_ || monitorAllowed_;
        clearDisplayQueuesLocked();
        clearMonitorQueuesLocked();
    }
}

bool StreamClient::canManageMonitors() const {
    std::lock_guard lk(displayMutex_);
    return run_ && monitorAllowed_ && !displayWatch_ && !displayRevoke_;
}

bool StreamClient::requestMonitorList(uint32_t requestId) {
    std::lock_guard lk(displayMutex_);
    if (!run_ || !monitorAllowed_ || displayWatch_ || displayRevoke_ || !requestId ||
        monitorListOutstanding_.size() >= 8 ||
        std::find(monitorListOutstanding_.begin(), monitorListOutstanding_.end(), requestId) !=
            monitorListOutstanding_.end())
        return false;
    monitorListOutstanding_.push_back(requestId);
    monitorListRequests_.push_back({requestId});
    return true;
}

bool StreamClient::cancelMonitorRequest(uint32_t requestId) {
    if (!requestId)
        return false;
    std::lock_guard lk(displayMutex_);
    bool removed = false;
    auto eraseOutstanding = [&](std::deque<uint32_t>& ids) {
        for (auto it = ids.begin(); it != ids.end();) {
            if (*it == requestId) {
                it = ids.erase(it);
                removed = true;
            } else {
                ++it;
            }
        }
    };
    eraseOutstanding(monitorListOutstanding_);
    for (auto it = monitorListRequests_.begin(); it != monitorListRequests_.end();) {
        if (it->requestId == requestId) {
            it = monitorListRequests_.erase(it);
            removed = true;
        } else {
            ++it;
        }
    }
    if (monitorListResult_ && monitorListResult_->requestId == requestId) {
        monitorListResult_.reset();
        removed = true;
    }
    eraseOutstanding(monitorSwitchOutstanding_);
    for (auto it = monitorSwitchRequests_.begin(); it != monitorSwitchRequests_.end();) {
        if (it->requestId == requestId) {
            it = monitorSwitchRequests_.erase(it);
            removed = true;
        } else {
            ++it;
        }
    }
    for (auto it = monitorSwitchResults_.begin(); it != monitorSwitchResults_.end();) {
        if (it->requestId == requestId) {
            it = monitorSwitchResults_.erase(it);
            removed = true;
        } else {
            ++it;
        }
    }
    return removed;
}

std::optional<StreamClient::MonitorListing> StreamClient::fetchMonitorList() {
    std::lock_guard lk(displayMutex_);
    if (!run_ || !monitorListResult_)
        return std::nullopt;
    auto out = std::move(*monitorListResult_);
    monitorListResult_.reset();
    return out;
}

bool StreamClient::requestMonitorSwitch(uint32_t requestId, uint8_t index) {
    std::lock_guard lk(displayMutex_);
    if (!run_ || !monitorAllowed_ || displayWatch_ || displayRevoke_ || !requestId ||
        monitorSwitchOutstanding_.size() >= 16 ||
        std::find(monitorSwitchOutstanding_.begin(), monitorSwitchOutstanding_.end(), requestId) !=
            monitorSwitchOutstanding_.end())
        return false;
    monitorSwitchOutstanding_.push_back(requestId);
    monitorSwitchRequests_.push_back({requestId, index});
    return true;
}

std::optional<MonitorSwitchResultMsg> StreamClient::fetchMonitorSwitchResult() {
    std::lock_guard lk(displayMutex_);
    if (!run_ || monitorSwitchResults_.empty())
        return std::nullopt;
    auto out = monitorSwitchResults_.front();
    monitorSwitchResults_.pop_front();
    return out;
}

bool StreamClient::canManageVirtualDisplay() const {
    std::lock_guard lk(displayMutex_);
    return run_ && displayAllowed_ && !displayWatch_ && !displayRevoke_;
}

bool StreamClient::requestVirtualDisplay(uint32_t requestId, bool add) {
    std::lock_guard lk(displayMutex_);
    if (!run_ || !displayAllowed_ || displayWatch_ || displayRevoke_ || !requestId ||
        displayOutstanding_.size() >= 16 ||
        std::find(displayOutstanding_.begin(), displayOutstanding_.end(), requestId) != displayOutstanding_.end())
        return false;
    displayOutstanding_.push_back(requestId);
    displayRequests_.push_back({requestId, add ? VirtualDisplayAction::Add : VirtualDisplayAction::Restore});
    return true;
}

std::optional<VirtualDisplayResultMsg> StreamClient::fetchVirtualDisplayResult() {
    std::lock_guard lk(displayMutex_);
    if (!run_ || displayResults_.empty())
        return std::nullopt;
    auto result = displayResults_.front();
    displayResults_.pop_front();
    return result;
}

std::optional<FileOpResultMsg> StreamClient::fetchFileOpResult() {
    std::lock_guard lk(fileBrowserMutex_);
    if (fileOpResults_.empty())
        return std::nullopt;
    FileOpResultMsg out = fileOpResults_.front();
    fileOpResults_.pop_front();
    return out;
}

void StreamClient::setTransferState(uint32_t id, int state, int fail) {
    std::lock_guard lk(fileBrowserMutex_);
    for (auto& r : transferRows_) {
        if (r.id != id)
            continue;
        r.state = state;
        r.fail = fail;
        return;
    }
}

void StreamClient::setTransferProgress(uint32_t id, uint64_t done, uint64_t size) {
    std::lock_guard lk(fileBrowserMutex_);
    for (auto& r : transferRows_) {
        if (r.id != id)
            continue;
        r.done = done;
        if (size != 0)
            r.size = size;
        return;
    }
}

}  // namespace remoteflash
