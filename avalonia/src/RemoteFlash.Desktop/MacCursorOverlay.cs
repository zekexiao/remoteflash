using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using RemoteFlash.App.Controls;
using RemoteFlash.App.Services;

namespace RemoteFlash.Desktop;

// macOS counterpart of DesktopCursorOverlay. CALayer-backed video is composited
// above normal Avalonia controls, so the pointer lives in a small owned borderless
// window. The underlying NSWindow ignores mouse events and never becomes key.
public sealed class MacCursorOverlay : ICursorOverlay
{
    private static readonly IntPtr SetIgnoresMouseEvents = sel_registerName("setIgnoresMouseEvents:");
    private static readonly IntPtr SetHasShadow = sel_registerName("setHasShadow:");
    private static readonly IntPtr SetOpaque = sel_registerName("setOpaque:");

    private readonly Window _owner;
    private readonly Window _window;
    private readonly CursorOverlay _overlay;
    private IntPtr _handle;
    private bool _disposed;

    public MacCursorOverlay(Window owner)
    {
        _owner = owner;
        _overlay = new CursorOverlay { IsHitTestVisible = false };
        _window = new Window
        {
            Content = _overlay,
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
            Width = 1,
            Height = 1,
        };
        _window.Opened += (_, _) => ApplyWindowFlags();
    }

    public void Update(Point anchor, int shape, Rect screenRect, double scaling)
    {
        if (_disposed)
            return;
        if (screenRect.Width < 1 || screenRect.Height < 1)
        {
            Hide();
            return;
        }

        if (!_window.IsVisible)
        {
            try
            {
                _window.Show(_owner);
            }
            catch (Exception)
            {
                return;
            }
        }
        ApplyWindowFlags();
        _window.Position = new PixelPoint((int)Math.Round(screenRect.X), (int)Math.Round(screenRect.Y));
        _window.Width = Math.Max(1, screenRect.Width / Math.Max(0.1, scaling));
        _window.Height = Math.Max(1, screenRect.Height / Math.Max(0.1, scaling));
        _overlay.Update(anchor, true, shape, new Rect(new Size(_window.Width, _window.Height)));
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
        try
        {
            _window.Close();
        }
        catch (InvalidOperationException)
        {
        }
    }

    private void ApplyWindowFlags()
    {
        if (_disposed)
            return;
        var handle = _window.TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (handle == IntPtr.Zero)
            return;
        _handle = handle;
        objc_msgSend_bool(_handle, SetIgnoresMouseEvents, 1);
        objc_msgSend_bool(_handle, SetHasShadow, 0);
        objc_msgSend_bool(_handle, SetOpaque, 0);
    }

    [DllImport("/usr/lib/libobjc.A.dylib")]
    private static extern IntPtr sel_registerName(string name);

    [DllImport("/usr/lib/libobjc.A.dylib", EntryPoint = "objc_msgSend")]
    private static extern void objc_msgSend_bool(IntPtr receiver, IntPtr selector, byte value);
}
