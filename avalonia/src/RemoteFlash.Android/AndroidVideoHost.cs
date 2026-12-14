using Android.Graphics;
using Android.Views;
using Avalonia.Android;
using Avalonia.Controls;
using Avalonia.Platform;
using Avalonia.VisualTree;
using RemoteFlash.Native;

namespace RemoteFlash.Android;

// Hosts the MediaCodec output surface. Avalonia's Android backend adds this
// SurfaceView as a sibling of its own rendering surface; MainActivity puts that
// surface on the media-overlay layer so the picture stays behind the shared
// Avalonia UI chrome instead of covering it.
public sealed class AndroidVideoHost : NativeControlHost, IDisposable
{
    private readonly SessionController _session;
    private readonly SurfaceCallback _callback;
    private SurfaceView? _view;
    private Rect? _clip;
    private bool _disposed;

    public AndroidVideoHost(SessionController session)
    {
        _session = session;
        _callback = new SurfaceCallback(this);
        Focusable = false;
        LayoutUpdated += (_, _) => UpdateClip();
    }

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        if (parent is not AndroidViewControlHandle host || host.View.Context is not { } context)
            throw new InvalidOperationException("Avalonia Android host view was not provided");

        var view = new SurfaceView(context)
        {
            Focusable = false,
            Clickable = false,
            FocusableInTouchMode = false,
        };
        view.SetZOrderMediaOverlay(false);
        view.Holder?.AddCallback(_callback);
        _view = view;
        return new AndroidViewControlHandle(view);
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        Detach();
        _view?.Holder?.RemoveCallback(_callback);
        base.DestroyNativeControlCore(control);
        _view = null;
    }

    // A SurfaceView is not clipped by Avalonia's layout, so when the picture
    // is panned past its viewport (virtual mouse) clip it to the visible part
    // of its clipping ancestors instead of letting it show behind the system
    // bars.
    private void UpdateClip()
    {
        if (_view is null)
            return;
        var whole = new Avalonia.Rect(Bounds.Size);
        var visible = whole;
        for (var parent = this.GetVisualParent(); parent is not null; parent = parent.GetVisualParent())
        {
            if (parent.ClipToBounds && Avalonia.VisualExtensions.TranslatePoint(parent, new Avalonia.Point(), this) is { } origin)
                visible = visible.Intersect(new Avalonia.Rect(origin, parent.Bounds.Size));
        }
        Rect? clip = null;
        if (visible != whole)
        {
            var scale = TopLevel.GetTopLevel(this)?.RenderScaling ?? 1;
            clip = new Rect((int)Math.Floor(visible.X * scale), (int)Math.Floor(visible.Y * scale),
                (int)Math.Ceiling(visible.Right * scale), (int)Math.Ceiling(visible.Bottom * scale));
        }
        if (Equals(_clip, clip))
            return;
        _clip = clip;
        _view.ClipBounds = clip;
    }

    private void Attach(ISurfaceHolder holder)
    {
        var surface = holder.Surface;
        // JNIEnv is valid on this (UI) thread; the native side converts the
        // Surface to its own ANativeWindow reference.
        _session.AttachAndroidSurface(global::Android.Runtime.JNIEnv.Handle, surface?.Handle ?? IntPtr.Zero);
    }

    private void Detach() => _session.AttachAndroidSurface(IntPtr.Zero, IntPtr.Zero);

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        Detach();
    }

    private sealed class SurfaceCallback : Java.Lang.Object, ISurfaceHolderCallback
    {
        private readonly AndroidVideoHost _owner;

        public SurfaceCallback(AndroidVideoHost owner) => _owner = owner;

        public void SurfaceCreated(ISurfaceHolder holder) => _owner.Attach(holder);

        public void SurfaceChanged(ISurfaceHolder holder, Format format, int width, int height)
        {
        }

        public void SurfaceDestroyed(ISurfaceHolder holder) => _owner.Detach();
    }
}
