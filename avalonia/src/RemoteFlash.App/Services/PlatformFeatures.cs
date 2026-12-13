using Avalonia;
using Avalonia.Controls;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App.Services;

// Small platform seams the shared UI needs. The Android head installs the
// immersive-mode handler; the desktop head lets Avalonia manage WindowState.
public static class PlatformFeatures
{
    public static Action<bool, Action>? SetSleepInhibition { get; set; }
    public static Action<bool>? Fullscreen { get; set; }
    public static Action? ShowSoftKeyboard { get; set; }
    public static Action? HideSoftKeyboard { get; set; }

    // The Windows desktop head hosts the remote pointer in a separate
    // click-through window: Avalonia controls cannot be drawn above the native
    // D3D11 video child HWND. Android keeps the in-tree CursorOverlay.
    public static Func<Window, ICursorOverlay>? CursorOverlayFactory { get; set; }

    // Desktop heads host the floating session HUD in an owned click-through
    // transparent window so it stays above the native video surface (HWND,
    // NSView, or X11 child window). Android renders the HUD in-tree.
    public static Func<Window, ISessionHudOverlay>? HudOverlayFactory { get; set; }

    public static bool IsAndroid => OperatingSystem.IsAndroid();

    public static void SetFullscreen(bool enabled) => Fullscreen?.Invoke(enabled);
}

public interface ICursorOverlay : IDisposable
{
    void Update(double x, double y, bool visible, int shape, int videoWidth, int videoHeight, Rect screenRect,
                double scaling);
    void Hide();
}

public interface ISessionHudOverlay : IDisposable
{
    void Update(SessionHudState state, bool visible, Rect videoScreenRect, double scaling);
    void Hide();
}
