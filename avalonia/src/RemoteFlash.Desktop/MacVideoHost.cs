using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using RemoteFlash.App.Controls;
using RemoteFlash.Native;

namespace RemoteFlash.Desktop;

// Hosts the CoreAnimation video layer in an NSView supplied by Avalonia's
// NativeControlHost attachment. The native view overrides hit-testing to pass
// every click through, so mouse and keyboard stay with the shared SessionView.
public sealed class MacVideoHost : NativeControlHost, INativeVideoViewport, IDisposable
{
    private readonly SessionController _session;
    private bool _disposed;
    // A detached NativeControlHost is destroyed on a later dispatcher pass.
    // When the view has already attached a new host to the same session, that
    // stale destruction must not clear the new native view/renderer.
    private bool _sessionAttached;
    private IntPtr _view;
    private PixelRect _picture;
    private double _scaling = 1;

    public MacVideoHost(SessionController session)
    {
        _session = session;
        Focusable = false;
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (!OperatingSystem.IsMacOS())
            throw new PlatformNotSupportedException("The macOS video host requires AppKit");
        var view = rf_mac_create_video_view(parent.Handle);
        if (view == IntPtr.Zero)
            throw new InvalidOperationException("rf_mac_create_video_view failed");
        _view = view;
        ApplyPictureBounds();
        _session.AttachDesktopWindow(view);
        _sessionAttached = true;
        return new PlatformHandle(view, "NSView");
    }

    private void DetachSession()
    {
        if (!_sessionAttached)
            return;
        _sessionAttached = false;
        _session.AttachDesktopWindow(IntPtr.Zero);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        DetachSession();
        _view = IntPtr.Zero;
        rf_mac_destroy_video_view(control.Handle);
    }

    public void SetPictureBounds(PixelRect picture, double scaling)
    {
        if ((_picture, _scaling) == (picture, scaling))
            return;
        (_picture, _scaling) = (picture, scaling);
        ApplyPictureBounds();
    }

    private void ApplyPictureBounds()
    {
        if (_view != IntPtr.Zero && _picture.Width > 0 && _picture.Height > 0)
            rf_mac_set_video_rect(_view, _picture.X / _scaling, _picture.Y / _scaling,
                _picture.Width / _scaling, _picture.Height / _scaling);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        DetachSession();
    }

    [DllImport("remoteflash_ffi")]
    private static extern IntPtr rf_mac_create_video_view(IntPtr parent);

    [DllImport("remoteflash_ffi")]
    private static extern void rf_mac_destroy_video_view(IntPtr view);

    [DllImport("remoteflash_ffi")]
    private static extern void rf_mac_set_video_rect(IntPtr view, double x, double y, double width, double height);
}
