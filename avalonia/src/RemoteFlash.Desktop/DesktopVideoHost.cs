using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using RemoteFlash.App.Controls;
using RemoteFlash.Native;

namespace RemoteFlash.Desktop;

// Hosts the native D3D11 swap chain in a child HWND. The window is created
// transparent to hit testing (HTTRANSPARENT), so mouse and keyboard stay with
// Avalonia and the shared SessionView forwards them to the session.
public sealed class DesktopVideoHost : NativeControlHost, INativeVideoViewport, IDisposable
{
    private const int WsChild = 0x40000000;
    private const int WsVisible = 0x10000000;
    private const int WsClipChildren = 0x02000000;
    private const int WsClipSiblings = 0x04000000;
    private const int WsExTransparent = 0x00000020;
    private const int WsExNoActivate = 0x08000000;
    private const int WmNcHitTest = 0x0084;
    private const int HtTransparent = -1;
    private const int GwlWndProc = -4;
    private const int GwlStyle = -16;
    private const int GwlExStyle = -20;

    private readonly SessionController _session;
    private IntPtr _videoWindow;
    private PixelRect _picture;
    private WndProcDelegate? _wndProc;
    private IntPtr _previousWndProc;
    // Avalonia's NativeControlHost does not parent the control HWND directly to
    // the top level: it inserts an intermediate holder window. That holder is a
    // plain child window with DefWindowProc, so unlike the video window it is
    // not hit-test transparent and swallows every pointer move and click over
    // the picture (the wheel still works because Windows delivers it to the
    // focused top level). Subclass the holder as well.
    private WndProcDelegate? _holderWndProc;
    private IntPtr _holderHandle;
    private IntPtr _holderPreviousWndProc;
    private bool _disposed;
    // A detached NativeControlHost is destroyed on a later dispatcher pass.
    // When the view has already attached a new host to the same session, that
    // stale destruction must not clear the new native window/renderer.
    private bool _sessionAttached;

    public DesktopVideoHost(SessionController session)
    {
        _session = session;
        Focusable = false;
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (!OperatingSystem.IsWindows())
            throw new PlatformNotSupportedException("The desktop video host requires Win32");

        var viewport = CreateVideoWindow(parent.Handle);
        if (viewport == IntPtr.Zero)
            throw new InvalidOperationException("CreateWindowEx failed for the video viewport");
        var hwnd = CreateVideoWindow(viewport);
        if (hwnd == IntPtr.Zero)
        {
            DestroyWindow(viewport);
            throw new InvalidOperationException("CreateWindowEx failed for the video surface");
        }
        EnableWindow(viewport, false);
        _videoWindow = hwnd;
        ApplyPictureBounds();

        // A disabled window (and its children) is skipped when the system picks
        // the window that owns a mouse, touch or pointer contact, so every
        // input message falls through to the Avalonia top level. HTTRANSPARENT
        // and WS_EX_TRANSPARENT alone only cover the same-thread mouse path and
        // do not catch WM_POINTER contacts; disabling the surface is the
        // documented opt-out that covers all of them.
        EnableWindow(hwnd, false);

        _wndProc = WndProc;
        _previousWndProc = SetWindowLongPtr(hwnd, GwlWndProc, Marshal.GetFunctionPointerForDelegate(_wndProc));
        // Only subclass the holder Avalonia created. The parent can be the top
        // level on some platforms/versions, and making that click-through would
        // disable the whole UI.
        if ((GetWindowLongPtr(parent.Handle, GwlStyle).ToInt64() & WsChild) != 0)
        {
            _holderHandle = parent.Handle;
            var exStyle = GetWindowLongPtr(_holderHandle, GwlExStyle).ToInt64();
            SetWindowLongPtr(_holderHandle, GwlExStyle, new IntPtr(exStyle | WsExTransparent));
            EnableWindow(_holderHandle, false);
            _holderWndProc = HolderWndProc;
            _holderPreviousWndProc = SetWindowLongPtr(
                _holderHandle, GwlWndProc, Marshal.GetFunctionPointerForDelegate(_holderWndProc));
        }
        _session.AttachDesktopWindow(hwnd);
        _sessionAttached = true;
        return new PlatformHandle(viewport, "HWND");
    }

    private void DetachSession()
    {
        if (!_sessionAttached)
            return;
        _sessionAttached = false;
        _session.AttachDesktopWindow(IntPtr.Zero);
    }

    private static IntPtr CreateVideoWindow(IntPtr parent) => CreateWindowEx(
            WsExTransparent | WsExNoActivate,
            "STATIC",
            null,
            WsChild | WsVisible | WsClipChildren | WsClipSiblings,
            0, 0, 1, 1,
            parent,
            IntPtr.Zero,
            GetModuleHandle(null),
            IntPtr.Zero);

    public void SetPictureBounds(PixelRect picture, double scaling)
    {
        if (_picture == picture)
            return;
        _picture = picture;
        ApplyPictureBounds();
    }

    private void ApplyPictureBounds()
    {
        if (_videoWindow != IntPtr.Zero && _picture.Width > 0 && _picture.Height > 0)
            MoveWindow(_videoWindow, _picture.X, _picture.Y, _picture.Width, _picture.Height, true);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        DetachSession();
        if (_holderPreviousWndProc != IntPtr.Zero)
        {
            SetWindowLongPtr(_holderHandle, GwlWndProc, _holderPreviousWndProc);
            _holderPreviousWndProc = IntPtr.Zero;
            _holderHandle = IntPtr.Zero;
            _holderWndProc = null;
        }
        if (_previousWndProc != IntPtr.Zero)
        {
            SetWindowLongPtr(_videoWindow, GwlWndProc, _previousWndProc);
            _previousWndProc = IntPtr.Zero;
        }
        DestroyWindow(control.Handle);
        _videoWindow = IntPtr.Zero;
        _wndProc = null;
    }

    private IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        // Let Avalonia's top level handle every pointer event over the video.
        if (message == WmNcHitTest)
            return new IntPtr(HtTransparent);
        return CallWindowProc(_previousWndProc, hwnd, message, wParam, lParam);
    }

    private IntPtr HolderWndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        // The holder wraps the video window; hit testing has to pass through it
        // to reach the Avalonia top level underneath.
        if (message == WmNcHitTest)
            return new IntPtr(HtTransparent);
        return CallWindowProc(_holderPreviousWndProc, hwnd, message, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        DetachSession();
    }

    private delegate IntPtr WndProcDelegate(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr CreateWindowEx(
        int exStyle, string className, string? windowName, int style,
        int x, int y, int width, int height,
        IntPtr parent, IntPtr menu, IntPtr instance, IntPtr param);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveWindow(IntPtr hwnd, int x, int y, int width, int height, bool repaint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnableWindow(IntPtr hwnd, [MarshalAs(UnmanagedType.Bool)] bool enable);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr previous, IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr GetModuleHandle(string? moduleName);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);
}
