using Avalonia;
using Avalonia.Controls;
using RemoteFlash.App.ViewModels;
using RemoteFlash.Native;

namespace RemoteFlash.App.Services;

// Small platform seams the shared UI needs. The Android head installs the
// immersive-mode handler; the desktop head lets Avalonia manage WindowState.
public static class PlatformFeatures
{
    public static Action<bool, Action>? SetSleepInhibition { get; set; }
    public static Action<bool>? Fullscreen { get; set; }
    public static Action? ShowSoftKeyboard { get; set; }
    public static Action? HideSoftKeyboard { get; set; }
    // Android installs this bridge to capture final IME commits directly from
    // a native InputConnection; heads that leave it null keep the Avalonia
    // TextBox IME path. The callback receives ordered host input tokens: final
    // text plus '\b', '\n' and '\t'.
    public static ImeInputBridge? ImeInput { get; set; }
    // Android opens its document picker for a QR image; desktop falls back to
    // Avalonia's StorageProvider when this hook is null.
    public static Func<Task<byte[]?>>? PickQrImage { get; set; }

    // Android supplies image/rich-text clipboard access here; both hooks are
    // only invoked from explicit user actions (Android never polls).
    public static Func<Task<ClipboardUpdate?>>? ReadClipboard { get; set; }
    public static Func<ClipboardUpdate, Task<bool>>? ApplyClipboard { get; set; }

    // The Windows desktop head hosts the remote pointer in a separate
    // click-through window: Avalonia controls cannot be drawn above the native
    // D3D11 video child HWND. Android keeps the in-tree CursorOverlay.
    public static Func<Window, ICursorOverlay>? CursorOverlayFactory { get; set; }

    // Desktop heads host the floating session HUD in an owned click-through
    // transparent window so it stays above the native video surface (HWND,
    // NSView, or X11 child window). Android renders the HUD in-tree.
    public static Func<Window, ISessionHudOverlay>? HudOverlayFactory { get; set; }

    public static bool IsAndroid => OperatingSystem.IsAndroid();

    // Windows head opens restricted service logs through its elevated
    // one-shot read-only viewer. Other heads leave this null so readable
    // logs keep the platform launcher path and denied logs report the
    // existing permission error.
    public static Func<Task<ServiceDiagnosticLogOpenResult>>? OpenServiceDiagnosticLog { get; set; }

    public static void SetFullscreen(bool enabled) => Fullscreen?.Invoke(enabled);
}

public interface ImeInputBridge
{
    // dismissed is invoked when the native IME loses its hidden view or the
    // system hides the keyboard (for example Back); the owner must then clear
    // its IME state and restore video focus.
    void Start(Action<string> send, Action dismissed);
    void Stop();
}

public enum ServiceDiagnosticLogOpenResult
{
    Completed,
    Canceled,
    NotFound,
    CannotOpen,
    Failed,
}

public interface ICursorOverlay : IDisposable
{
    void Update(Point anchor, int shape, Rect screenRect, double scaling);
    void Hide();
}

public interface ISessionHudOverlay : IDisposable
{
    void Update(SessionHudState state, bool visible, Rect videoScreenRect, double scaling);
    void Hide();
}
