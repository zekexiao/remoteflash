using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;

namespace RemoteFlash.Desktop;

// Owned borderless window shared by the desktop overlays that must sit above
// native video surfaces without stealing focus or intercepting pointer input.
internal sealed class OverlayWindow : IDisposable
{
    private const int GwlExStyle = -20;
    private const int GwlWndProc = -4;
    private const uint WmNcHitTest = 0x0084;
    private const uint WmMouseActivate = 0x0021;
    private const int HtTransparent = -1;
    private const int MaNoActivate = 3;
    private const long WsExTransparent = 0x00000020;
    private const long WsExToolWindow = 0x00000080;
    private const long WsExNoActivate = 0x08000000;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpFrameChanged = 0x0020;
    private const int XShapeSet = 0;
    private const int XShapeInput = 2;
    private const int XYxBanded = 3;

    private readonly Window _owner;
    private readonly Window _window;
    private readonly bool _reapplyMacClickThrough;
    private WindowProc? _wndProc;
    private IntPtr _handle;
    private IntPtr _previousWndProc;
    private bool _clickThroughReady;
    private bool _disposed;

    public OverlayWindow(Window owner, Control content, bool autoSize = false, Color? fallback = null,
        bool reapplyMacClickThrough = false)
    {
        _owner = owner;
        _reapplyMacClickThrough = reapplyMacClickThrough && OperatingSystem.IsMacOS();
        _window = new Window
        {
            Content = content,
            WindowDecorations = WindowDecorations.None,
            ShowInTaskbar = false,
            ShowActivated = false,
            CanResize = false,
            Topmost = false,
            Background = Brushes.Transparent,
            TransparencyLevelHint = [WindowTransparencyLevel.Transparent],
            WindowStartupLocation = WindowStartupLocation.Manual,
            IsHitTestVisible = false,
            Focusable = false,
        };
        if (autoSize)
        {
            _window.SizeToContent = SizeToContent.WidthAndHeight;
            if (fallback is { } color)
                _window.TransparencyBackgroundFallback = new SolidColorBrush(color);
        }
        else
        {
            _window.Width = 1;
            _window.Height = 1;
        }
        _window.Opened += (_, _) => ApplyClickThrough(_reapplyMacClickThrough);
        // The HWND exists as soon as the platform implementation is created, so
        // the click-through styles can be installed before the first Show.
        if (!_reapplyMacClickThrough)
            ApplyClickThrough();
    }

    public Window Window => _window;
    public bool IsVisible => !_disposed && _window.IsVisible;
    public bool IsDisposed => _disposed;

    public bool EnsureVisible()
    {
        if (_disposed)
            return false;
        if (!_reapplyMacClickThrough)
            ApplyClickThrough();
        if (!_window.IsVisible)
        {
            try
            {
                _window.Show(_owner);
            }
            catch (Exception)
            {
                return false;
            }
            ApplyClickThrough(_reapplyMacClickThrough);
        }
        else if (_reapplyMacClickThrough)
            ApplyClickThrough(true);
        return true;
    }

    public void SetPosition(PixelPoint position)
    {
        if (_window.Position != position)
            _window.Position = position;
    }

    public void SetSize(double width, double height)
    {
        _window.Width = Math.Max(1, width);
        _window.Height = Math.Max(1, height);
    }

