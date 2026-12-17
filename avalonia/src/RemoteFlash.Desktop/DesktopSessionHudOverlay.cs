
namespace RemoteFlash.Desktop;

// Desktop native video surfaces (HWND, NSView/CALayer, X11 child window) are
// composited above normal Avalonia controls in the same top-level window.
// Hosting SessionHudView in a small owned, borderless, transparent,
// click-through window keeps the FPS-monitor HUD floating above the remote
// picture without stealing focus or intercepting pointer input.
public sealed class DesktopSessionHudOverlay : ISessionHudOverlay
{
    private const int MarginDip = 12;
    private readonly OverlayWindow _window;
    private readonly SessionHudView _hudView;

    public DesktopSessionHudOverlay(Window owner)
    {
        _hudView = new SessionHudView { DataContext = SessionHudState.Empty };
        _window = new OverlayWindow(owner, _hudView, autoSize: true, Color.Parse("#0D1017"));
    }

    public void Update(SessionHudState state, bool visible, Rect videoScreenRect, double scaling)
    {
        if (_window.IsDisposed)
            return;
        if (!visible || videoScreenRect.Width < 1 || videoScreenRect.Height < 1)
        {
            _window.Hide();
            return;
        }
        _hudView.DataContext = state;
        if (!_window.EnsureVisible())
            return;
        var margin = (int)Math.Round(MarginDip * Math.Max(0.5, scaling));
        _window.SetPosition(new PixelPoint(
            (int)Math.Round(videoScreenRect.X) + margin,
            (int)Math.Round(videoScreenRect.Y) + margin));
    }

    public void Hide() => _window.Hide();

    public void Dispose() => _window.Dispose();
}
