
namespace RemoteFlash.App;

// Platform heads register the control that owns the native video surface
// (a child HWND on Windows, a SurfaceView on Android). The shared SessionView
// only knows that the control fills its slot and that the session already
// received the native handle.
public static class VideoHostFactory
{
    public static Func<SessionController, Control>? Create { get; set; }
}
