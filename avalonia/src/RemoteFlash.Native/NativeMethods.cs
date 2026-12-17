using System.Runtime.InteropServices;

namespace RemoteFlash.Native;

// One P/Invoke surface for both native implementations:
//   Windows -> remoteflash_ffi.dll   (avalonia/native/win)
//   Linux   -> libremoteflash_ffi.so (avalonia/native/linux, X11)
//   Android -> libremoteflash_ffi.so (avalonia/native/android/rf_ffi.cpp)
// Each runtime expands the bare name the way its platform expects, so no
// DllImport resolver is needed.
internal static class NativeMethods
{
    private const string Library = "remoteflash_ffi";

    [DllImport(Library)]
    internal static extern IntPtr rf_create();

    [DllImport(Library)]
    internal static extern void rf_destroy(IntPtr handle);

    [DllImport(Library)]
    internal static extern void rf_set_state_dir(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string dir);

    [DllImport(Library)]
    internal static extern int rf_init_logging([MarshalAs(UnmanagedType.LPUTF8Str)] string? dir);

    [DllImport(Library)]
    internal static extern int rf_write_log(int level, [MarshalAs(UnmanagedType.LPUTF8Str)] string? message);

    [DllImport(Library)]
    internal static extern void rf_shutdown_logging();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate int RelayProxyResolver(IntPtr destination, IntPtr proxyHost, int hostSize, out int proxyPort);

    [DllImport(Library)]
    internal static extern int rf_prepare_managed_controller(IntPtr handle, [Out] byte[] publicKey, int length);

    [DllImport(Library)]
    internal static extern int rf_start_v2(
        IntPtr handle,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? host,
        int port,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? password,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? relay,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? relayKey,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? id,
        [In] byte[]? accountTicket,
        int accountTicketLength,
        int forceRelay,
        int codecCaps,
        int relayTcpOnly,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? proxyHost,
        int proxyPort,
        int proxySocks5,
        RelayProxyResolver? relayProxyResolver,
        int deploymentMode,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string? deploymentId);

    [DllImport(Library)]
    internal static extern void rf_set_account_ticket(IntPtr handle, [In] byte[] accountTicket, int length);

    [DllImport(Library)]
    internal static extern void rf_stop(IntPtr handle);

    [DllImport(Library)]
    internal static extern void rf_set_video_window(IntPtr handle, IntPtr hwnd);

    [DllImport(Library)]
    internal static extern nuint rf_x11_create_video_window(nuint parent);

    [DllImport(Library)]
    internal static extern void rf_x11_destroy_video_window(nuint window);

    [DllImport(Library)]
    internal static extern void rf_x11_move_resize_video_window(nuint window, int x, int y, int width, int height);

    [DllImport(Library)]
    internal static extern void rf_x11_activate_window(nuint window);

    [DllImport(Library)]
    internal static extern void rf_set_android_surface(IntPtr handle, IntPtr jniEnv, IntPtr surface);

    [DllImport(Library)]
    internal static extern void rf_mouse_move(IntPtr handle, double x, double y);

    [DllImport(Library)]
    internal static extern void rf_mouse_button(IntPtr handle, int button, int down, double x, double y);

    [DllImport(Library)]
    internal static extern void rf_wheel(IntPtr handle, int dx, int dy, double x, double y);

    [DllImport(Library)]
    internal static extern void rf_key_hid(IntPtr handle, int page, int usage, int down);

    [DllImport(Library)]
    internal static extern void rf_key(IntPtr handle, int scan, int down);

    [DllImport(Library)]
    internal static extern void rf_release_all(IntPtr handle);

    [DllImport(Library)]
    internal static extern void rf_set_keyboard_capture(IntPtr handle, int enabled);

    [DllImport(Library)]
    internal static extern void rf_post_text(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string text);

    [DllImport(Library)]
    internal static extern void rf_set_config(IntPtr handle, int bitrateMbps, int fps, int codec, int chroma);

    [DllImport(Library)]
    internal static extern void rf_set_clipboard_sync_enabled(IntPtr handle, int enabled);

    [DllImport(Library)]
    internal static extern void rf_set_file_transfer_only_mode(IntPtr handle, int enabled);

    [DllImport(Library)]
    internal static extern int rf_fill_media_info_v2(IntPtr handle, [Out] long[] info, int count);

    [DllImport(Library)]
    internal static extern uint rf_effective_allow(IntPtr handle);

    [DllImport(Library)]
    internal static extern int rf_can_send_secure_attention(IntPtr handle);

    [DllImport(Library)]
    internal static extern int rf_send_secure_attention(IntPtr handle);

    [DllImport(Library)]
    internal static extern IntPtr rf_session_details(IntPtr handle);

