// Shared rf_* C ABI. Platform files supply the renderer and input hooks.

#include <algorithm>
#include <cstdlib>
#include <cstring>
#include <string>
#include <unordered_map>
#include <vector>

#include "remoteflash/hid_keyboard.h"
#include "remoteflash/log.h"
#include "remoteflash/os.h"
#include "remoteflash/protocol.h"
#include "remoteflash/rf_ffi.h"
#include "remoteflash/utf8_path.h"
#include "remoteflash/win_file_clipboard.h"
#include "rf_ffi_session.h"

FfiSession::FfiSession() {
#ifndef RF_OS_ANDROID
    client.setCodecCaps(static_cast<uint8_t>(remoteflash::kCodecCapH264 | remoteflash::kCodecCapHevc |
                                             remoteflash::kCodecCapH264Chroma444 | remoteflash::kCodecCapHevcChroma444 |
                                             remoteflash::kCodecCapAv1 | remoteflash::kCodecCapVp9));
#endif
}

namespace {

std::mutex sessionsMutex;
uintptr_t nextHandle = 1;
std::unordered_map<void*, FfiSessionOwner> sessions;

#ifdef RF_OS_ANDROID
using SessionRef = FfiSessionOwner;
#else
using SessionRef = FfiSession*;
#endif

SessionRef acquireSession(void* h) {
    std::lock_guard lock(sessionsMutex);
    const auto found = sessions.find(h);
    if (found == sessions.end())
        return nullptr;
#ifdef RF_OS_ANDROID
    return found->second;
#else
    return found->second.get();
#endif
}

char* copyString(const std::string& text) {
    char* out = static_cast<char*>(std::malloc(text.size() + 1));
    if (out)
        std::memcpy(out, text.c_str(), text.size() + 1);
    return out;
}

// Copies UTF-8 bytes into a caller buffer: NUL-terminated, truncated to
// size - 1. No encoding conversion happens here.
void copyToBuffer(char* out, int size, const std::string& text) {
    if (!out || size <= 0)
        return;
    const size_t max = static_cast<size_t>(size) - 1;
    const size_t len = text.size() < max ? text.size() : max;
    if (len)
        std::memcpy(out, text.data(), len);
    out[len] = '\0';
}

// A listing popped by the C ABI stays reachable through its indexed entries,
// so entries are kept per session handle until the handle is destroyed.
template <typename Entry>
class ListingStore {
public:
    void remember(void* h, std::vector<Entry> entries) {
        std::lock_guard lock(mutex_);
        entries_[h] = std::move(entries);
    }

    bool get(void* h, int index, Entry& out) {
        std::lock_guard lock(mutex_);
        const auto found = entries_.find(h);
        if (found == entries_.end() || index < 0 || static_cast<size_t>(index) >= found->second.size())
            return false;
        out = found->second[static_cast<size_t>(index)];
        return true;
    }

    void forget(void* h) {
        std::lock_guard lock(mutex_);
        entries_.erase(h);
    }

private:
    std::mutex mutex_;
    std::unordered_map<void*, std::vector<Entry>> entries_;
};

ListingStore<remoteflash::StreamClient::RemoteEntry> dirListings;
ListingStore<remoteflash::StreamClient::RemoteMonitor> monitorListings;

// Looks up one transfer in the snapshot; returns false for an unknown id.
bool findTransfer(remoteflash::StreamClient& client, uint32_t id, remoteflash::StreamClient::TransferInfo& out) {
    const auto list = client.transfers();
    for (const auto& item : list) {
        if (item.id == id) {
            out = item;
            return true;
        }
    }
    return false;
}

bool transferFinished(const remoteflash::StreamClient::TransferInfo& info) {
    return info.state == remoteflash::StreamClient::kTransferDone ||
           info.state == remoteflash::StreamClient::kTransferFailed ||
           info.state == remoteflash::StreamClient::kTransferCancelled;
}

}  // namespace

