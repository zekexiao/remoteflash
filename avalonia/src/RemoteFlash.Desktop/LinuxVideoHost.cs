using Avalonia;
using Avalonia.Controls;
using Avalonia.Platform;
using RemoteFlash.App.Controls;
using RemoteFlash.Native;

namespace RemoteFlash.Desktop;

// X11 counterpart of DesktopVideoHost. The native presenter draws into a
// child window that selects no input events, so pointer events propagate to
// Avalonia's window underneath and the shared SessionView forwards them. The
// remote pointer is composited by the native presenter (see
// LinuxCursorOverlay). Wayland sessions run this through XWayland.
public sealed class LinuxVideoHost : NativeControlHost, INativeVideoViewport, IDisposable
{
    private readonly SessionController _session;
    private bool _disposed;
    private IntPtr _videoWindow;
    private PixelRect _picture;

    public LinuxVideoHost(SessionController session)
    {
        _session = session;
        Focusable = false;
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var viewport = X11VideoWindow.Create(parent.Handle);
        if (viewport == IntPtr.Zero)
            return base.CreateNativeControlCore(parent);
        _videoWindow = X11VideoWindow.Create(viewport);
        if (_videoWindow == IntPtr.Zero)
        {
            X11VideoWindow.Destroy(viewport);
            return base.CreateNativeControlCore(parent);
        }
        ApplyPictureBounds();
        _session.AttachDesktopWindow(_videoWindow);
        return new PlatformHandle(viewport, "XID");
    }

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
            X11VideoWindow.MoveResize(_videoWindow, _picture.X, _picture.Y, _picture.Width, _picture.Height);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        _session.AttachDesktopWindow(IntPtr.Zero);
        if (_videoWindow != IntPtr.Zero)
        {
            _videoWindow = IntPtr.Zero;
            X11VideoWindow.Destroy(control.Handle);
        }
        else
            base.DestroyNativeControlCore(control);
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _session.AttachDesktopWindow(IntPtr.Zero);
    }
}
