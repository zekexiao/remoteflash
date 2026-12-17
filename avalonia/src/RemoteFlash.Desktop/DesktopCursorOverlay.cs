
namespace RemoteFlash.Desktop;

// Avalonia cannot draw above a native video surface (D3D11 child HWND or
// CoreAnimation layer). The desktop head therefore puts the remote pointer in a
// separate owner window: it tracks the video area, is click-through and does
// not activate, and renders the same CursorOverlay control as Android.
public sealed class DesktopCursorOverlay : ICursorOverlay
{
    private readonly OverlayWindow _window;
    private readonly CursorOverlay _overlay;

    public DesktopCursorOverlay(Window owner)
    {
        _overlay = new CursorOverlay { IsHitTestVisible = false };
        _window = new OverlayWindow(owner, _overlay, reapplyMacClickThrough: true);
    }

    public void Update(Point anchor, int shape, Rect screenRect, double scaling)
    {
        if (_window.IsDisposed)
            return;
        if (screenRect.Width < 1 || screenRect.Height < 1)
        {
            _window.Hide();
            return;
        }
        if (!_window.EnsureVisible())
            return;
        _window.SetPosition(new PixelPoint((int)Math.Round(screenRect.X), (int)Math.Round(screenRect.Y)));
        _window.SetSize(screenRect.Width / Math.Max(0.1, scaling), screenRect.Height / Math.Max(0.1, scaling));
        _overlay.Update(anchor, true, shape, new Rect(new Size(_window.Window.Width, _window.Window.Height)));
    }

    public void Hide() => _window.Hide();

    public void Dispose() => _window.Dispose();
}