    [DllImport(Library)]
    internal static extern void rf_send_file(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Library)]
    internal static extern int rf_file_progress(IntPtr handle, [Out] long[] counters);

    [DllImport(Library)]
    internal static extern int rf_file_fail_reason(IntPtr handle);

    [DllImport(Library)]
    internal static extern IntPtr rf_current_file_name(IntPtr handle);

    // File browser: directory listing, transfers, host-side file operations.
    // Every call returns immediately; results are polled.

    [DllImport(Library)]
    internal static extern uint rf_request_dir_list(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Library)]
    internal static extern int rf_dir_list_pop(IntPtr handle, out uint requestId, out int status, [Out] byte[] path, int pathSize);

    [DllImport(Library)]
    internal static extern int rf_dir_list_entry(IntPtr handle, int index, [Out] byte[] name, int nameSize, out int type, out ulong size, out ulong mtime);

    // Mirrors the native rf_transfer_info struct.
    [StructLayout(LayoutKind.Sequential)]
    internal struct RfTransferInfo
    {
        internal uint Id;
        internal int Download;
        internal int State;
        internal int Fail;
        internal ulong Size;
        internal ulong Done;
    }

    [DllImport(Library)]
    internal static extern int rf_transfer_count(IntPtr handle);

    [DllImport(Library)]
    internal static extern int rf_transfer_info(IntPtr handle, int index, out RfTransferInfo info, [Out] byte[] name, int nameSize, [Out] byte[] localPath, int localSize, [Out] byte[] remotePath, int remoteSize);

    [DllImport(Library)]
    internal static extern uint rf_start_upload(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string localPath, [MarshalAs(UnmanagedType.LPUTF8Str)] string remoteDir);

    [DllImport(Library)]
    internal static extern uint rf_start_download(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string remotePath, [MarshalAs(UnmanagedType.LPUTF8Str)] string localPath);

    [DllImport(Library)]
    internal static extern int rf_pause_transfer(IntPtr handle, uint id);

    [DllImport(Library)]
    internal static extern int rf_resume_transfer(IntPtr handle, uint id);

    [DllImport(Library)]
    internal static extern int rf_cancel_transfer(IntPtr handle, uint id);

    [DllImport(Library)]
    internal static extern void rf_clear_finished_transfers(IntPtr handle);

    [DllImport(Library)]
    internal static extern uint rf_request_delete(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Library)]
    internal static extern uint rf_request_rename(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string path, [MarshalAs(UnmanagedType.LPUTF8Str)] string newName);

    [DllImport(Library)]
    internal static extern uint rf_request_mkdir(IntPtr handle, [MarshalAs(UnmanagedType.LPUTF8Str)] string path);

    [DllImport(Library)]
    internal static extern int rf_fetch_file_op_result(IntPtr handle, out uint requestId, out int status);

    [DllImport(Library)]
    internal static extern int rf_can_manage_virtual_display(IntPtr handle);

    [DllImport(Library)]
    internal static extern void rf_set_virtual_display_watch_mode(IntPtr handle, int watch);

    [DllImport(Library)]
    internal static extern int rf_request_virtual_display(IntPtr handle, uint requestId, int add);

    [DllImport(Library)]
    internal static extern int rf_fetch_virtual_display_result(IntPtr handle, out uint requestId, out int status, out int active);

    [DllImport(Library)]
    internal static extern int rf_can_manage_monitors(IntPtr handle);

    [DllImport(Library)]
    internal static extern int rf_request_monitor_list(IntPtr handle, uint requestId);

    [DllImport(Library)]
    internal static extern int rf_fetch_monitor_list(IntPtr handle, out uint requestId, out int status, out int count);

    [DllImport(Library)]
    internal static extern int rf_monitor_entry(IntPtr handle, int index, out int monitorIndex, out int flags,
        out int width, out int height, out int left, out int top, out int right, out int bottom,
        [Out] byte[] name, int nameSize);

    [DllImport(Library)]
    internal static extern int rf_request_monitor_switch(IntPtr handle, uint requestId, int monitorIndex);

    [DllImport(Library)]
    internal static extern int rf_cancel_monitor_request(IntPtr handle, uint requestId);

    [DllImport(Library)]
    internal static extern int rf_fetch_monitor_switch_result(IntPtr handle, out uint requestId, out int status);

    [DllImport(Library)]
    internal static extern int rf_post_clipboard(IntPtr handle, int mode, byte[] data, int size);

    [DllImport(Library)]
    internal static extern IntPtr rf_fetch_clipboard(IntPtr handle, out int mode, out int size, out ulong clock);

    [DllImport(Library)]
    internal static extern void rf_report_clipboard_result(IntPtr handle, ulong clock, int applied);

    [DllImport(Library)]
    internal static extern int rf_post_local_clipboard_files(IntPtr handle);

    [DllImport(Library)]
    internal static extern int rf_apply_clipboard_html(IntPtr handle, byte[] data, int size);

    [DllImport(Library)]
    internal static extern int rf_apply_clipboard_files(IntPtr handle, ulong clock, byte[] data, int size);

    [DllImport(Library)]
    internal static extern void rf_clear_clipboard_files(IntPtr handle);

    [DllImport(Library)]
    internal static extern void rf_free_string(IntPtr text);

    [DllImport(Library)]
    internal static extern int rf_fill_stats(IntPtr handle, [Out] long[] counters);

    [DllImport(Library)]
    internal static extern int rf_cursor(IntPtr handle, [Out] long[] counters);

    [DllImport(Library)]
    internal static extern void rf_set_remote_cursor_visible(IntPtr handle, int visible);

    [DllImport(Library)]
    internal static extern int rf_state(IntPtr handle);

    [DllImport(Library)]
    internal static extern int rf_connect_stage(IntPtr handle);

    [DllImport(Library)]
    internal static extern void rf_request_key_frame(IntPtr handle);

    [DllImport(Library)]
    internal static extern void rf_network_changed(IntPtr handle);

    [DllImport(Library)]
    internal static extern IntPtr rf_host_key_prompt(IntPtr handle);

    [DllImport(Library)]
    internal static extern void rf_respond_host_key(IntPtr handle, int accept);
}