extern "C" {

RF_API int rf_init_logging(const char* dir) {
#ifndef RF_OS_ANDROID
    if (!dir || !*dir)
        return 0;
    const auto path = remoteflash::pathFromUtf8(dir);
    if (path.empty())
        return 0;
    return remoteflash::log::initWithRetention("client", path, 31) ? 1 : 0;
#else
    (void)dir;
    return 0;
#endif
}

RF_API int rf_write_log(int level, const char* message) {
#ifndef RF_OS_ANDROID
    if (!message)
        return 0;
    switch (level) {
    case 0: remoteflash::log::debug("%s", message); break;
    case 1: remoteflash::log::info("%s", message); break;
    case 2: remoteflash::log::warn("%s", message); break;
    default: remoteflash::log::error("%s", message); break;
    }
    return 1;
#else
    (void)level;
    (void)message;
    return 0;
#endif
}

RF_API void rf_shutdown_logging() {
#ifndef RF_OS_ANDROID
    remoteflash::log::shutdown();
#endif
}

RF_API void* rf_create() {
    std::lock_guard lock(sessionsMutex);
    void* handle = reinterpret_cast<void*>(nextHandle++);
    auto session = makeFfiSession();
    session->client.setClipboardSyncEnabled(true);
    sessions.emplace(handle, std::move(session));
    return handle;
}

RF_API void rf_destroy(void* h) {
    decltype(sessions)::node_type removed;
    {
        std::lock_guard lock(sessionsMutex);
        removed = sessions.extract(h);
    }
    dirListings.forget(h);
    monitorListings.forget(h);
#ifdef RF_OS_WINDOWS
    remoteflash::winClipboardClearFilesIfOwned();
#endif
}

RF_API int rf_start_v2(void* h, const char* host, int port, const char* password, const char* relay,
                       const char* relay_key, const char* id, const void* session_grant, int session_grant_len,
                       int force_relay, int codec_caps, int relay_tcp_only, const char* proxy_host, int proxy_port,
                       int proxy_socks5, rf_relay_proxy_resolver relay_proxy_resolver, int deployment_mode,
                       const char* deployment_id) {
    using Deployment = remoteflash::StreamClient::Deployment;
    Deployment deployment;
    switch (deployment_mode) {
    case RF_DEPLOYMENT_DIRECT_IP: deployment = Deployment::DirectIp; break;
    case RF_DEPLOYMENT_FORWARD: deployment = Deployment::Forward; break;
    case RF_DEPLOYMENT_ENTERPRISE: deployment = Deployment::Enterprise; break;
    default: return 0;
    }
    auto s = acquireSession(h);
    if (!s)
        return 0;
#ifndef RF_OS_ANDROID
    std::lock_guard lock(s->lifecycleMutex);
#endif
    auto& client = s->client;
    if (codec_caps != 0)
        client.setCodecCaps(static_cast<uint8_t>(codec_caps));
    std::vector<uint8_t> grant;
    if (session_grant && session_grant_len > 0)
        grant.assign(static_cast<const uint8_t*>(session_grant),
                     static_cast<const uint8_t*>(session_grant) + session_grant_len);
    client.setRelayCredential(relay_key ? relay_key : "", std::move(grant));
    const bool ok = client.start(host ? host : "", static_cast<uint16_t>(port), password ? password : "",
                                 relay ? relay : "", id ? id : "", force_relay != 0, relay_tcp_only != 0,
                                 {proxy_host ? proxy_host : "", static_cast<uint16_t>(proxy_port), proxy_socks5 != 0},
                                 relay_proxy_resolver, deployment, deployment_id ? deployment_id : "");
    if (ok) {
#ifndef RF_OS_ANDROID
        s->started = true;
#endif
        s->onStarted();
    }
    return ok ? 1 : 0;
}

RF_API void rf_stop(void* h) {
    if (auto s = acquireSession(h)) {
#ifndef RF_OS_ANDROID
        std::lock_guard lock(s->lifecycleMutex);
        s->started = false;
#endif
        s->onStopping();
        s->client.dropIncomingClipboardFiles();
#ifdef RF_OS_WINDOWS
        remoteflash::winClipboardClearFilesIfOwned();
#endif
        s->client.stop();
    }
}

RF_API void rf_set_video_window(void* h, void* window) {
    if (auto s = acquireSession(h))
        s->setVideoWindow(window);
}

RF_API void rf_set_android_surface(void* h, void* jni_env, void* surface) {
    if (auto s = acquireSession(h))
        s->setAndroidSurface(jni_env, surface);
}

RF_API int rf_android_codec_caps(void) {
    return 0;  // The Android head queries MediaCodecList itself.
}

RF_API void rf_set_keyboard_capture(void* h, int enabled) {
    if (auto s = acquireSession(h))
        s->setKeyboardCapture(enabled != 0);
}

RF_API void rf_set_remote_cursor_visible(void* h, int visible) {
    if (auto s = acquireSession(h))
        s->setRemoteCursorVisible(visible != 0);
}

RF_API void rf_set_state_dir(void* h, const char* dir) {
    if (auto s = acquireSession(h); s && dir)
        s->client.setStateDir(dir);
}

RF_API int rf_prepare_managed_controller(void* h, void* public_key, int public_key_len) {
    auto s = acquireSession(h);
    if (!s || !public_key || public_key_len != remoteflash::kIdentityPublicKeySize)
        return 0;
#ifndef RF_OS_ANDROID
    std::lock_guard lock(s->lifecycleMutex);
    if (s->started)
        return 0;
#endif
    return s->client.prepareManagedController({static_cast<uint8_t*>(public_key), static_cast<size_t>(public_key_len)});
}

RF_API void rf_set_account_ticket(void* h, const void* session_grant, int session_grant_len) {
    auto s = acquireSession(h);
    if (!s || !session_grant || session_grant_len <= 0)
        return;
    const auto* bytes = static_cast<const uint8_t*>(session_grant);
    s->client.setSessionGrant(std::vector<uint8_t>(bytes, bytes + session_grant_len));
}

RF_API void rf_mouse_move(void* h, double x, double y) {
    if (auto s = acquireSession(h))
        s->client.postMouseMove(static_cast<float>(x), static_cast<float>(y));
}

RF_API void rf_mouse_button(void* h, int button, int down, double x, double y) {
    if (auto s = acquireSession(h))
        s->client.postMouseButton(button, down != 0, static_cast<float>(x), static_cast<float>(y));
}

RF_API void rf_wheel(void* h, int dx, int dy, double x, double y) {
    if (auto s = acquireSession(h))
        s->client.postWheel(dx, dy, static_cast<float>(x), static_cast<float>(y));
}

RF_API void rf_key_hid(void* h, int page, int usage, int down) {
    if (auto s = acquireSession(h))
        s->client.postKey(static_cast<uint16_t>(page), static_cast<uint16_t>(usage), down != 0);
}

RF_API void rf_key(void* h, int scan, int down) {
    auto s = acquireSession(h);
    if (!s)
        return;
    const uint8_t code = static_cast<uint8_t>(scan & 0xFF);
    const bool extended = (scan & 0xFF00) == 0xE000;
    const auto usage = remoteflash::hidScanToUsage(code, extended);
    if (usage)
        s->client.postKey(remoteflash::kHidPageKeyboard, *usage, down != 0);
}

RF_API void rf_release_all(void* h) {
    if (auto s = acquireSession(h))
        s->client.postReleaseAll();
}

RF_API void rf_post_text(void* h, const char* utf8) {
    auto s = acquireSession(h);
    if (!s || !utf8)
        return;
    // v3 separates committed text from structural edits. The IME represents
    // Backspace, Enter and Tab with control characters.
    std::string run;
    auto flush = [&] {
        if (!run.empty()) {
            s->client.postCommitText(std::move(run));
            run.clear();
        }
    };
    for (const char ch : std::string(utf8)) {
        uint8_t action = 0;
        if (ch == '\b')
            action = static_cast<uint8_t>(remoteflash::EditAction::Backspace);
        else if (ch == '\r' || ch == '\n')
            action = static_cast<uint8_t>(remoteflash::EditAction::Enter);
        else if (ch == '\t')
            action = static_cast<uint8_t>(remoteflash::EditAction::Tab);
        if (action) {
            flush();
            s->client.postEdit(action);
        } else {
            run.push_back(ch);
        }
    }
    flush();
}

RF_API void rf_set_config(void* h, int bitrate_mbps, int fps, int codec, int chroma) {
    if (auto s = acquireSession(h)) {
        const uint8_t codecPref = codec < 0 ? remoteflash::kMediaCodecAuto : static_cast<uint8_t>(codec);
        const uint8_t chromaPref = chroma < 0 ? remoteflash::kMediaChromaAuto : static_cast<uint8_t>(chroma + 1);
        s->client.setSessionConfig(bitrate_mbps > 0 ? static_cast<uint32_t>(bitrate_mbps) : 0, fps > 0 ? fps : 0,
                                   codecPref, chromaPref);
    }
}

RF_API void rf_set_clipboard_sync_enabled(void* h, int enabled) {
    if (auto s = acquireSession(h))
        s->client.setClipboardSyncEnabled(enabled != 0);
}

RF_API void rf_set_file_transfer_only_mode(void* h, int enabled) {
    if (auto s = acquireSession(h))
        s->client.setFileTransferOnlyMode(enabled != 0);
}

RF_API uint32_t rf_effective_allow(void* h) {
    auto s = acquireSession(h);
    return s ? s->client.effectiveAllow() : 0;
}

RF_API int rf_can_send_secure_attention(void* h) {
    auto s = acquireSession(h);
    return s && s->client.canSendSecureAttention() ? 1 : 0;
}

RF_API int rf_send_secure_attention(void* h) {
    auto s = acquireSession(h);
    return s && s->client.postSecureAttention() ? 1 : 0;
}

RF_API int rf_fill_media_info(void* h, int64_t* out) {
    int64_t values[6];
    if (!out || !rf_fill_media_info_v2(h, values, 6))
        return 0;
    std::copy_n(values, 4, out);
    return 1;
}

RF_API int rf_fill_media_info_v2(void* h, int64_t* out, int count) {
    if (!out || count < 6)
        return 0;
    auto s = acquireSession(h);
    if (!s)
        return 0;
    const auto info = s->client.mediaInfo();
    if (!info)
        return 0;
    out[0] = info->codecCaps;
    out[1] = info->chromaCaps;
    out[2] = info->maxFps;
    out[3] = info->maxBitrateMbps;
    out[4] = info->maxVideoKbps;
    out[5] = info->policyOptions;
    return 1;
}

RF_API char* rf_session_details(void* h) {
    auto s = acquireSession(h);
    if (!s)
        return nullptr;
    const auto info = s->client.runtimeInfo();
    auto sanitize = [](const std::string& v) {
        std::string out;
        out.reserve(v.size());
        for (char ch : v) {
            if (ch != '\n' && ch != '\r')
                out.push_back(ch);
        }
        return out;
    };
    std::string text;
    auto append = [&](const char* key, const std::string& val) {
        if (val.empty())
            return;
        if (!text.empty())
            text.push_back('\n');
        text.append(key);
        text.push_back('=');
        text.append(sanitize(val));
    };
    append("local_ip", info.localIp);
    append("remote_ip", info.remoteIp);
    append("host_ip", info.hostIp);
    append("host_version", info.hostVersion);
    append("host_capture", info.hostCapture);
    append("host_encoder", info.hostEncoder);
    append("local_decoder", info.localDecoder);
    append("local_codec", info.localCodec);
    if (info.hostStatus) {
        const auto& status = *info.hostStatus;
        if (status.valid & remoteflash::kHostStatusCpu)
            append("host_cpu_bp", std::to_string(status.cpuBasisPoints));
        if (status.valid & remoteflash::kHostStatusMemory) {
            append("host_memory_used", std::to_string(status.memoryUsedBytes));
            append("host_memory_total", std::to_string(status.memoryTotalBytes));
        }
        if (status.valid & remoteflash::kHostStatusUptime)
            append("host_uptime_seconds", std::to_string(status.uptimeSeconds));
    }
    return copyString(text);
}

RF_API void rf_send_file(void* h, const char* path) {
    if (auto s = acquireSession(h); s && path && *path)
        s->client.sendFile(path);
}

RF_API int rf_file_progress(void* h, int64_t* out) {
    auto s = acquireSession(h);
    if (!s || !out)
        return 0;
    out[0] = static_cast<int64_t>(s->client.fileBytesDone.load());
    out[1] = static_cast<int64_t>(s->client.fileBytesTotal.load());
    out[2] = static_cast<int64_t>(s->client.fileQueueCount.load());
    return 1;
}

// Not part of the existing macOS C ABI.
#ifndef RF_OS_MACOS
RF_API int rf_file_fail_reason(void* h) {
    auto s = acquireSession(h);
    return s ? s->client.fileFailReason.load() : 0;
}
#endif

RF_API char* rf_current_file_name(void* h) {
    auto s = acquireSession(h);
    if (!s)
        return nullptr;
    return copyString(s->client.currentFileName());
}

// ---------------------------------------------------------------------------
// File browser
// ---------------------------------------------------------------------------

RF_API uint32_t rf_request_dir_list(void* h, const char* path) {
    auto s = acquireSession(h);
    if (!s || !path)
        return 0;
    return s->client.requestDirList(path);
}

RF_API int rf_dir_list_pop(void* h, uint32_t* request_id, int* status, char* path, int path_size) {
    auto s = acquireSession(h);
    if (!s)
        return -1;
    auto listing = s->client.fetchDirListing();
    if (!listing)
        return -1;
    if (request_id)
        *request_id = listing->requestId;
    if (status)
        *status = listing->status;
    copyToBuffer(path, path_size, listing->path);
    const int count = static_cast<int>(listing->entries.size());
    dirListings.remember(h, std::move(listing->entries));
    return count;
}

RF_API int rf_dir_list_entry(void* h, int index, char* name, int name_size, int* type, uint64_t* size,
                             uint64_t* mtime) {
    auto s = acquireSession(h);
    if (!s || index < 0 || !name || name_size <= 0)
        return 0;
    remoteflash::StreamClient::RemoteEntry entry;
    if (!dirListings.get(h, index, entry))
        return 0;
    copyToBuffer(name, name_size, entry.name);
    if (type)
        *type = entry.type;
    if (size)
        *size = entry.size;
    if (mtime)
        *mtime = entry.mtimeSec;
    return 1;
}

RF_API int rf_transfer_count(void* h) {
    auto s = acquireSession(h);
    if (!s)
        return 0;
    return static_cast<int>(s->client.transfers().size());
}

RF_API int rf_transfer_info(void* h, int index, rf_transfer_info_t* out, char* name, int name_size, char* local_path,
                            int local_size, char* remote_path, int remote_size) {
    auto s = acquireSession(h);
    if (!s || index < 0 || !out || !name || name_size <= 0 || !local_path || local_size <= 0 || !remote_path ||
        remote_size <= 0)
        return 0;
    const auto list = s->client.transfers();
    if (static_cast<size_t>(index) >= list.size())
        return 0;
    const auto& item = list[static_cast<size_t>(index)];
    out->id = item.id;
    out->download = item.download ? 1 : 0;
    out->state = item.state;
    out->fail = item.fail;
    out->size = item.size;
    out->done = item.done;
    copyToBuffer(name, name_size, item.name);
    copyToBuffer(local_path, local_size, item.localPath);
    copyToBuffer(remote_path, remote_size, item.remotePath);
    return 1;
}

RF_API uint32_t rf_start_upload(void* h, const char* local_path, const char* remote_dir) {
    auto s = acquireSession(h);
    if (!s || !local_path || !remote_dir)
        return 0;
    return s->client.startUpload(local_path, remote_dir);
}

RF_API uint32_t rf_start_download(void* h, const char* remote_path, const char* local_path) {
    auto s = acquireSession(h);
    if (!s || !remote_path || !local_path)
        return 0;
    return s->client.startDownload(remote_path, local_path);
}

RF_API int rf_pause_transfer(void* h, uint32_t id) {
    auto s = acquireSession(h);
    if (!s || id == 0)
        return 0;
    remoteflash::StreamClient::TransferInfo info;
    if (!findTransfer(s->client, id, info) || transferFinished(info))
        return 0;
    s->client.pauseTransfer(id);
    return 1;
}

RF_API int rf_resume_transfer(void* h, uint32_t id) {
    auto s = acquireSession(h);
    if (!s || id == 0)
        return 0;
    remoteflash::StreamClient::TransferInfo info;
    if (!findTransfer(s->client, id, info) || info.state != remoteflash::StreamClient::kTransferPaused)
        return 0;
    s->client.resumeTransfer(id);
    return 1;
}

RF_API int rf_cancel_transfer(void* h, uint32_t id) {
    auto s = acquireSession(h);
    if (!s || id == 0)
        return 0;
    remoteflash::StreamClient::TransferInfo info;
    if (!findTransfer(s->client, id, info) || transferFinished(info))
        return 0;
    s->client.cancelTransfer(id);
    return 1;
}

RF_API void rf_clear_finished_transfers(void* h) {
    if (auto s = acquireSession(h))
        s->client.clearFinishedTransfers();
}

RF_API uint32_t rf_request_delete(void* h, const char* path) {
    auto s = acquireSession(h);
    if (!s || !path || !*path)
        return 0;
    return s->client.requestDelete(path);
}

RF_API uint32_t rf_request_rename(void* h, const char* path, const char* new_name) {
    auto s = acquireSession(h);
    if (!s || !path || !*path || !new_name || !*new_name)
        return 0;
    return s->client.requestRename(path, new_name);
}

RF_API uint32_t rf_request_mkdir(void* h, const char* path) {
    auto s = acquireSession(h);
    if (!s || !path || !*path)
        return 0;
    return s->client.requestMkdir(path);
}

RF_API int rf_fetch_file_op_result(void* h, uint32_t* request_id, int* status) {
    auto s = acquireSession(h);
    if (!s || !request_id || !status)
        return 0;
    const auto result = s->client.fetchFileOpResult();
    if (!result)
        return 0;
    *request_id = result->requestId;
    *status = result->status;
    return 1;
}

RF_API int rf_can_manage_virtual_display(void* h) {
    auto s = acquireSession(h);
    return s && s->client.canManageVirtualDisplay();
}

RF_API void rf_set_virtual_display_watch_mode(void* h, int watch) {
    if (auto s = acquireSession(h))
        s->client.setVirtualDisplayWatchMode(watch != 0);
}

RF_API int rf_request_virtual_display(void* h, uint32_t request_id, int add) {
    auto s = acquireSession(h);
    return s && (add == 0 || add == 1) && s->client.requestVirtualDisplay(request_id, add != 0);
}

RF_API int rf_fetch_virtual_display_result(void* h, uint32_t* request_id, int* status, int* active) {
    auto s = acquireSession(h);
    if (!s || !request_id || !status || !active)
        return 0;
    const auto result = s->client.fetchVirtualDisplayResult();
    if (!result)
        return 0;
    *request_id = result->requestId;
    *status = static_cast<int>(result->status);
    *active = result->active;
    return 1;
}

RF_API int rf_can_manage_monitors(void* h) {
    auto s = acquireSession(h);
    return s && s->client.canManageMonitors();
}

RF_API int rf_request_monitor_list(void* h, uint32_t request_id) {
    auto s = acquireSession(h);
    return s && request_id != 0 && s->client.requestMonitorList(request_id);
}

RF_API int rf_fetch_monitor_list(void* h, uint32_t* request_id, int* status, int* count) {
    auto s = acquireSession(h);
    if (!s || !request_id || !status || !count)
        return 0;
    auto listing = s->client.fetchMonitorList();
    if (!listing)
        return 0;
    *request_id = listing->requestId;
    *status = listing->status;
    *count = static_cast<int>(listing->monitors.size());
    monitorListings.remember(h, std::move(listing->monitors));
    return 1;
}

RF_API int rf_monitor_entry(void* h, int index, int* monitor_index, int* flags, int* width, int* height, int* left,
                            int* top, int* right, int* bottom, char* name, int name_size) {
    auto s = acquireSession(h);
    if (!s || index < 0)
        return 0;
    remoteflash::StreamClient::RemoteMonitor entry;
    if (!monitorListings.get(h, index, entry))
        return 0;
    if (monitor_index)
        *monitor_index = entry.index;
    if (flags)
        *flags = entry.flags;
    if (width)
        *width = entry.width;
    if (height)
        *height = entry.height;
    if (left)
        *left = entry.left;
    if (top)
        *top = entry.top;
    if (right)
        *right = entry.right;
    if (bottom)
        *bottom = entry.bottom;
    copyToBuffer(name, name_size, entry.name);
    return 1;
}

RF_API int rf_request_monitor_switch(void* h, uint32_t request_id, int monitor_index) {
    auto s = acquireSession(h);
    return s && request_id != 0 && monitor_index >= 0 && monitor_index <= 255 &&
           s->client.requestMonitorSwitch(request_id, static_cast<uint8_t>(monitor_index));
}

RF_API int rf_cancel_monitor_request(void* h, uint32_t request_id) {
    auto s = acquireSession(h);
    return s && request_id != 0 && s->client.cancelMonitorRequest(request_id);
}

RF_API int rf_fetch_monitor_switch_result(void* h, uint32_t* request_id, int* status) {
    auto s = acquireSession(h);
    if (!s || !request_id || !status)
        return 0;
    const auto result = s->client.fetchMonitorSwitchResult();
    if (!result)
        return 0;
    *request_id = result->requestId;
    *status = static_cast<int>(result->status);
    return 1;
}

RF_API int rf_post_clipboard(void* h, int mode, const void* data, int size) {
    using namespace remoteflash;
    auto s = acquireSession(h);
    if (!s || !data || size <= 0)
        return 0;
    if (!s->client.stats.activated.load() || !(s->client.effectiveAllow() & kCapClipToHost))
        return 0;
    const auto bytes = static_cast<size_t>(size);
    const auto* begin = static_cast<const char*>(data);
    if (mode == static_cast<int>(ClipMode::Text))
        return bytes > kClipTextMaxBytes ? -1 : s->client.postClipboardText(std::string(begin, bytes));
    if (mode == static_cast<int>(ClipMode::Png)) {
        if (bytes > kClipPngMaxBytes) {
            log::warn("clipboard: PNG exceeds the 16 MiB transfer limit\n");
            return -1;
        }
        return s->client.postClipboardPng(std::string(begin, bytes));
    }
    if (mode == static_cast<int>(ClipMode::Html)) {
        if (bytes > kClipTextMaxBytes)
            return -1;
        return s->client.postClipboardHtml(std::string(begin, bytes)) ? 1 : 0;
    }
    return 0;
}

RF_API char* rf_fetch_clipboard(void* h, int* mode, int* size, uint64_t* clock) {
    auto s = acquireSession(h);
    if (!s || !mode || !size || !clock)
        return nullptr;
    const auto update = s->client.fetchClipboardUpdate();
    if (!update)
        return nullptr;
    *mode = update->mode;
    *size = static_cast<int>(update->data.size());
    *clock = update->clock;
    return copyString(update->data);
}

RF_API void rf_report_clipboard_result(void* h, uint64_t clock, int applied) {
    if (auto s = acquireSession(h))
        s->client.reportClipboardResult(clock,
                                        applied ? remoteflash::ClipStatus::Applied : remoteflash::ClipStatus::Failed);
}

RF_API int rf_post_local_clipboard_files(void* h) {
    auto s = acquireSession(h);
    if (!s)
        return 0;
#ifdef RF_OS_WINDOWS
    remoteflash::WinClipboardFileSnapshot snapshot;
    std::string error;
    if (!remoteflash::winClipboardReadLocalFiles(snapshot, error)) {
        if (!error.empty())
            remoteflash::log::warn("clipboard: local file copy unsupported (%s)\n", error.c_str());
        return 0;
    }
    return s->client.postClipboardFiles(std::move(snapshot.descriptors), std::move(snapshot.paths), snapshot.sequence);
#else
    return 0;
#endif
}

RF_API int rf_apply_clipboard_files(void* h, uint64_t clock, const void* data, int size) {
    auto s = acquireSession(h);
    if (!s || !data || size <= 0)
        return -1;
    const auto bytes = std::span<const uint8_t>(static_cast<const uint8_t*>(data), static_cast<size_t>(size));
    auto bridge = s->client.prepareIncomingClipboardFiles(clock, bytes);
    if (!bridge)
        return -1;
#ifdef RF_OS_WINDOWS
    std::string error;
    if (!remoteflash::winClipboardPublishFiles(bridge->descriptors(), bridge, error)) {
        remoteflash::log::warn("clipboard: cannot publish received files (%s)\n", error.c_str());
        s->client.dropIncomingClipboardFiles();
        return -1;
    }
    return 1;
#else
    s->client.dropIncomingClipboardFiles();
    return 0;
#endif
}

RF_API void rf_clear_clipboard_files(void* h) {
    if (auto s = acquireSession(h))
        s->client.dropIncomingClipboardFiles();
#ifdef RF_OS_WINDOWS
    remoteflash::winClipboardClearFilesIfOwned();
#endif
}

RF_API int rf_apply_clipboard_html(void* h, const void* data, int size) {
    auto s = acquireSession(h);
    if (!s || !data || size <= 0)
        return -1;
    std::string plain;
    std::string html;
    if (!remoteflash::parseClipHtmlPayload({static_cast<const uint8_t*>(data), static_cast<size_t>(size)}, plain, html))
        return -1;
#ifdef RF_OS_WINDOWS
    std::string error;
    if (!remoteflash::winClipboardWriteHtml(plain, html, error)) {
        remoteflash::log::warn("clipboard: cannot write received HTML (%s)\n", error.c_str());
        return -1;
    }
    return 1;
#else
    return 0;
#endif
}

RF_API void rf_free_string(char* p) {
    std::free(p);
}

RF_API int rf_fill_stats(void* h, int64_t* out) {
    auto s = acquireSession(h);
    if (!s || !out)
        return 0;
    auto& st = s->client.stats;
    out[0] = static_cast<int64_t>(st.framesDecoded.exchange(0));
    out[1] = static_cast<int64_t>(st.framesRendered.exchange(0));
    out[2] = static_cast<int64_t>(st.bytes.exchange(0));
    out[3] = static_cast<int64_t>(st.rttUs.load());
    out[4] = st.videoWidth.load();
    out[5] = st.videoHeight.load();
    out[6] = static_cast<int64_t>(st.decodeTimeUs.exchange(0));
    out[7] = static_cast<int64_t>(st.decodedLatencyUs.exchange(0));
    out[8] = static_cast<int64_t>(st.packetsLost.load());
    out[9] = static_cast<int64_t>(st.lossEvents.load());
    out[10] = static_cast<int64_t>(st.backlogDrops.load());
    out[11] = static_cast<int64_t>(st.nacksSent.load());
    out[12] = st.cursorX.load();
    out[13] = st.cursorY.load();
    out[14] = st.cursorVisible.load() ? 1 : 0;
    out[15] = st.cursorShape.load();
    out[16] = st.activated.load() ? 1 : 0;
    out[17] = st.failReason.load();
    out[18] = st.pathKind.load();
    out[19] = st.qualityScore.load();
    out[20] = st.pathLossPermille.load();
    out[21] = static_cast<int64_t>(st.jitterUs.load());
    return 1;
}

RF_API int rf_cursor(void* h, int64_t* out) {
    auto s = acquireSession(h);
    if (!s || !out)
        return 0;
    auto& st = s->client.stats;
    if (!st.cursorReceived.load())
        return 0;
    out[0] = st.cursorX.load();
    out[1] = st.cursorY.load();
    out[2] = st.cursorVisible.load() ? 1 : 0;
    out[3] = st.cursorShape.load();
    return 1;
}

RF_API int rf_state(void* h) {
    auto s = acquireSession(h);
    if (!s)
        return 0;
    auto& st = s->client.stats;
    return (st.failReason.load() << 8) | (st.activated.load() ? 1 : 0);
}

RF_API int rf_connect_stage(void* h) {
    auto s = acquireSession(h);
    if (!s)
        return remoteflash::kConnectIdle;
    return s->client.stats.connectStage.load();
}

RF_API void rf_request_key_frame(void* h) {
    if (auto s = acquireSession(h))
        s->client.requestKeyFrame();
}

RF_API void rf_network_changed(void* h) {
    if (auto s = acquireSession(h))
        s->client.notifyNetworkChanged();
}

RF_API char* rf_host_key_prompt(void* h) {
    auto s = acquireSession(h);
    if (!s)
        return nullptr;
    const auto prompt = s->client.hostKeyPrompt();
    if (!prompt)
        return nullptr;
    return copyString(prompt->target + "\n" + prompt->fingerprint);
}

RF_API void rf_respond_host_key(void* h, int accept) {
    if (auto s = acquireSession(h))
        s->client.respondHostKey(accept != 0);
}

}  // extern "C"
