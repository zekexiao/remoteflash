using System.Runtime.InteropServices;
using System.Text;

namespace RemoteFlash.Native;

// Owns one native session handle and hides the C ABI from the view models.
// Start/stop are serialized because rf_start resolves DNS on the caller's
// thread and the native session is not safe to start and stop concurrently.
public sealed class SessionController : IDisposable
{
    private readonly SemaphoreSlim _lifecycle = new(1, 1);
    private readonly long[] _counters = new long[22];
    private readonly long[] _cursorCounters = new long[4];
    private readonly long[] _fileCounters = new long[3];
    private readonly long[] _mediaInfo = new long[6];
    private IntPtr _handle;
    private bool _disposed;
    private NativeMethods.RelayProxyResolver? _relayProxyResolver;

    public SessionStats Stats { get; } = new();

    public SessionController()
    {
        _handle = NativeMethods.rf_create();
        if (_handle != IntPtr.Zero)
            NativeMethods.rf_set_state_dir(_handle, StateDirectory);
    }

    public IntPtr Handle => _handle;
    public bool IsOpen => _handle != IntPtr.Zero;

    // %LOCALAPPDATA%/remoteflash/avalonia on desktop; the app's files directory
    // on Android (Environment maps LocalApplicationData there).
    public static string StateDirectory
    {
        get
        {
            var overrideDir = Environment.GetEnvironmentVariable("REMOTEFLASH_STATE_DIR");
            if (!string.IsNullOrEmpty(overrideDir))
            {
                TryCreate(overrideDir);
                return overrideDir;
            }
            var root = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(root))
                root = Path.GetTempPath();
            var dir = Path.Combine(root, "remoteflash", "avalonia");
            TryCreate(dir);
            return dir;
        }
    }

    private static void TryCreate(string dir)
    {
        try
        {
            Directory.CreateDirectory(dir);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    public async Task<byte[]?> PrepareManagedControllerAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            var key = new byte[32];
            return await Task.Run(() => _handle != IntPtr.Zero && !_disposed &&
                NativeMethods.rf_prepare_managed_controller(_handle, key, key.Length) != 0 ? key : null)
                .ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    public async Task<bool> StartAsync(ConnectionProfile profile)
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            return await Task.Run(() => StartCore(profile)).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private bool StartCore(ConnectionProfile profile)
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return false;

        // A stopped session keeps its handle; stop any previous run first.
        NativeMethods.rf_stop(handle);
        _relayProxyResolver = profile.ResolveRelayProxy is { } resolve
            ? (IntPtr destination, IntPtr host, int size, out int port) =>
                ResolveProxy(resolve, destination, host, size, out port)
            : null;
        Stats.Reset();

        var ticket = profile.AccountTicket ?? Array.Empty<byte>();
        return NativeMethods.rf_start_v2(
            handle,
            profile.Host,
            profile.Port,
            profile.Password,
            profile.Relay,
            profile.RelayKey,
            profile.DeviceId,
            ticket,
            ticket.Length,
            profile.ForceRelay ? 1 : 0,
            profile.CodecCaps,
            profile.RelayTcpOnly ? 1 : 0,
            profile.RelayProxy?.IdnHost,
            profile.RelayProxy?.Port ?? 0,
            profile.RelayProxy?.Scheme == "socks5" ? 1 : 0,
            _relayProxyResolver,
            (int)profile.ServerMode,
            profile.DeploymentId) != 0;
    }

    private static int ResolveProxy(Func<string, Uri?> resolve, IntPtr destination, IntPtr host, int size, out int port)
    {
        port = 0;
        try
        {
            var proxy = resolve(Marshal.PtrToStringUTF8(destination)!);
            if (proxy is null)
                return 0;
            var bytes = Encoding.ASCII.GetBytes(proxy.IdnHost);
            if (bytes.Length >= size)
                return -1;
            Marshal.Copy(bytes, 0, host, bytes.Length);
            Marshal.WriteByte(host, bytes.Length, 0);
            port = proxy.Port;
            return proxy.Scheme == "socks5" ? 2 : 1;
        }
        catch (Exception)
        {
            return -1;
        }
    }

    public async Task StopAsync()
    {
        await _lifecycle.WaitAsync().ConfigureAwait(false);
        try
        {
            // rf_stop joins the libuv network thread; never block the UI thread.
            await Task.Run(StopCore).ConfigureAwait(false);
        }
        finally
        {
            _lifecycle.Release();
        }
    }

    private void StopCore()
    {
        if (_handle != IntPtr.Zero && !_disposed)
        {
            NativeMethods.rf_stop(_handle);
            _relayProxyResolver = null;
        }
        Stats.Reset();
    }

    public void AttachDesktopWindow(IntPtr hwnd)
    {
        if (_handle != IntPtr.Zero && !_disposed)
            NativeMethods.rf_set_video_window(_handle, hwnd);
    }

    public void AttachAndroidSurface(IntPtr jniEnv, IntPtr surface)
    {
        if (_handle != IntPtr.Zero && !_disposed)
            NativeMethods.rf_set_android_surface(_handle, jniEnv, surface);
    }

    // Returns true when a fresh stats snapshot was applied.
    public bool Refresh()
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return false;
        if (NativeMethods.rf_fill_stats(handle, _counters) == 0)
            return false;
        Stats.Apply(_counters);
        return true;
    }

    public int ReadState()
    {
        var handle = _handle;
        return handle == IntPtr.Zero || _disposed ? 0 : NativeMethods.rf_state(handle);
    }

    public bool Connected => (ReadState() & 1) != 0;
    public int FailReason => (ReadState() >> 8) & 0xff;

    // Where the current attempt is (ConnectStage). Cheap enough for the
    // 200 ms state poll; idle when no session has been started.
    public int ReadConnectStage()
    {
        var handle = _handle;
        return handle == IntPtr.Zero || _disposed ? 0 : NativeMethods.rf_connect_stage(handle);
    }

    // Cursor position is polled separately from the rate counters so the
    // overlay can follow the remote pointer without disturbing fps sampling.
    public CursorSnapshot? RefreshCursor()
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed || NativeMethods.rf_cursor(handle, _cursorCounters) == 0)
            return null;
        return new CursorSnapshot(
            _cursorCounters[0] / 65535.0,
            _cursorCounters[1] / 65535.0,
            _cursorCounters[2] != 0,
            (int)_cursorCounters[3]);
    }

    public HostKeyPrompt? ReadHostKeyPrompt()
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return null;
        var p = NativeMethods.rf_host_key_prompt(handle);
        if (p == IntPtr.Zero)
            return null;
        try
        {
            var text = Marshal.PtrToStringUTF8(p);
            if (string.IsNullOrEmpty(text))
                return null;
            var nl = text.IndexOf('\n');
            return nl < 0 ? null : new HostKeyPrompt(text[..nl], text[(nl + 1)..]);
        }
        finally
        {
            NativeMethods.rf_free_string(p);
        }
    }

    public SessionRuntimeDetails GetRuntimeDetails()
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return SessionRuntimeDetails.Empty;
        var p = NativeMethods.rf_session_details(handle);
        if (p == IntPtr.Zero)
            return SessionRuntimeDetails.Empty;
        try
        {
            return SessionRuntimeDetails.Parse(Marshal.PtrToStringUTF8(p));
        }
        finally
        {
            NativeMethods.rf_free_string(p);
        }
    }

    public void RespondHostKey(bool accept)
    {
        if (_handle != IntPtr.Zero && !_disposed)
            NativeMethods.rf_respond_host_key(_handle, accept ? 1 : 0);
    }

    public void MouseMove(double x, double y) => Guard(h => NativeMethods.rf_mouse_move(h, x, y));

    public void MouseButton(int button, bool down, double x, double y) =>
        Guard(h => NativeMethods.rf_mouse_button(h, button, down ? 1 : 0, x, y));

    public void Wheel(int dx, int dy, double x, double y) => Guard(h => NativeMethods.rf_wheel(h, dx, dy, x, y));

    public void KeyHid(int page, int usage, bool down) =>
        Guard(h => NativeMethods.rf_key_hid(h, page, usage, down ? 1 : 0));

    // Set-1 scan code (extended keys carry 0xE0 in the high byte), used by the
    // Android virtual keyboard and shortcut panels.
    public void KeyScan(int scan, bool down) =>
        Guard(h => NativeMethods.rf_key(h, scan, down ? 1 : 0));

    public void SetAccountTicket(byte[] ticket)
    {
        if (ticket.Length == 0)
            return;
        Guard(h => NativeMethods.rf_set_account_ticket(h, ticket, ticket.Length));
    }

    public void PostText(string text)
    {
        if (!string.IsNullOrEmpty(text))
            Guard(h => NativeMethods.rf_post_text(h, text));
    }

    public void ReleaseAll() => Guard(NativeMethods.rf_release_all);

    public void SetKeyboardCapture(bool enabled) =>
        Guard(h => NativeMethods.rf_set_keyboard_capture(h, enabled ? 1 : 0));

    public void SetRemoteCursorVisible(bool visible) =>
        Guard(h => NativeMethods.rf_set_remote_cursor_visible(h, visible ? 1 : 0));

    public void RequestKeyFrame() => Guard(NativeMethods.rf_request_key_frame);

    public bool CanSendSecureAttention => !_disposed && _handle != IntPtr.Zero &&
        NativeMethods.rf_can_send_secure_attention(_handle) != 0;

    public bool SendSecureAttention() => !_disposed && _handle != IntPtr.Zero &&
        NativeMethods.rf_send_secure_attention(_handle) != 0;

    public void NotifyNetworkChanged() => Guard(NativeMethods.rf_network_changed);

    public void SetConfig(int bitrateMbps, int fps, int codec = -1, int chroma = -1) =>
        Guard(h => NativeMethods.rf_set_config(h, bitrateMbps, fps, codec, chroma));

    public void SetClipboardSyncEnabled(bool enabled) =>
        Guard(h => NativeMethods.rf_set_clipboard_sync_enabled(h, enabled ? 1 : 0));

    public void SetFileTransferOnlyMode(bool enabled) =>
        Guard(h => NativeMethods.rf_set_file_transfer_only_mode(h, enabled ? 1 : 0));

    public uint EffectiveAllow => _disposed || _handle == IntPtr.Zero ? 0 : NativeMethods.rf_effective_allow(_handle);

    // Host encoder/capture ceilings from MediaInfo. False until the host has
    // answered SessionOpen. codecCaps/chromaCaps are kCodecCap* / kChromaCap*.
    public bool TryGetMediaInfo(out int codecCaps, out int chromaCaps, out int maxFps, out int maxBitrateMbps,
        out uint maxVideoKbps, out byte policyOptions)
    {
        maxVideoKbps = policyOptions = 0;
        codecCaps = chromaCaps = maxFps = maxBitrateMbps = 0;
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed || NativeMethods.rf_fill_media_info_v2(handle, _mediaInfo, _mediaInfo.Length) == 0)
            return false;
        codecCaps = (int)_mediaInfo[0];
        chromaCaps = (int)_mediaInfo[1];
        maxFps = (int)_mediaInfo[2];
        maxBitrateMbps = (int)_mediaInfo[3];
        maxVideoKbps = (uint)_mediaInfo[4];
        policyOptions = (byte)_mediaInfo[5];
        return true;
    }

    public void SendFile(string path)
    {
        if (!string.IsNullOrEmpty(path))
            Guard(h => NativeMethods.rf_send_file(h, path));
    }

    // Returns false when no upload is active.
    public bool TryGetFileProgress(out long done, out long total, out int queued)
    {
        done = total = 0;
        queued = 0;
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed || NativeMethods.rf_file_progress(handle, _fileCounters) == 0)
            return false;
        done = _fileCounters[0];
        total = _fileCounters[1];
        queued = (int)_fileCounters[2];
        return true;
    }

    // 0 = none, otherwise the native FileFail reason for the last upload.
    public int FileFailReason()
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return 0;
        return NativeMethods.rf_file_fail_reason(handle);
    }

    public string? CurrentFileName()
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return null;
        var p = NativeMethods.rf_current_file_name(handle);
        if (p == IntPtr.Zero)
            return null;
        try
        {
            var name = Marshal.PtrToStringUTF8(p);
            return string.IsNullOrEmpty(name) ? null : name;
        }
        finally
        {
            NativeMethods.rf_free_string(p);
        }
    }

    // ------------------------------------------------------------------
    // Remote file browser. Every call below queues work or reads a
    // snapshot, so the UI can call them straight from its poll timer.
    // ------------------------------------------------------------------

    // Buffers for the native path and name strings. The host protocol caps
    // paths at 4096 bytes and names at 512.
    private const int RemotePathBufferSize = 4096;
    private const int RemoteNameBufferSize = 1024;

    // Queues a listing of `path`; an empty path lists the host's root view.
    // Returns the request id, or 0 when the request could not be queued.
    public uint RequestDirectoryListing(string path)
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return 0;
        return NativeMethods.rf_request_dir_list(handle, path ?? string.Empty);
    }

    // Takes the next finished listing, or null while none is ready.
    public RemoteDirectoryListing? TryTakeDirectoryListing()
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return null;
        var path = new byte[RemotePathBufferSize];
        var count = NativeMethods.rf_dir_list_pop(handle, out var requestId, out var status, path, path.Length);
        if (count < 0)
            return null;
        var entries = new List<RemoteFileEntry>(count);
        var name = new byte[RemoteNameBufferSize];
        for (var i = 0; i < count; i++)
        {
            if (NativeMethods.rf_dir_list_entry(handle, i, name, name.Length, out var type, out var size, out var mtime) == 0)
                break;
            entries.Add(new RemoteFileEntry(DecodeUtf8(name), type, size, mtime));
        }
        return new RemoteDirectoryListing(requestId, status, DecodeUtf8(path), entries);
    }

    // The transfer table in start order; finished transfers stay until
    // ClearFinishedTransfers drops them.
    public IReadOnlyList<TransferSnapshot> GetTransfers()
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return Array.Empty<TransferSnapshot>();
        var count = NativeMethods.rf_transfer_count(handle);
        if (count <= 0)
            return Array.Empty<TransferSnapshot>();
        var transfers = new List<TransferSnapshot>(count);
        var name = new byte[RemoteNameBufferSize];
        var local = new byte[RemotePathBufferSize];
        var remote = new byte[RemotePathBufferSize];
        for (var i = 0; i < count; i++)
        {
            if (NativeMethods.rf_transfer_info(handle, i, out var info, name, name.Length, local, local.Length, remote,
                    remote.Length) == 0)
                continue;
            transfers.Add(new TransferSnapshot(info.Id, info.Download != 0, (TransferState)info.State, info.Fail,
                DecodeUtf8(name), DecodeUtf8(local), DecodeUtf8(remote), info.Size, info.Done));
        }
        return transfers;
    }

    // Queues an upload of `localPath` into the host directory `remoteDir`
    // (empty = the host's default receive directory). Returns the transfer
    // id, or 0 when it could not be queued.
    public uint StartUpload(string localPath, string remoteDir)
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed || string.IsNullOrEmpty(localPath))
            return 0;
        return NativeMethods.rf_start_upload(handle, localPath, remoteDir ?? string.Empty);
    }

    // Queues a download of the host file `remotePath` to `localPath`.
    // Returns the transfer id, or 0 when it could not be queued.
    public uint StartDownload(string remotePath, string localPath)
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed || string.IsNullOrEmpty(remotePath) || string.IsNullOrEmpty(localPath))
            return 0;
        return NativeMethods.rf_start_download(handle, remotePath, localPath);
    }

    public bool PauseTransfer(uint id)
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed || id == 0)
            return false;
        return NativeMethods.rf_pause_transfer(handle, id) != 0;
    }

    public bool ResumeTransfer(uint id)
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed || id == 0)
            return false;
        return NativeMethods.rf_resume_transfer(handle, id) != 0;
    }

    public bool CancelTransfer(uint id)
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed || id == 0)
            return false;
        return NativeMethods.rf_cancel_transfer(handle, id) != 0;
    }

    public void ClearFinishedTransfers()
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return;
        NativeMethods.rf_clear_finished_transfers(handle);
    }

    // Host-side file operations. Each returns a request id, or 0 when the
    // request could not be queued; the result arrives through
    // TryTakeFileOpResult.
    public uint RequestDelete(string path)
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed || string.IsNullOrEmpty(path))
            return 0;
        return NativeMethods.rf_request_delete(handle, path);
    }

    public uint RequestRename(string path, string newName)
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed || string.IsNullOrEmpty(path) || string.IsNullOrEmpty(newName))
            return 0;
        return NativeMethods.rf_request_rename(handle, path, newName);
    }

    public uint RequestMkdir(string path)
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed || string.IsNullOrEmpty(path))
            return 0;
        return NativeMethods.rf_request_mkdir(handle, path);
    }

    // Takes the next finished file operation result. Status is 0 for ok,
    // 1 denied, 2 not found, 3 not empty, 4 already exists, 5 failed.
    public bool TryTakeFileOpResult(out uint requestId, out int status)
    {
        requestId = 0;
        status = 0;
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return false;
        return NativeMethods.rf_fetch_file_op_result(handle, out requestId, out status) != 0;
    }

    public bool CanManageVirtualDisplay => !_disposed && _handle != IntPtr.Zero &&
        NativeMethods.rf_can_manage_virtual_display(_handle) != 0;

    public void SetVirtualDisplayWatchMode(bool watch)
    {
        if (!_disposed && _handle != IntPtr.Zero)
            NativeMethods.rf_set_virtual_display_watch_mode(_handle, watch ? 1 : 0);
    }

    public bool RequestVirtualDisplay(uint requestId, bool add) => !_disposed && _handle != IntPtr.Zero &&
        NativeMethods.rf_request_virtual_display(_handle, requestId, add ? 1 : 0) != 0;

    public bool TryFetchVirtualDisplayResult(out uint requestId, out int status, out bool active)
    {
        requestId = 0;
        status = 0;
        active = false;
        if (_disposed || _handle == IntPtr.Zero ||
            NativeMethods.rf_fetch_virtual_display_result(_handle, out requestId, out status, out var value) == 0)
            return false;
        active = value != 0;
        return true;
    }

    public bool CanManageMonitors => !_disposed && _handle != IntPtr.Zero &&
        NativeMethods.rf_can_manage_monitors(_handle) != 0;

    public bool RequestMonitorList(uint requestId)
    {
        var handle = _handle;
        return handle != IntPtr.Zero && !_disposed && requestId != 0 &&
            NativeMethods.rf_request_monitor_list(handle, requestId) != 0;
    }

    public RemoteMonitorListing? TryTakeMonitorList()
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return null;
        if (NativeMethods.rf_fetch_monitor_list(handle, out var requestId, out var status, out var count) == 0)
            return null;
        var names = new byte[RemoteNameBufferSize];
        count = Math.Clamp(count, 0, 16);
        var monitors = new List<RemoteMonitorEntry>(count);
        for (var i = 0; i < count; i++)
        {
            if (NativeMethods.rf_monitor_entry(handle, i, out var index, out var flags, out var width,
                    out var height, out var left, out var top, out var right, out var bottom, names, names.Length) == 0)
                break;
            monitors.Add(new RemoteMonitorEntry(index, flags, width, height, left, top, right, bottom,
                DecodeUtf8(names)));
        }
        return new RemoteMonitorListing(requestId, status, monitors);
    }

    public bool RequestMonitorSwitch(uint requestId, int monitorIndex)
    {
        var handle = _handle;
        return handle != IntPtr.Zero && !_disposed && requestId != 0 && monitorIndex >= 0 && monitorIndex <= 255 &&
            NativeMethods.rf_request_monitor_switch(handle, requestId, monitorIndex) != 0;
    }

    public bool CancelMonitorRequest(uint requestId)
    {
        var handle = _handle;
        return handle != IntPtr.Zero && !_disposed && requestId != 0 &&
            NativeMethods.rf_cancel_monitor_request(handle, requestId) != 0;
    }

    public bool TryTakeMonitorSwitchResult(out uint requestId, out int status)
    {
        requestId = 0;
        status = 0;
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return false;
        return NativeMethods.rf_fetch_monitor_switch_result(handle, out requestId, out status) != 0;
    }

    // Decodes a NUL-terminated UTF-8 buffer; invalid bytes become U+FFFD.
    private static string DecodeUtf8(byte[] buffer)
    {
        var length = Array.IndexOf(buffer, (byte)0);
        if (length < 0)
            length = buffer.Length;
        return length == 0 ? string.Empty : Encoding.UTF8.GetString(buffer, 0, length);
    }

    public int PostClipboard(ClipboardMode mode, byte[] data) => _handle == IntPtr.Zero || _disposed
        ? 0
        : NativeMethods.rf_post_clipboard(_handle, (int)mode, data, data.Length);

    public ClipboardUpdate? FetchClipboard()
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return null;
        var p = NativeMethods.rf_fetch_clipboard(handle, out var mode, out var size, out var clock);
        if (p == IntPtr.Zero)
            return null;
        try
        {
            var data = new byte[size];
            if (size > 0)
                Marshal.Copy(p, data, 0, size);
            return new((ClipboardMode)mode, data, clock);
        }
        finally
        {
            NativeMethods.rf_free_string(p);
        }
    }

    public void ReportClipboardResult(ulong clock, bool applied) =>
        Guard(h => NativeMethods.rf_report_clipboard_result(h, clock, applied ? 1 : 0));

    public int PostLocalClipboardFiles()
    {
        var handle = _handle;
        return handle == IntPtr.Zero || _disposed ? 0 : NativeMethods.rf_post_local_clipboard_files(handle);
    }

    public int ApplyClipboardFiles(ulong clock, byte[] data)
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed || data.Length == 0)
            return -1;
        return NativeMethods.rf_apply_clipboard_files(handle, clock, data, data.Length);
    }

    public void ClearClipboardFiles() => Guard(NativeMethods.rf_clear_clipboard_files);

    public int ApplyClipboardHtml(byte[] payload)
    {
        var handle = _handle;
        return handle == IntPtr.Zero || _disposed || payload.Length == 0
            ? -1
            : NativeMethods.rf_apply_clipboard_html(handle, payload, payload.Length);
    }

    private void Guard(Action<IntPtr> action)
    {
        var handle = _handle;
        if (handle == IntPtr.Zero || _disposed)
            return;
        action(handle);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        if (_lifecycle.Wait(2000))
        {
            try
            {
                if (_handle != IntPtr.Zero)
                {
                    NativeMethods.rf_stop(_handle);
                    NativeMethods.rf_destroy(_handle);
                }
            }
            finally
            {
                _handle = IntPtr.Zero;
                _lifecycle.Release();
            }
        }
        else
        {
            // The start is still resolving DNS; the process is going away.
            _handle = IntPtr.Zero;
        }
        _lifecycle.Dispose();
    }
}
