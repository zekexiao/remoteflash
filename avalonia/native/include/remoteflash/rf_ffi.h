// C ABI shared by the Avalonia Windows, Linux and Android heads.
//
// The session layer is plain C++ (core/ + session/); both heads reach it
// through these functions. The Android build exposes them from
// libremoteflash_ffi.so, the Windows build from remoteflash_ffi.dll and the
// Linux desktop build from libremoteflash_ffi.so (avalonia/native/linux). Keep all
// implementations in sync: the Avalonia binding (RemoteFlash.Native) is
// compiled once and loads whichever library the platform provides.
//
// Memory rule: strings returned by rf_* are malloc'ed; release them with
// rf_free_string. Handles come from rf_create and die with rf_destroy.
#pragma once

#include <stdint.h>

#include "remoteflash/os.h"

#if defined(RF_OS_WINDOWS)
#define RF_API __declspec(dllexport)
#else
#define RF_API __attribute__((visibility("default")))
#endif

#ifdef __cplusplus
extern "C" {
#endif

// Creates an idle session. Nothing connects until rf_start_v2.
RF_API void* rf_create(void);
// Stops and releases a session. Must be called once per handle.
RF_API void rf_destroy(void* h);

// Directory for per-device state (known_hosts today). Call before rf_start_v2.
RF_API void rf_set_state_dir(void* h, const char* dir);

// Desktop client log: enables the native logger's client_yyyy-MM-dd.log sink
// (local date, 31 calendar days) in `dir`. Returns 1 when the file sink is
// active. rf_write_log writes one already-structured single-line message
// through the same sink (level: 0 debug, 1 info, 2 warn, 3 error). Android
// keeps its logcat logger and returns 0.
RF_API int rf_init_logging(const char* dir);
RF_API int rf_write_log(int level, const char* message);
RF_API void rf_shutdown_logging(void);

// Resolves the system proxy for a relay destination. Returns 0 for direct, 1 for HTTP,
// 2 for SOCKS5, or -1 for failure. Proxy results fill the host buffer and port.
typedef int (*rf_relay_proxy_resolver)(const char* destination, char* proxy_host, int host_size, int* proxy_port);

// Connects. `relay` is "host[:port]" (master); `id` selects device-id mode.
// `session_grant` is the signed Enterprise session grant a device-id lookup
// presents. `codec_caps` is the kCodecCap* bitmask the platform decoder
// supports (including the per-codec 4:4:4 bits).
// Returns 0 on failure to start, 1 once the network thread is running.
enum rf_deployment_mode {
    RF_DEPLOYMENT_DIRECT_IP = 1,
    RF_DEPLOYMENT_FORWARD = 2,
    RF_DEPLOYMENT_ENTERPRISE = 3,
};

RF_API int rf_start_v2(void* h, const char* host, int port, const char* password, const char* relay,
                       const char* relay_key, const char* id, const void* session_grant, int session_grant_len,
                       int force_relay, int codec_caps, int relay_tcp_only, const char* proxy_host, int proxy_port,
                       int proxy_socks5, rf_relay_proxy_resolver relay_proxy_resolver, int deployment_mode,
                       const char* deployment_id);

// Stops the current run and generates a new Enterprise controller key; the private key stays native.
RF_API int rf_prepare_managed_controller(void* h, void* public_key, int public_key_len);

// Replaces the Enterprise session grant used by later lookups, which also
// renews the lease of a live managed session.
RF_API void rf_set_account_ticket(void* h, const void* session_grant, int session_grant_len);

// Stops the session but keeps the handle reusable.
RF_API void rf_stop(void* h);

// Pointer input. Coordinates are normalized 0..1 over the video picture.
RF_API void rf_mouse_move(void* h, double x, double y);
RF_API void rf_mouse_button(void* h, int button, int down, double x, double y);
RF_API void rf_wheel(void* h, int dx, int dy, double x, double y);

// Physical keyboard by Windows scan code (low byte + E0 in bit 8).
RF_API void rf_key(void* h, int scan, int down);
// Physical keyboard by USB HID usage (page 0x07). Layout independent.
RF_API void rf_key_hid(void* h, int page, int usage, int down);
// Installs or removes the low-level keyboard hook that lets the session own
// Win/Alt+Tab and other global hotkeys while the video has focus.
RF_API void rf_set_keyboard_capture(void* h, int enabled);
// Releases every key and mouse button held by this session.
RF_API void rf_release_all(void* h);

// Committed UTF-8 text. "\b", "\r"/"\n" and "\t" map to structural edits.
RF_API void rf_post_text(void* h, const char* utf8);

// Session media requirement. bitrate_mbps = 0 and fps = 0 mean "no client
// cap"; codec/chroma take -1 for "host picks", codec 0 = H.264, 1 = HEVC,
// 2 = AV1, 3 = VP9, and chroma 0 = 4:2:0, 1 = 4:4:4, 2 = gray (low-latency
// mode). AV1/VP9 are 8-bit 4:2:0 first (including gray). The host clamps
// these against the capabilities it reports in rf_fill_media_info.
RF_API void rf_set_config(void* h, int bitrate_mbps, int fps, int codec, int chroma);
RF_API void rf_set_clipboard_sync_enabled(void* h, int enabled);
// File-transfer-only connection mode: no clipboard capabilities are offered
// in SessionOpen/AllowUpdate (input and file permissions stay unchanged).
RF_API void rf_set_file_transfer_only_mode(void* h, int enabled);

// Host media ceilings, filled once the host's MediaInfo arrives. out[0..3]:
//   0 codecCaps (kCodecCap* bits)  1 chromaCaps (kChromaCap* bits)
//   2 maxFps (0 = no host cap)     3 maxBitrateMbps (0 = no fixed ceiling)
// Returns 1 when out was filled, 0 before MediaInfo or for a null handle.
RF_API int rf_fill_media_info(void* h, int64_t* out);
// Same snapshot plus out[4] exact video kbps (0 = adaptive), out[5] policy bits
// (1 original, 2 custom quality, 4 custom fps). Count is in int64_t elements.
// Returns 0 without writing when count < 6 or the snapshot is unavailable.
RF_API int rf_fill_media_info_v2(void* h, int64_t* out, int count);
// Current negotiated kCap* permissions, including live AllowUpdate changes.
RF_API uint32_t rf_effective_allow(void* h);
// Host Secure Attention Sequence (Ctrl+Alt+Del). Returns 1 when the active
// host advertises kCapSecureAttention and the session may send keyboard input.
RF_API int rf_can_send_secure_attention(void* h);
// Queues one SecureAttention InputOp. Returns 1 when queued, 0 when unavailable.
RF_API int rf_send_secure_attention(void* h);

// Runtime session details for the HUD, formatted as newline-separated
// "key=value" lines (malloc'ed; release with rf_free_string):
//   local_ip, remote_ip, host_ip, host_version, host_capture, host_encoder,
//   local_decoder, local_codec
// Optional fresh system fields (decimal integers): host_cpu_bp (0..10000),
// host_memory_used/host_memory_total (bytes), host_uptime_seconds.
// Unknown/expired values are omitted. Caller must clear previously shown values.
RF_API char* rf_session_details(void* h);

// File upload. `path` is a local filesystem path; files are sent one at a
// time. rf_file_progress fills done, total and queued; rf_current_file_name
// returns the active file name (malloc'ed, empty when idle).
RF_API void rf_send_file(void* h, const char* path);
RF_API int rf_file_progress(void* h, int64_t* out);
RF_API char* rf_current_file_name(void* h);

// ---------------------------------------------------------------------------
// File browser: directory listing, transfers, host-side file operations
// ---------------------------------------------------------------------------
//
// Every call is thread-safe, returns immediately and is polled for results.
// Strings are UTF-8.

// Queues a listing of `path` (empty = the host's root view). Returns the
// request id.
RF_API uint32_t rf_request_dir_list(void* h, const char* path);
// Takes the next finished listing and returns its entry count, or -1 when no
// listing is ready. `path` receives the canonical directory the host listed
// (NUL-terminated, truncated to path_size - 1).
RF_API int rf_dir_list_pop(void* h, uint32_t* request_id, int* status, char* path, int path_size);
// Entry `index` of the listing last taken by rf_dir_list_pop. Returns 1 when
// filled. type: 1 file, 2 directory, 3 symlink, 4 other.
RF_API int rf_dir_list_entry(void* h, int index, char* name, int name_size, int* type, uint64_t* size, uint64_t* mtime);

// state: 0 queued, 1 active, 2 paused, 3 done, 4 failed, 5 cancelled.
// fail: 0 none, 1 local file could not be opened, 2 host refused,
//       3 host could not write, 4 no progress, 5 local write failed.
// The typedef carries the _t suffix because the accessor below is named
// rf_transfer_info: a typedef and a function may not share an identifier.
typedef struct rf_transfer_info {
    uint32_t id;
    int32_t download;
    int32_t state;
    int32_t fail;
    uint64_t size;
    uint64_t done;
} rf_transfer_info_t;
// Number of transfers in the table; finished ones stay until cleared.
RF_API int rf_transfer_count(void* h);
// Fills `out` and the three paths (NUL-terminated, truncated) for transfer
// `index`. Returns 1 when filled, 0 otherwise.
RF_API int rf_transfer_info(void* h, int index, rf_transfer_info_t* out, char* name, int name_size, char* local_path,
                            int local_size, char* remote_path, int remote_size);
// Return the transfer id, or 0 when the request could not be queued.
RF_API uint32_t rf_start_upload(void* h, const char* local_path, const char* remote_dir);
RF_API uint32_t rf_start_download(void* h, const char* remote_path, const char* local_path);
RF_API int rf_pause_transfer(void* h, uint32_t id);
RF_API int rf_resume_transfer(void* h, uint32_t id);
RF_API int rf_cancel_transfer(void* h, uint32_t id);
RF_API void rf_clear_finished_transfers(void* h);

// Host-side file operations; each returns a request id and the result arrives
// through rf_fetch_file_op_result. status: 0 ok, 1 denied, 2 not found,
// 3 not empty, 4 already exists, 5 failed.
RF_API uint32_t rf_request_delete(void* h, const char* path);
RF_API uint32_t rf_request_rename(void* h, const char* path, const char* new_name);
RF_API uint32_t rf_request_mkdir(void* h, const char* path);
// Takes the next finished result. Returns 1 when one was taken, 0 when none is
// ready or an argument is null.
RF_API int rf_fetch_file_op_result(void* h, uint32_t* request_id, int* status);

RF_API int rf_can_manage_virtual_display(void* h);
RF_API void rf_set_virtual_display_watch_mode(void* h, int watch);
RF_API int rf_request_virtual_display(void* h, uint32_t request_id, int add);
RF_API int rf_fetch_virtual_display_result(void* h, uint32_t* request_id, int* status, int* active);

// Host display listing and switching. Watch mode is shared with the virtual
// display watch flag (rf_set_virtual_display_watch_mode) and clears queues.
RF_API int rf_can_manage_monitors(void* h);
// request_id must be nonzero. Returns 1 when queued.
RF_API int rf_request_monitor_list(void* h, uint32_t request_id);
// Takes the latest finished listing. Returns 1 when a list was taken (count may
// be 0 for error statuses), 0 when none is ready or the handle is null.
// status: 0 ok, 1 denied, 2 busy, 3 failed. Entry names are read through
// rf_monitor_entry after this call.
RF_API int rf_fetch_monitor_list(void* h, uint32_t* request_id, int* status, int* count);
// Fills entry `index` of the listing last taken by rf_fetch_monitor_list.
// flags bit0 = primary, bit1 = current. Returns 1 when filled.
RF_API int rf_monitor_entry(void* h, int index, int* monitor_index, int* flags, int* width, int* height, int* left,
                            int* top, int* right, int* bottom, char* name, int name_size);
// Switches the host capture to monitor_index (0..255). Returns 1 when queued.
RF_API int rf_request_monitor_switch(void* h, uint32_t request_id, int monitor_index);
// Drops an unfinished list/switch request by id, so a late reply is ignored.
// Returns 1 when a queued request, outstanding id, or stored result matched.
RF_API int rf_cancel_monitor_request(void* h, uint32_t request_id);
// Takes the next switch result. status: 0 ok, 1 denied, 2 busy, 3 failed,
// 4 not found, 5 conflict. Returns 1 when a result was taken.
RF_API int rf_fetch_monitor_switch_result(void* h, uint32_t* request_id, int* status);

// Clipboard modes: 1 = UTF-8, 2 = clear (receive only), 3 = PNG.
// Returns 1 queued, -1 invalid data or over the size limit, 0 unavailable.
RF_API int rf_post_clipboard(void* h, int mode, const void* data, int size);
// Returns malloc'ed bytes or NULL if no version is pending. Release with
// rf_free_string; report the OS write result using the returned clock.
RF_API char* rf_fetch_clipboard(void* h, int* mode, int* size, uint64_t* clock);
RF_API void rf_report_clipboard_result(void* h, uint64_t clock, int applied);
// Clipboard file copy (Windows). Capture local Explorer files (including
// bounded folders) from the OS clipboard and queue them for the host.
// Returns 1 queued/unchanged, 0 no files or unavailable, -1 invalid/refused.
RF_API int rf_post_local_clipboard_files(void* h);
// Apply received rich-text clipboard payload (plainLen(u16)+plain+html).
// Returns 1 applied, 0 unavailable on this platform, -1 invalid/failed.
RF_API int rf_apply_clipboard_html(void* h, const void* data, int size);
// Publish a received Files clipboard version (mode 4) as delayed OLE
// FileGroupDescriptorW/FileContents. Returns 1 applied, 0 unavailable,
// -1 invalid or failed.
RF_API int rf_apply_clipboard_files(void* h, uint64_t clock, const void* data, int size);
// Drop any clipboard file object this process installed (session end/watch).
RF_API void rf_clear_clipboard_files(void* h);

RF_API void rf_free_string(char* p);

// Snapshot of 22 int64 counters, drained once per second by the UI. Returns 0
// for a null handle.
//   0 framesDecoded/s  1 framesRendered/s  2 bytes/s  3 rttUs
//   4 videoWidth  5 videoHeight  6 decodeTimeUs(sum)  7 decodedLatencyUs(sum)
//   8 packetsLost  9 lossEvents  10 backlogDrops  11 nacksSent
//   12 cursorX  13 cursorY  14 cursorVisible  15 cursorShape
//   16 connected  17 failReason  18 pathKind  19 qualityScore
//   20 pathLossPermille  21 jitterUs
RF_API int rf_fill_stats(void* h, int64_t* out);

// Remote cursor snapshot: x, y (0..65535 over the video), visible, shape.
// Kept separate from rf_fill_stats so the UI can poll the cursor at display
// rate without draining the per-second rate counters. Returns 0 if no cursor
// has been received or the handle is null, and 1 when out was filled.
RF_API int rf_cursor(void* h, int64_t* out);
RF_API void rf_set_remote_cursor_visible(void* h, int visible);

// Low bit = activated, high byte = SessionFail reason.
RF_API int rf_state(void* h);

// Phase of the current connection attempt (ConnectStage in session/stream_client.h):
// 0 idle, 1 resolving, 2 rendezvous, 3 probing, 4 handshaking, 5 activating,
// 6 active, 7 failed, 8 host unavailable. Lets the UI name the leg that is slow instead of
// showing one generic "connecting" state. 0 for a null handle.
RF_API int rf_connect_stage(void* h);

RF_API void rf_request_key_frame(void* h);
RF_API void rf_network_changed(void* h);

// First-contact direct connection. Returns malloc'ed "target\nfingerprint"
// while the user must compare fingerprints, or NULL.
RF_API char* rf_host_key_prompt(void* h);
RF_API void rf_respond_host_key(void* h, int accept);

// ---------------------------------------------------------------------------
// Platform video attachment
// ---------------------------------------------------------------------------

// Windows: a child HWND provided by the UI framework. Linux: an X11 window
// from rf_x11_create_video_window. Passing NULL detaches
// and tears down the decoder/swap chain. The session keeps running.
RF_API void rf_set_video_window(void* h, void* hwnd);

// Android: a Java android.view.Surface (jobject) plus the JNIEnv* it is valid
// in. Passing NULL detaches. The native side keeps its own ANativeWindow
// reference.
RF_API void rf_set_android_surface(void* h, void* jni_env, void* surface);

// Linux/X11: creates a child window of `parent` (an X11 window id) for
// Avalonia's NativeControlHost to position, and destroys it again. The id is
// what rf_set_video_window takes on Linux. Returns 0 on failure.
RF_API unsigned long rf_x11_create_video_window(unsigned long parent);
RF_API void rf_x11_destroy_video_window(unsigned long window);
RF_API void rf_x11_move_resize_video_window(unsigned long window, int x, int y, int width, int height);

// Linux/X11: asks the window manager to raise and focus a top-level window
// with a pager-sourced _NET_ACTIVE_WINDOW, which focus-stealing prevention
// (KWin, Mutter) honours for single-instance activation.
RF_API void rf_x11_activate_window(unsigned long window);

// Android only: kCodecCap* bitmask for the platform's MediaCodec support.
// The Avalonia Android head reports this before rf_start.
RF_API int rf_android_codec_caps(void);

// macOS: creates/destroys the hit-test-transparent NSView used by
// NativeControlHost. The returned view is passed to rf_set_video_window.
RF_API void* rf_mac_create_video_view(void* parent);
RF_API void rf_mac_destroy_video_view(void* view);
RF_API void rf_mac_set_video_rect(void* view, double x, double y, double width, double height);
RF_API void rf_mac_display_frame(void* view, const uint8_t* bgra, int width, int height, int stride);

#ifdef __cplusplus
}
#endif
