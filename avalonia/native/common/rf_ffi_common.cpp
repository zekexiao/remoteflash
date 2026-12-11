// Shared rf_* C ABI. Platform files supply the renderer and input hooks.

#include <cstdlib>
#include <cstring>
#include <string>
#include <unordered_map>
#include <vector>

#include "remoteflash/hid_keyboard.h"
#include "remoteflash/log.h"
#include "remoteflash/protocol.h"
#include "remoteflash/rf_ffi.h"
#include "rf_ffi_session.h"

FfiSession::FfiSession() {
#ifndef __ANDROID__
    client.setCodecCaps(static_cast<uint8_t>(remoteflash::kCodecCapH264 | remoteflash::kCodecCapHevc |
                                             remoteflash::kCodecCapChroma444));
#endif
}

namespace {

std::mutex sessionsMutex;
uintptr_t nextHandle = 1;
std::unordered_map<void*, FfiSessionOwner> sessions;

#ifdef __ANDROID__
using SessionRef = FfiSessionOwner;
#else
using SessionRef = FfiSession*;
#endif

SessionRef acquireSession(void* h) {
    std::lock_guard lock(sessionsMutex);
    const auto found = sessions.find(h);
    if (found == sessions.end())
        return nullptr;
#ifdef __ANDROID__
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

}  // namespace

extern "C" {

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
#ifndef __ANDROID__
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
#ifndef __ANDROID__
        s->started = true;
#endif
        s->onStarted();
    }
    return ok ? 1 : 0;
}

RF_API void rf_stop(void* h) {
    if (auto s = acquireSession(h)) {
#ifndef __ANDROID__
        std::lock_guard lock(s->lifecycleMutex);
        s->started = false;
#endif
        s->onStopping();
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
#ifndef __ANDROID__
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

RF_API int rf_fill_media_info(void* h, int64_t* out) {
    auto s = acquireSession(h);
    if (!s || !out)
        return 0;
    const auto info = s->client.mediaInfo();
    if (!info)
        return 0;
    out[0] = info->codecCaps;
    out[1] = info->chromaCaps;
    out[2] = info->maxFps;
    out[3] = info->maxBitrateMbps;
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
#ifndef __APPLE__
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
