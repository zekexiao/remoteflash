namespace RemoteFlash.Native;

// Linux/X11 video surface: a child window of the NativeControlHost parent,
// created by the native library on its own X connection so the presenter can
// draw into it. Pass the returned id to SessionController.AttachDesktopWindow.
public static class X11VideoWindow
{
    public static IntPtr Create(IntPtr parent) =>
        (IntPtr)(nint)NativeMethods.rf_x11_create_video_window((nuint)(nint)parent);

    public static void Destroy(IntPtr window) =>
        NativeMethods.rf_x11_destroy_video_window((nuint)(nint)window);

    public static void MoveResize(IntPtr window, int x, int y, int width, int height) =>
        NativeMethods.rf_x11_move_resize_video_window((nuint)(nint)window, x, y, width, height);

    // Raises a top-level window past focus-stealing prevention.
    public static void Activate(IntPtr window) =>
        NativeMethods.rf_x11_activate_window((nuint)(nint)window);
}
