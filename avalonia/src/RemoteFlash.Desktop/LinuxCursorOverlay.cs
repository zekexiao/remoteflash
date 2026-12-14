using Avalonia;
using RemoteFlash.App.Services;

namespace RemoteFlash.Desktop;

// On X11 the native presenter composites the remote pointer into the video
// window itself: a transparent overlay window needs a compositing manager,
// which many X11 desktops do not run. Installing this no-op overlay keeps the
// in-tree CursorOverlay (hidden under the native window anyway) switched off.
public sealed class LinuxCursorOverlay : ICursorOverlay
{
    public void Update(Point anchor, int shape, Rect screenRect, double scaling)
    {
    }

    public void Hide()
    {
    }

    public void Dispose()
    {
    }
}