    public void Hide()
    {
        if (!_disposed && _window.IsVisible)
            _window.Hide();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        // Restore the original window proc while the handle still exists;
        // closing the window tears down the HWND.
        if (OperatingSystem.IsWindows() && _previousWndProc != IntPtr.Zero)
        {
            SetWindowLongPtr(_handle, GwlWndProc, _previousWndProc);
            _previousWndProc = IntPtr.Zero;
            _wndProc = null;
        }
        try
        {
            _window.Close();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void ApplyClickThrough(bool forceMac = false)
    {
        if (_disposed)
            return;
        var handle = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
            return;
        if (handle != _handle)
        {
            _handle = handle;
            _previousWndProc = IntPtr.Zero;
            _wndProc = null;
            _clickThroughReady = false;
        }
        if (_clickThroughReady && !forceMac)
            return;
        if (OperatingSystem.IsWindows())
            ApplyWindowsClickThrough(handle);
        else if (OperatingSystem.IsMacOS())
            ApplyMacClickThrough(handle);
        else if (OperatingSystem.IsLinux())
            ApplyX11ClickThrough(handle);
    }

    private void ApplyWindowsClickThrough(IntPtr handle)
    {
        var style = GetWindowLongPtr(handle, GwlExStyle).ToInt64();
        var wanted = style | WsExTransparent | WsExToolWindow | WsExNoActivate;
        if (wanted != style)
            SetWindowLongPtr(handle, GwlExStyle, new IntPtr(wanted));
        // WS_EX_TRANSPARENT alone is not always enough for a layered window
        // that sits above the main window: report HTTRANSPARENT from the hit
        // test so every pointer message reaches Avalonia underneath.
        if (_previousWndProc == IntPtr.Zero)
        {
            _wndProc = WndProc;
            _previousWndProc =
                SetWindowLongPtr(handle, GwlWndProc, Marshal.GetFunctionPointerForDelegate(_wndProc));
            if (_previousWndProc == IntPtr.Zero)
            {
                // Could not subclass yet (for example while the HWND is being
                // recreated after a transparency change); try again later.
                _wndProc = null;
                return;
            }
        }
        SetWindowPos(handle, IntPtr.Zero, 0, 0, 0, 0,
                     SwpNoSize | SwpNoMove | SwpNoZOrder | SwpFrameChanged);
        _clickThroughReady = true;
    }

    private void ApplyMacClickThrough(IntPtr handle)
    {
        objc_msgSend_bool(handle, sel_registerName("setIgnoresMouseEvents:"), 1);
        objc_msgSend_bool(handle, sel_registerName("setHasShadow:"), 0);
        objc_msgSend_bool(handle, sel_registerName("setOpaque:"), 0);
        _clickThroughReady = true;
    }

    private void ApplyX11ClickThrough(IntPtr handle)
    {
        try
        {
            var display = XOpenDisplay(IntPtr.Zero);
            if (display == IntPtr.Zero)
                return;
            try
            {
                XShapeCombineRectangles(display, (nuint)handle, XShapeInput, 0, 0, IntPtr.Zero, 0, XShapeSet, XYxBanded);
                XFlush(display);
                _clickThroughReady = true;
            }
            finally
            {
                XCloseDisplay(display);
            }
        }
        catch (DllNotFoundException)
        {
            _clickThroughReady = true;
        }
        catch (EntryPointNotFoundException)
        {
            _clickThroughReady = true;
        }
    }

    private IntPtr WndProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam)
    {
        if (message == WmNcHitTest)
            return new IntPtr(HtTransparent);
        // Never take activation from the session window; a transient
        // foreground owner is what made clicks look dead (they were consumed
        // as activation clicks).
        if (message == WmMouseActivate)
            return new IntPtr(MaNoActivate);
        return CallWindowProc(_previousWndProc, hwnd, message, wParam, lParam);
    }

    private delegate IntPtr WindowProc(IntPtr hwnd, uint message, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProc(IntPtr previous, IntPtr hwnd, uint message, IntPtr wParam,
                                                IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr(IntPtr hwnd, int index);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr(IntPtr hwnd, int index, IntPtr value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y, int width, int height,
                                           uint flags);

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern IntPtr sel_registerName(string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_bool(IntPtr receiver, IntPtr selector, byte value);

    [DllImport("libX11.so.6")]
    private static extern IntPtr XOpenDisplay(IntPtr displayName);

    [DllImport("libX11.so.6")]
    private static extern int XFlush(IntPtr display);

    [DllImport("libX11.so.6")]
    private static extern int XCloseDisplay(IntPtr display);

    [DllImport("libXext.so.6")]
    private static extern void XShapeCombineRectangles(IntPtr display, nuint dest, int destKind,
                                                       int xOff, int yOff, IntPtr rectangles, int nRects,
                                                       int op, int ordering);
}
