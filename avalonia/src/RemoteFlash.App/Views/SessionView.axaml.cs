using System.Collections;
using System.ComponentModel;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Avalonia.VisualTree;
using RemoteFlash.App.Controls;
using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;
using RemoteFlash.Native;

namespace RemoteFlash.App.Views;

public partial class SessionView : UserControl
{
    private const int ClipboardPngMaxBytes = 16 * 1024 * 1024;
    private readonly HashSet<int> _heldUsages = new();
    private readonly Dictionary<StandardCursorType, Cursor> _pointerCursors = new();
    private readonly DispatcherTimer _clipboardTimer = new() { Interval = TimeSpan.FromMilliseconds(500) };
    private readonly DispatcherTimer _imeTimer = new() { Interval = TimeSpan.FromMilliseconds(140) };
    private Window? _window;
    private bool _windowActive;
    private bool _keyboardCapture;
    private bool _clipboardBusy;
    private bool _wasInSession;
    private bool _imeOn;
    private bool _fullScreen;
    private bool _chromeHidden;
    private bool _transparencyApplied;
    private static readonly IBrush SessionMaskBrush = new Avalonia.Media.Immutable.ImmutableSolidColorBrush(Color.Parse("#0B0B0C"));
    private readonly ClipboardEchoFilter _clipboardEcho = new();
    private readonly AndroidKeyInputFilter _keyInputFilter = new();
    private string _typedSoFar = "";
    private string _pendingImeText = "";
    private bool _suppressIme;
    private readonly ImeInputSession _imeInput = new();
    private Func<SessionController, Control>? _pendingVideo;
    private ICursorOverlay? _cursorOverlay;
    private ISessionHudOverlay? _hudOverlay;
    private MenuFlyout? _qualityMenu;
    private MenuFlyout? _moreMenu;
    private TopLevel? _topLevel;
    private Border? _transparencyFallback;
    private readonly VirtualMouse _virtualMouse;
    private bool _virtualMouseOn;
    private Vector _videoPan;

    public SessionView()
    {
        InitializeComponent();
        _virtualMouse = new VirtualMouse(new SessionMouseSink(this));
        _virtualMouse.PositionChanged += UpdateVirtualCursor;
        VirtualMousePanel.Mouse = _virtualMouse;
        VirtualMousePanel.PanChanged += () =>
        {
            if (VirtualMousePanel.IsVisible)
                SetVideoPan(VirtualMousePanel.Pan);
        };
        _clipboardTimer.Tick += OnClipboardTick;
        _imeTimer.Tick += (_, _) => FlushIme();
    }

    private SessionViewModel? Vm => DataContext as SessionViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        // Android composites the picture behind Avalonia's rendering surface,
        // so anything opaque painted here would hide it. Avalonia's white
        // transparency fallback covers the whole top level whenever the
        // platform reports no window transparency (always on Android); the
        // session page and the video row have their own backgrounds. The
        // desktop video is a child window over the page and keeps them.
        if (OperatingSystem.IsAndroid() && TopLevel.GetTopLevel(this) is { } topLevel)
        {
            _topLevel = topLevel;
            topLevel.BackRequested += OnBackRequested;
            _transparencyFallback = topLevel.GetVisualDescendants().OfType<Border>()
                .FirstOrDefault(border => border.Name == "PART_TransparencyFallback");
            SessionPage.Background = Brushes.Transparent;
            VideoArea.Background = Brushes.Transparent;
        }
        UpdateSessionTransparency();
        // The view instance can outlive a session (Android recreates it), so
        // start every session with the chrome in its default state.
        CloseMenus();
        SetChromeHidden(false);
        _window = TopLevel.GetTopLevel(this) as Window;
        if (_window is not null)
        {
            _window.Deactivated += OnWindowDeactivated;
            _window.Activated += OnWindowActivated;
            _window.PropertyChanged += OnWindowPropertyChanged;
            _window.PositionChanged += OnWindowPositionChanged;
            _windowActive = _window.IsActive;
            if (PlatformFeatures.CursorOverlayFactory is { } createOverlay)
            {
                _cursorOverlay = createOverlay(_window);
                RemoteCursor.IsVisible = false;
                Dispatcher.UIThread.Post(UpdateCursor, DispatcherPriority.Loaded);
            }
            if (PlatformFeatures.HudOverlayFactory is { } createHud)
            {
                _hudOverlay = createHud(_window);
                Dispatcher.UIThread.Post(UpdateHud, DispatcherPriority.Loaded);
            }
        }
        if (Vm is { } model)
        {
            model.PropertyChanged += OnViewModelPropertyChanged;
            model.Main.PropertyChanged += OnMainPropertyChanged;
            model.SendFileRequested += OnSendFileRequested;
            RequestVideoHost();
            // A view re-hosted into a detached window starts unfocused; give the
            // picture initial focus so keyboard capture works without a click.
            if (model.IsPresented && !model.WatchMode)
                Dispatcher.UIThread.Post(() => VideoArea.Focus(), DispatcherPriority.Loaded);
            // While detached the chrome title doubles as the drag handle that
            // drops the session back onto the main window's tab strip.
            if (model.IsDetached)
            {
                SessionDragTab.Cursor = new Cursor(StandardCursorType.SizeAll);
                ToolTip.SetTip(SessionDragTab, Strings.DockByDraggingTitle);
            }
        }
        if (TopLevel.GetTopLevel(this) is { } root)
            root.ScalingChanged += OnVideoScalingChanged;
        VideoViewport.GeometryChanged += OnVideoGeometryChanged;
        VideoArea.SizeChanged += OnVideoAreaSizeChanged;
        VideoArea.LayoutUpdated += OnVideoAreaLayoutUpdated;
        UpdateVideoViewport();
        UpdateHud();
        // Android reads and writes the clipboard only from the explicit
        // buttons; a background poll would upload the phone clipboard without
        // the user asking and raise the system privacy toast on every tick.
        if (!OperatingSystem.IsAndroid())
            _clipboardTimer.Start();
    }

    // The native video surface is created only once the session is connected.
    // Until then the page is pure Avalonia, so the connecting state and the
    // first-contact fingerprint prompt are visible instead of being covered by
    // the child HWND (Windows) or SurfaceView (Android) that owns the picture.
    private void RequestVideoHost()
    {
        if (VideoSlot.Content is not null ||
            Vm is not { InSession: true, SessionConnected: true, PromptVisible: false } ||
            VideoHostFactory.Create is not { } create)
            return;
        // Creating the native child window during the first layout pass can
        // run before the top-level HWND exists (notably for headless
        // auto-connect). Defer until the window has been shown.
        _pendingVideo = create;
        Dispatcher.UIThread.Post(CreateVideoHost, DispatcherPriority.Loaded);
    }

    private void CreateVideoHost()
    {
        var create = _pendingVideo;
        _pendingVideo = null;
        if (create is null || VideoSlot.Content is not null ||
            Vm is not { InSession: true, SessionConnected: true, PromptVisible: false } vm)
            return;
        VideoSlot.Content = create(vm.Session);
        VideoViewport.InvalidateArrange();
        UpdateVideoHostVisibility();
        UpdateHud();
        // A fresh decoder has no reference frame yet; ask the host for one
        // instead of waiting for its periodic key frame.
        vm.Session.RequestKeyFrame();
    }

    // Avalonia draws the in-app sheets (disconnect confirmation, fingerprint
    // prompt) and the main-window close confirmation in its own surface, and a
    // native video child window is always composited above that surface. While
    // one of them is up the picture would hide it and swallow its input, so the
    // session looked impossible to leave. Hiding the native host moves it
    // offscreen for as long as the prompt is visible and leaves the decoder
    // attached.
    private void UpdateVideoHostVisibility()
    {
        if (VideoSlot.Content is not Control host)
            return;
        host.IsVisible = Vm is not { } vm || (vm.IsPresented && !vm.PromptVisible &&
            (vm.IsDetached || (!vm.Main.SheetVisible && !vm.Main.ExitConfirmationVisible)));
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        KeyboardPanel.CancelCombo();
        if (_fullScreen)
        {
            _fullScreen = false;
            PlatformFeatures.SetFullscreen(false);
        }
        CloseMenus();
        SetChromeHidden(false);
        PlatformFeatures.HideSoftKeyboard?.Invoke();
        _clipboardTimer.Stop();
        _imeTimer.Stop();
        SetKeyboardCapture(false);
        if (_window is not null)
        {
            _window.Deactivated -= OnWindowDeactivated;
            _window.Activated -= OnWindowActivated;
            _window.PropertyChanged -= OnWindowPropertyChanged;
            _window.PositionChanged -= OnWindowPositionChanged;
        }
        _cursorOverlay?.Dispose();
        _cursorOverlay = null;
        VideoArea.Cursor = null;
        foreach (var cursor in _pointerCursors.Values)
            cursor.Dispose();
        _pointerCursors.Clear();
        _hudOverlay?.Dispose();
        _hudOverlay = null;
        RemoteCursor.IsVisible = true;
        if (Vm is { } model)
        {
            model.PropertyChanged -= OnViewModelPropertyChanged;
            model.Main.PropertyChanged -= OnMainPropertyChanged;
            model.SendFileRequested -= OnSendFileRequested;
        }
        if ((_topLevel ?? _window) is { } root)
            root.ScalingChanged -= OnVideoScalingChanged;
        VideoViewport.GeometryChanged -= OnVideoGeometryChanged;
        VideoArea.SizeChanged -= OnVideoAreaSizeChanged;
        VideoArea.LayoutUpdated -= OnVideoAreaLayoutUpdated;
        _window = null;
        if (_topLevel is not null)
            _topLevel.BackRequested -= OnBackRequested;
        _topLevel = null;
        _transparencyFallback = null;
        ClearVideoHost();
        _heldUsages.Clear();
        _keyInputFilter.Reset();
        CloseIme();
        base.OnDetachedFromVisualTree(e);
    }

    private void ClearVideoHost()
    {
        _pendingVideo = null;
        if (VideoSlot.Content is IDisposable disposable)
            disposable.Dispose();
        VideoSlot.Content = null;
        UpdateHud();
    }

    private void OnMainPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is not (nameof(MainViewModel.SheetVisible) or
            nameof(MainViewModel.ExitConfirmationVisible)))
            return;
        // The main-window close confirmation covers a session that stays in
        // this window; a detached picture is not covered and keeps its input.
        if (e.PropertyName == nameof(MainViewModel.ExitConfirmationVisible) &&
            Vm is { IsDetached: false } vm && vm.Main.ExitConfirmationVisible && VideoArea.IsFocused)
            ReleaseRemoteInput();
        RequestVideoHost();
        UpdateVideoHostVisibility();
        UpdateKeyboardCapture();
        UpdateCursor();
        UpdateHud();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SessionViewModel.EffectivePermissions) or nameof(SessionViewModel.HostLimits)
            or nameof(SessionViewModel.CanSendSecureAttention))
        {
            CloseMenus();
            UpdateKeyboardCapture();
            if (Vm is { CanUseIme: false } && _imeOn) CloseIme();
            if (Vm is { CanUseKeyboard: false }) HideKeyboardPanel();
            if (Vm is { CanUsePointer: false }) SetVirtualMouse(false);
        }
        if (e.PropertyName is nameof(SessionViewModel.SessionConnected) or nameof(SessionViewModel.PromptVisible))
        {
            RequestVideoHost();
            UpdateVideoHostVisibility();
            UpdateKeyboardCapture();
            UpdateCursor();
            UpdateHud();
            return;
        }
        if (e.PropertyName == nameof(SessionViewModel.IsActiveTab))
        {
            OnActiveTabChanged();
            return;
        }
        if (e.PropertyName == nameof(SessionViewModel.IsDetached))
        {
            // The chrome title is the drag-back handle only while detached.
            var detached = Vm?.IsDetached == true;
            SessionDragTab.Cursor = detached ? new Cursor(StandardCursorType.SizeAll) : null;
            ToolTip.SetTip(SessionDragTab, detached ? Strings.DockByDraggingTitle : null);
            return;
        }
        if (e.PropertyName == nameof(SessionViewModel.WatchMode))
        {
            // Leaving watch mode should put the keyboard and pointer back on the
            // picture; entering it must drop anything currently held on the host.
            if (Vm is { WatchMode: true })
            {
                _heldUsages.Clear();
                _keyInputFilter.Reset();
                CloseIme();
                CloseMenus();
                HideKeyboardPanel();
                SetVirtualMouse(false);
                SetKeyboardCapture(false);
            }
            else
            {
                VideoArea.Focus();
            }
            UpdateCursor();
            return;
        }
        if (e.PropertyName == nameof(SessionViewModel.InSession))
        {
            UpdateSessionTransparency();
            UpdateKeyboardCapture();
            if (Vm is { InSession: false })
            {
                if (_imeOn)
                    CloseIme();
                CloseMenus();
                SetVirtualMouse(false);
                KeyboardPanel.CancelCombo();
                ClearVideoHost();
            }
            UpdateHud();
            return;
        }
        if (e.PropertyName is nameof(SessionViewModel.HudState) or nameof(SessionViewModel.ShowHud))
        {
            UpdateHud();
            return;
        }
        if (e.PropertyName is nameof(SessionViewModel.ActualSize) or
            nameof(SessionViewModel.VideoWidth) or nameof(SessionViewModel.VideoHeight))
            UpdateVideoViewport();
        if (e.PropertyName == nameof(SessionViewModel.ActualSize) && OperatingSystem.IsWindows() && Vm is { } vm)
            Dispatcher.UIThread.Post(vm.Session.RequestKeyFrame, DispatcherPriority.Loaded);
        if (e.PropertyName is nameof(SessionViewModel.ShowRemoteCursor) or nameof(SessionViewModel.RemotePointer))
            UpdateCursor();
    }

    // Every running session keeps its view attached; switching tabs only moves
    // the keyboard, overlays and native picture to the selected one.
    private void OnActiveTabChanged()
    {
        UpdateSessionTransparency();
        UpdateVideoHostVisibility();
        if (Vm is not { IsPresented: true } vm)
        {
            if (_fullScreen)
            {
                _fullScreen = false;
                PlatformFeatures.SetFullscreen(false);
                SetChromeHidden(false);
            }
            _heldUsages.Clear();
            _keyInputFilter.Reset();
            KeyboardPanel.CancelCombo();
            CloseIme();
            CloseMenus();
            PlatformFeatures.HideSoftKeyboard?.Invoke();
            SetKeyboardCapture(false);
            _virtualMouse.Reset();
            Vm?.Session.ReleaseAll();
            UpdateCursor();
            _hudOverlay?.Hide();
            FloatingHud.IsVisible = false;
            return;
        }
        if (!vm.IsDetached)
            vm.Main.TabStripHidden = _chromeHidden;
        RequestVideoHost();
        Dispatcher.UIThread.Post(() =>
        {
            if (Vm is not { IsActiveTab: true })
                return;
            if (Vm is { WatchMode: false })
                VideoArea.Focus();
            UpdateKeyboardCapture();
            UpdateHud();
            UpdateCursor();
        }, DispatcherPriority.Loaded);
    }

    private PixelSize VideoFrameSize()
    {
        if (Vm is not { } vm)
            return default;
        var stats = vm.Session.Stats;
        return new PixelSize(vm.VideoWidth > 0 ? vm.VideoWidth : stats.VideoWidth,
            vm.VideoHeight > 0 ? vm.VideoHeight : stats.VideoHeight);
    }

    private void UpdateVideoViewport() => VideoViewport.Update(VideoFrameSize(), Vm is { UseActualSize: true },
        new PixelPoint((int)Math.Round(VideoScrollX.Value), (int)Math.Round(VideoScrollY.Value)),
        TopLevel.GetTopLevel(this)?.RenderScaling ?? 1);

    private void OnVideoScalingChanged(object? sender, EventArgs e) => UpdateVideoViewport();

    private void VideoScroll_ValueChanged(object? sender, RangeBaseValueChangedEventArgs e) => UpdateVideoViewport();

    private void OnVideoGeometryChanged(object? sender, EventArgs e)
    {
        var geometry = VideoViewport.Geometry;
        VideoScrollX.Maximum = geometry.ScrollRange.Width;
        VideoScrollY.Maximum = geometry.ScrollRange.Height;
        VideoScrollX.ViewportSize = geometry.Visible.Width;
        VideoScrollY.ViewportSize = geometry.Visible.Height;
        UpdateCursor();
    }

    private void OnVideoAreaSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        UpdateCursor();
        UpdateHud();
    }
    private void OnVideoAreaLayoutUpdated(object? sender, EventArgs e)
    {
        UpdateHud();
        if (_videoPan != default)
            UpdateSessionTransparency();
    }
    private void OnWindowPositionChanged(object? sender, PixelPointEventArgs e)
    {
        UpdateCursor();
        UpdateHud();
    }

    private void UpdateHud()
    {
        if (Vm is not { } vm)
        {
            _hudOverlay?.Hide();
            FloatingHud.IsVisible = false;
            return;
        }

        var wantHud = vm.InSession && (vm.ShowHud || !vm.SessionConnected || vm.Error.Length > 0);
        // The file transfer page covers the picture on the phone, so the
        // floating HUD has nothing to float above.
        var blocked = !vm.IsPresented || vm.PromptVisible || vm.FileTransferVisible ||
                      (!vm.IsDetached && (vm.Main.SheetVisible || vm.Main.ExitConfirmationVisible));
        var useNativeOverlay = _hudOverlay is not null && !OperatingSystem.IsAndroid() &&
                               VideoSlot.Content is NativeControlHost;

        if (useNativeOverlay)
        {
            FloatingHud.IsVisible = false;
            if (!wantHud || blocked || _window is not { IsVisible: true } ||
                _window.WindowState == WindowState.Minimized ||
                !VideoArea.IsAttachedToVisualTree() || VideoArea.Bounds.Width < 1 || VideoArea.Bounds.Height < 1)
            {
                _hudOverlay!.Hide();
                return;
            }

            var topLevel = TopLevel.GetTopLevel(this);
            var scaling = topLevel?.RenderScaling ?? 1;
            var bounds = VideoArea.Bounds;
            var topLeft = VideoArea.PointToScreen(new Point(0, 0));
            var bottomRight = VideoArea.PointToScreen(new Point(bounds.Width, bounds.Height));
            _hudOverlay!.Update(
                vm.HudState,
                true,
                new Rect(topLeft.X, topLeft.Y, bottomRight.X - topLeft.X, bottomRight.Y - topLeft.Y),
                scaling);
            return;
        }

        _hudOverlay?.Hide();
        FloatingHud.IsVisible = wantHud && !blocked;
    }

    private void UpdateCursor()
    {
        UpdateVirtualCursor();
        var vm = Vm;
        var pointer = vm is { SessionConnected: true, IsPresented: true, PromptVisible: false } &&
            (vm.IsDetached || (!vm.Main.SheetVisible && !vm.Main.ExitConfirmationVisible)) &&
            (_window is null || (_windowActive && _window.IsVisible && _window.WindowState != WindowState.Minimized))
            ? vm.RemotePointer
            : null;
        var type = RemotePointerCursorType(pointer, vm is { WatchMode: false });
        Cursor? cursor = null;
        if (type is { } standard && !_pointerCursors.TryGetValue(standard, out cursor))
            _pointerCursors.Add(standard, cursor = new Cursor(standard));
        VideoArea.Cursor = cursor;

        // The virtual mouse draws its own pointer where the touches put it.
        var visible = vm is { ShowRemoteCursor: true } && pointer is { Visible: true } && !_virtualMouseOn;
        var snapshot = pointer.GetValueOrDefault();
        var geometry = VideoViewport.Geometry;
        var scaling = VideoViewport.Scaling;
        var anchor = geometry.MapCursor(snapshot.X, snapshot.Y, scaling);
        var picture = geometry.Visible;
        var clip = new Rect(picture.X / scaling, picture.Y / scaling, picture.Width / scaling, picture.Height / scaling);
        if (_cursorOverlay is not null)
        {
            if (!visible || !VideoArea.IsAttachedToVisualTree() || picture.Width < 1 || picture.Height < 1)
            {
                _cursorOverlay.Hide();
                return;
            }

            var topLeft = VideoArea.PointToScreen(clip.TopLeft);
            _cursorOverlay.Update(
                new Point(anchor.X - clip.X, anchor.Y - clip.Y),
                snapshot.Shape,
                new Rect(topLeft.X, topLeft.Y, picture.Width, picture.Height),
                scaling);
            return;
        }

        RemoteCursor.Update(anchor, visible, snapshot.Shape, clip);
    }

    internal static StandardCursorType? RemotePointerCursorType(CursorSnapshot? pointer, bool forwardsPointer) => pointer switch
    {
        null => null,
        { Visible: false } => forwardsPointer ? StandardCursorType.None : StandardCursorType.Arrow,
        { Shape: 1 } => StandardCursorType.Ibeam,
        { Shape: 2 } => StandardCursorType.Wait,
        { Shape: 3 } => StandardCursorType.Cross,
        { Shape: 4 } => StandardCursorType.Hand,
        { Shape: 5 } => StandardCursorType.No,
        { Shape: 6 } => StandardCursorType.SizeAll,
        { Shape: 7 } => StandardCursorType.SizeNorthSouth,
        { Shape: 8 } => StandardCursorType.SizeWestEast,
        { Shape: 9 } => StandardCursorType.TopLeftCorner,
        { Shape: 10 } => StandardCursorType.TopRightCorner,
        { Shape: 11 } => StandardCursorType.AppStarting,
        { Shape: 12 } => StandardCursorType.Help,
        { Shape: 13 } => StandardCursorType.UpArrow,
        _ => StandardCursorType.Arrow,
    };

    // The top level paints two full-page layers behind the content: its own
    // themed background and the white transparency fallback. While a session
    // runs the picture sits behind Avalonia's surface, so both have to be clear
    // (the chrome rows still paint their own brushes). Leaving the session
    // clears the local values so the theme takes over again.
    private void UpdateSessionTransparency()
    {
        if (_topLevel is null)
            return;
        // Several session views share the top level; only the selected one
        // sets it, and a view only clears what it set itself.
        if (Vm is { InSession: true, IsActiveTab: true })
        {
            _topLevel.Background = SessionBackground();
            _topLevel.TransparencyBackgroundFallback = Brushes.Transparent;
            _transparencyApplied = true;
        }
        else if (_transparencyApplied)
        {
            _topLevel.ClearValue(BackgroundProperty);
            _topLevel.ClearValue(TopLevel.TransparencyBackgroundFallbackProperty);
            _transparencyApplied = false;
        }
        else
        {
            return;
        }
        if (_transparencyFallback is not null)
            _transparencyFallback.Background = _topLevel.TransparencyBackgroundFallback;
    }

    private void OnWindowPropertyChanged(object? sender, AvaloniaPropertyChangedEventArgs e)
    {
        if (e.Property != Visual.IsVisibleProperty && e.Property != Window.WindowStateProperty)
            return;
        UpdateKeyboardCapture();
        UpdateCursor();
        if (_window is not { IsVisible: true } || _window.WindowState == WindowState.Minimized)
            _hudOverlay?.Hide();
        else
            UpdateHud();
    }

    private void OnWindowDeactivated(object? sender, EventArgs e)
    {
        _windowActive = false;
        if (Vm is { } vm && ReferenceEquals(vm.Main.ClipboardOwner, vm))
            vm.Main.ClipboardOwner = null;
        _heldUsages.Clear();
        _keyInputFilter.Reset();
        SetKeyboardCapture(false);
        _virtualMouse.Reset();
        Vm?.Session.ReleaseAll();
        UpdateCursor();
    }

    private void OnWindowActivated(object? sender, EventArgs e)
    {
        _windowActive = true;
        // Several session views share the main window; only the presented one
        // may own clipboard sync. A focused detached window claims it instead.
        if (Vm is { IsPresented: true } vm)
            vm.Main.ClipboardOwner = vm;
        UpdateKeyboardCapture();
        UpdateCursor();
    }

    private async void OnClipboardTick(object? sender, EventArgs e)
    {
        if (_clipboardBusy || OperatingSystem.IsAndroid())
            return;
        if (Vm is not { InSession: true, WatchMode: false, SyncClipboard: true } vm)
        {
            if (_wasInSession)
            {
                _clipboardEcho.Reset();
            }
            _wasInSession = false;
            return;
        }
        if (!_wasInSession)
        {
            _clipboardEcho.Reset();
            _wasInSession = true;
        }
        var ownsClipboard = ReferenceEquals(vm.Main.ClipboardOwner, vm) ||
            (vm.Main.ClipboardOwner is null && vm.IsActiveTab);
        if (!ownsClipboard)
        {
            // Only the selected session shares the local clipboard. Drop what a
            // background host copies so switching tabs never overwrites the
            // local clipboard with stale text; once selected, the local text
            // goes to this host.
            while (vm.TakeRemoteClipboard() is { } skipped)
                vm.ReportClipboardResult(skipped, false);
            return;
        }

        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return;
        _clipboardBusy = true;
        try
        {
            // Host -> local. Only the newest pending version matters.
            ClipboardUpdate? remote = null;
            while (vm.TakeRemoteClipboard() is { } next)
            {
                if (remote is not null)
                    vm.ReportClipboardResult(remote, false);
                remote = next;
            }
            if (remote is not null)
            {
                var applied = false;
                try
                {
                    if (vm.CanReadClipboard && remote.Mode == ClipboardMode.Files)
                    {
                        applied = vm.ApplyRemoteClipboardFiles(remote);
                        _clipboardEcho.Reset();
                    }
                    else if (vm.CanReadClipboard)
                    {
                        if (await _clipboardEcho.NeedsRemoteApplyAsync(ClipboardFingerprint(remote), async () =>
                            await ReadClipboardAsync(clipboard, () => vm.CanReadClipboard) is { } current
                                ? ClipboardFingerprint(current) : null))
                        {
                            if (vm.CanReadClipboard)
                            {
                                _clipboardEcho.Remember(await ApplyClipboardAsync(clipboard, remote, vm));
                                applied = true;
                            }
                        }
                        else
                            applied = vm.CanReadClipboard;
                    }
                }
                finally
                {
                    vm.ReportClipboardResult(remote, applied);
                }
            }

            // Local -> host, excluding the version we just applied. Explorer
            // file copies are checked first on Windows so shell formats that
            // accompany CF_HDROP never downgrade them to plain text.
            var localFiles = false;
            if (vm.CanWriteClipboard && OperatingSystem.IsWindows())
            {
                var posted = vm.SendLocalClipboardFiles();
                if (posted < 0)
                    Trace.TraceWarning("Clipboard file list exceeds the transfer limits.");
                localFiles = posted > 0;
            }
            if (!localFiles && vm.CanWriteClipboard &&
                await ReadClipboardAsync(clipboard, () => vm.CanWriteClipboard) is { } local)
            {
                var fingerprint = ClipboardFingerprint(local);
                if (_clipboardEcho.IsNew(fingerprint))
                {
                    if (local.Mode == ClipboardMode.Png && local.Data.Length > ClipboardPngMaxBytes)
                    {
                        Trace.TraceWarning("Clipboard PNG exceeds the 16 MiB transfer limit.");
                        _clipboardEcho.Remember(fingerprint);
                    }
                    else if (vm.SendClipboard(local) == 1)
                        _clipboardEcho.Remember(fingerprint);
                }
            }
        }
        catch (Exception)
        {
            // Clipboard access can fail while the OS clipboard is owned by
            // another process; retry on the next tick.
        }
        finally
        {
            _clipboardBusy = false;
        }
    }

    internal sealed class ClipboardEchoFilter
    {
        private (ClipboardMode Mode, string Hash)? _last;

        public bool IsNew((ClipboardMode Mode, string Hash) fingerprint) => fingerprint != _last;

        public async Task<bool> NeedsRemoteApplyAsync((ClipboardMode Mode, string Hash) fingerprint,
            Func<Task<(ClipboardMode Mode, string Hash)?>> readCurrent) =>
            IsNew(fingerprint) || await readCurrent() != fingerprint;

        public void Remember((ClipboardMode Mode, string Hash) fingerprint) => _last = fingerprint;
        public void Reset() => _last = null;
    }

    private static (ClipboardMode Mode, string Hash) ClipboardFingerprint(ClipboardUpdate update) =>
        (update.Mode, Convert.ToHexString(SHA256.HashData(update.Data)));

    private static byte[] EncodeClipboardBitmap(Bitmap bitmap)
    {
        using var stream = new MemoryStream();
        bitmap.Save(stream, PngBitmapEncoderOptions.Default);
        return stream.ToArray();
    }

    private static async Task<ClipboardUpdate?> ReadClipboardAsync(IClipboard clipboard, Func<bool> enabled)
    {
        if (PlatformFeatures.ReadClipboard is { } platformRead)
            return await platformRead();
        var text = await clipboard.TryGetTextAsync();
        if (!string.IsNullOrEmpty(text))
            return new(ClipboardMode.Text, Encoding.UTF8.GetBytes(text));
        if (!enabled() || OperatingSystem.IsAndroid() || await clipboard.TryGetBitmapAsync() is not { } bitmap)
            return null;
        return new(ClipboardMode.Png, EncodeClipboardBitmap(bitmap));
    }

    private static async Task<(ClipboardMode Mode, string Hash)> ApplyClipboardAsync(IClipboard clipboard,
        ClipboardUpdate update, SessionViewModel? vm = null)
    {
        if (PlatformFeatures.ApplyClipboard is { } platformApply)
        {
            if (!await platformApply(update))
                throw new NotSupportedException();
            return ClipboardFingerprint(update);
        }
        switch (update.Mode)
        {
            case ClipboardMode.Clear:
                await clipboard.ClearAsync();
                break;
            case ClipboardMode.Text:
                await clipboard.SetTextAsync(Encoding.UTF8.GetString(update.Data));
                break;
            case ClipboardMode.Png when !OperatingSystem.IsAndroid():
                using (var stream = new MemoryStream(update.Data, writable: false))
                {
                    var bitmap = new Bitmap(stream);
                    var fingerprint = ClipboardFingerprint(new(ClipboardMode.Png, EncodeClipboardBitmap(bitmap)));
                    await clipboard.SetBitmapAsync(bitmap);
                    return fingerprint;
                }
            case ClipboardMode.Html when OperatingSystem.IsWindows() && vm is not null:
                if (vm.Session.ApplyClipboardHtml(update.Data) != 1)
                    throw new NotSupportedException();
                // Avalonia reads the plain-text mirror that the native writer
                // also placed on the clipboard; remember that fingerprint so
                // the next poll does not echo the rich clipboard back as text.
                if (DecodeHtmlPlain(update.Data) is { } plainHtmlText)
                    return (ClipboardMode.Text,
                        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(plainHtmlText))));
                break;
            default:
                throw new NotSupportedException();
        }
        return ClipboardFingerprint(update);
    }

    private static string? DecodeHtmlPlain(byte[] payload)
    {
        if (payload.Length < 3)
            return null;
        var length = payload[0] | (payload[1] << 8);
        if (length > payload.Length - 2 || 2 + length >= payload.Length)
            return null;
        return Encoding.UTF8.GetString(payload, 2, length);
    }

    private void VideoArea_GotFocus(object? sender, FocusChangedEventArgs e) => UpdateKeyboardCapture();

    private void UpdateKeyboardCapture()
    {
        var want = Vm is { CanCaptureKeyboard: true } && _windowActive &&
                   _window is { IsVisible: true } && _window.WindowState != WindowState.Minimized &&
                   VideoArea.IsFocused && !_imeOn && !MainExitConfirmationCoversInput;
        SetKeyboardCapture(want);
    }

    // The close confirmation lives in the main window; a detached session
    // picture is not covered and keeps its keyboard handling.
    private bool MainExitConfirmationCoversInput =>
        Vm is { IsDetached: false } vm && vm.Main.ExitConfirmationVisible;

    private void SetKeyboardCapture(bool enabled)
    {
        if (_keyboardCapture == enabled)
            return;
        _keyboardCapture = enabled;
        Vm?.Session.SetKeyboardCapture(enabled);
    }

    // The virtual mouse may pan VideoContent so its card fits next to the
    // cursor; VideoViewport's geometry is laid out in that panned space.
    private Rect? PictureRect() => LetterboxRect() is { } picture ? picture.Translate(_videoPan) : null;

    private Rect? LetterboxRect()
    {
        var picture = VideoViewport.Geometry.Picture;
        var scaling = VideoViewport.Scaling;
        if (VideoFrameSize() is not { Width: > 0, Height: > 0 } || picture.Width == 0 || picture.Height == 0)
            return null;
        return new Rect(picture.X / scaling, picture.Y / scaling, picture.Width / scaling, picture.Height / scaling);
    }

    private Point? MapPoint(Point point) => VideoFrameSize() is { Width: > 0, Height: > 0 }
        ? VideoViewport.Geometry.MapPointer(point - _videoPan, VideoViewport.Scaling)
        : null;

    // With the virtual mouse on, fingers on the picture work like a touchpad;
    // a real mouse or pen still points directly.
    private bool UsesVirtualMouse(PointerEventArgs e) => _virtualMouseOn && e.Pointer.Type == PointerType.Touch;

    private static int ButtonFor(PointerUpdateKind kind) => kind switch
    {
        PointerUpdateKind.LeftButtonPressed or PointerUpdateKind.LeftButtonReleased => 0,
        PointerUpdateKind.RightButtonPressed or PointerUpdateKind.RightButtonReleased => 1,
        PointerUpdateKind.MiddleButtonPressed or PointerUpdateKind.MiddleButtonReleased => 2,
        PointerUpdateKind.XButton1Pressed or PointerUpdateKind.XButton1Released => 3,
        PointerUpdateKind.XButton2Pressed or PointerUpdateKind.XButton2Released => 4,
        _ => -1,
    };

    private void VideoArea_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is not { } vm || InjectedInput.ShouldIgnorePointerInput(vm.WatchMode))
            return;
        VideoArea.Focus();
        e.Pointer.Capture(VideoArea);
        var point = e.GetCurrentPoint(VideoArea);
        if (UsesVirtualMouse(e))
        {
            if (PictureRect() is { } picture)
                _virtualMouse.SetPictureSize(picture.Size);
            _virtualMouse.TouchDown(e.Pointer.Id, point.Position, e.Timestamp);
            e.Handled = true;
            return;
        }
        if (MapPoint(point.Position) is not { } p)
            return;
        var button = ButtonFor(point.Properties.PointerUpdateKind);
        if (button >= 0)
            vm.Session.MouseButton(button, true, p.X, p.Y);
    }

    private void VideoArea_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (Vm is not { } vm || InjectedInput.ShouldIgnorePointerInput(vm.WatchMode))
            return;
        if (UsesVirtualMouse(e))
        {
            _virtualMouse.TouchMove(e.Pointer.Id, e.GetPosition(VideoArea), e.Timestamp);
            return;
        }
        if (MapPoint(e.GetPosition(VideoArea)) is { } p)
            vm.Session.MouseMove(p.X, p.Y);
    }

    private void VideoArea_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (Vm is not { } vm || InjectedInput.ShouldIgnorePointerInput(vm.WatchMode))
            return;
        var point = e.GetCurrentPoint(VideoArea);
        if (UsesVirtualMouse(e))
        {
            _virtualMouse.TouchUp(e.Pointer.Id, point.Position, e.Timestamp);
            e.Pointer.Capture(null);
            return;
        }
        var button = ButtonFor(point.Properties.PointerUpdateKind);
        if (button >= 0 && MapPoint(point.Position) is { } p)
            vm.Session.MouseButton(button, false, p.X, p.Y);
        e.Pointer.Capture(null);
    }

    private void VideoArea_PointerWheelChanged(object? sender, PointerWheelEventArgs e)
    {
        if (Vm is not { } vm || InjectedInput.ShouldIgnorePointerInput(vm.WatchMode))
            return;
        var point = e.GetCurrentPoint(VideoArea);
        if (MapPoint(point.Position) is not { } p)
            return;
        // The session speaks 120-unit wheel clicks, like Windows.
        var dx = (int)Math.Round(e.Delta.X * 120);
        var dy = (int)Math.Round(e.Delta.Y * 120);
        if (dx != 0 || dy != 0)
            vm.Session.Wheel(dx, dy, p.X, p.Y);
        e.Handled = true;
    }

    private void VideoArea_KeyDown(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || vm.WatchMode || MainExitConfirmationCoversInput ||
            _keyInputFilter.ShouldIgnoreVideoKey(ImeHasInputFocus, ReferenceEquals(e.Source, ImeBox), e.PhysicalKey, e.KeyModifiers))
            return;
        // Ctrl+Alt+Del never reaches a Windows application as ordinary keys;
        // platforms that do deliver it (Linux/macOS clients) should raise the
        // remote host's secure attention sequence instead of typing three keys.
        if (vm.CanSendSecureAttention && e.PhysicalKey == PhysicalKey.Delete &&
            (e.KeyModifiers & (KeyModifiers.Control | KeyModifiers.Alt)) == (KeyModifiers.Control | KeyModifiers.Alt))
        {
            _heldUsages.Clear();
            if (vm.SendSecureAttention())
                e.Handled = true;
            return;
        }
        var usage = PhysicalKeyMap.ToHidUsage(e.PhysicalKey);
        if (usage == 0)
            return;
        if (_heldUsages.Add(usage))
            vm.Session.KeyHid(PhysicalKeyMap.KeyboardPage, usage, true);
        if (OperatingSystem.IsAndroid())
        {
            var generation = _keyInputFilter.RecordHandledKeyDown(e.KeySymbol, vm.CanUseKeyboard);
            if (generation != 0)
                Dispatcher.UIThread.Post(() => _keyInputFilter.ClearIfGeneration(generation), DispatcherPriority.Input);
        }
        e.Handled = true;
    }

    private void VideoArea_KeyUp(object? sender, KeyEventArgs e)
    {
        if (Vm is not { } vm || vm.WatchMode || MainExitConfirmationCoversInput)
            return;
        var usage = PhysicalKeyMap.ToHidUsage(e.PhysicalKey);
        if (usage == 0)
            return;
        if (!_heldUsages.Contains(usage) &&
            _keyInputFilter.ShouldIgnoreVideoKey(ImeHasInputFocus, ReferenceEquals(e.Source, ImeBox), e.PhysicalKey, e.KeyModifiers))
            return;
        _keyInputFilter.Reset();
        if (_heldUsages.Remove(usage))
            vm.Session.KeyHid(PhysicalKeyMap.KeyboardPage, usage, false);
        e.Handled = true;
    }

    private void VideoArea_TextInput(object? sender, TextInputEventArgs e)
    {
        // Soft keyboards on Android normally drive the hidden TextBox; keep
        // this path for platforms whose IME delivers TextInput directly.
        if (!OperatingSystem.IsAndroid() || _imeOn)
            return;
        if (_keyInputFilter.ConsumeSuppressedText(e.Text))
        {
            e.Handled = true;
            return;
        }
        if (Vm is { } vm && !vm.WatchMode && !string.IsNullOrEmpty(e.Text))
            vm.Session.PostText(e.Text);
        e.Handled = true;
    }

    private void VideoArea_LostFocus(object? sender, RoutedEventArgs e) => ReleaseRemoteInput();

    private void ReleaseRemoteInput()
    {
        _heldUsages.Clear();
        _keyInputFilter.Reset();
        SetKeyboardCapture(false);
        Vm?.Session.ReleaseAll();
    }

    // Avalonia's Android keyboard helper dispatches both RawKeyEventArgs and
    // RawTextInputEventArgs for the same printable hardware KeyEvent even when
    // KeyDown was handled, and ImeBox lives inside VideoArea so its unhandled
    // keys bubble up. Keep physical HID input and IME text input mutually
    // exclusive so a hardware key (notably Space while selecting an IME
    // candidate) is never sent twice.
    internal sealed class AndroidKeyInputFilter
    {
        private string? _suppressedText;
        private int _generation;

        public bool ShouldIgnoreVideoKey(
            bool imeFocused,
            bool fromImeBox,
            PhysicalKey physicalKey,
            KeyModifiers modifiers = KeyModifiers.None) =>
            (imeFocused || fromImeBox) &&
            !(modifiers == KeyModifiers.None &&
              physicalKey is PhysicalKey.Enter or PhysicalKey.NumPadEnter or PhysicalKey.Tab);

        public int RecordHandledKeyDown(string? keySymbol, bool canUseKeyboard = true)
        {
            if (canUseKeyboard && !string.IsNullOrEmpty(keySymbol) && keySymbol[0] >= ' ')
            {
                _suppressedText = keySymbol;
                return ++_generation;
            }
            _suppressedText = null;
            return 0;
        }

        public bool ConsumeSuppressedText(string? text)
        {
            if (_suppressedText is null)
                return false;
            var expected = _suppressedText;
            _suppressedText = null;
            return string.Equals(text, expected, StringComparison.Ordinal);
        }

        public void ClearIfGeneration(int generation)
        {
            if (_generation == generation)
                _suppressedText = null;
        }

        public void Reset() => _suppressedText = null;
    }

    // Dragging the detached window's title back onto the main window's tab
    // strip docks the session, like dragging a browser tab back into the bar.
    private async void SessionDragTab_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (Vm is not { IsDetached: true } vm ||
            e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed)
            return;
        var item = new DataTransferItem();
        item.Set(SessionViewModel.DockDragFormat, vm);
        var transfer = new DataTransfer();
        transfer.Add(item);
        await DragDrop.DoDragDropAsync(e, transfer, DragDropEffects.Move);
    }

    private void RequestKeyFrame_Click(object? sender, RoutedEventArgs e)
    {
        Vm?.Session.RequestKeyFrame();
        CloseMore();
    }

    private void TakeControl_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        vm.WatchMode = false;
        VideoArea.Focus();
    }

    private void Quality_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        _moreMenu?.Hide();
        if (_qualityMenu is { IsOpen: true })
        {
            _qualityMenu.Hide();
            return;
        }
        _qualityMenu ??= CreateMenuFlyout(QualityButton);
        PopulateQualityMenu(_qualityMenu.Items, vm);
        QualityButton.Classes.Set("active", true);
        _qualityMenu.ShowAt(QualityButton);
    }

    private void More_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        _qualityMenu?.Hide();
        if (_moreMenu is { IsOpen: true })
        {
            _moreMenu.Hide();
            return;
        }
        var anchor = sender as Control ?? MoreButton;
        _moreMenu ??= CreateMenuFlyout(MoreButton);
        PopulateMoreMenu(_moreMenu.Items, vm);
        MoreButton.Classes.Set("active", true);
        _moreMenu.ShowAt(anchor);
    }

    private MenuFlyout CreateMenuFlyout(Button ownerButton)
    {
        var flyout = new MenuFlyout
        {
            Placement = PlacementMode.BottomEdgeAlignedRight,
        };
        flyout.Closed += (_, _) =>
        {
            ownerButton.Classes.Set("active", false);
            VideoArea.Focus();
        };
        return flyout;
    }

    private void PopulateQualityMenu(IList items, SessionViewModel vm)
    {
        items.Clear();
        var limits = vm.HostLimits;
        if (limits is { } host)
        {
            var fps = host.Fps > 0 ? $"{host.Fps} fps" : Strings.Auto;
            var rate = host.RateLabel;
            items.Add(new MenuItem { Header = Strings.Format(Strings.SessionCeiling, fps, rate), IsEnabled = false });
        }
        for (var i = 0; i < SessionQuality.OptionCount; ++i)
        {
            var presetIndex = i;
            var presetItem = new MenuItem
            {
                Header = vm.QualityOptions[i],
                IsEnabled = limits?.Allows(i) == true,
                ToggleType = MenuItemToggleType.Radio,
                GroupName = "QualityPreset",
                IsChecked = vm.EffectiveQuality == i,
            };
            presetItem.Click += (_, _) => vm.ChooseQuality(presetIndex);
            items.Add(presetItem);
        }

        items.Add(new Separator());

        var active = vm.ResolveCurrentQuality();
        var bitrateLabel = active.BitrateMbps > 0
            ? string.Format(Strings.BitrateMbpsFormat, active.BitrateMbps)
            : Strings.Auto;
        var bitrateMenu = new MenuItem { Header = $"{Strings.Bitrate} · {bitrateLabel}" };
        foreach (var mbps in SessionQuality.BitrateMenuValues)
        {
            var value = mbps;
            var label = value == 0 ? Strings.Auto : string.Format(Strings.BitrateMbpsFormat, value);
            var option = new MenuItem
            {
                Header = label,
                ToggleType = MenuItemToggleType.Radio,
                GroupName = "CustomBitrate",
                IsEnabled = limits is { Custom: true } bitrate && bitrate.SupportsRate(value),
                IsChecked = active.BitrateMbps == value,
            };
            option.Click += (_, _) => ApplyCustomQualityChange(vm, bitrateMbps: value);
            bitrateMenu.Items.Add(option);
        }
        bitrateMenu.IsEnabled = limits is { Custom: true };
        items.Add(bitrateMenu);

        var fpsLabel = active.Fps == 0 ? Strings.Auto : Strings.Format(Strings.FpsFormat, active.Fps);
        var fpsMenu = new MenuItem { Header = $"{Strings.FrameRate} · {fpsLabel}" };
        for (var i = 0; i < vm.FpsOptions.Count; ++i)
        {
            var index = i;
            var option = new MenuItem
            {
                Header = vm.FpsOptions[i],
                ToggleType = MenuItemToggleType.Radio,
                GroupName = "CustomFps",
                IsEnabled = limits is { CustomFps: true } frame &&
                    (frame.Fps == 0 || SessionQuality.FpsValues[i] <= frame.Fps),
                IsChecked = SessionQuality.FpsValues[index] == active.Fps,
            };
            option.Click += (_, _) => vm.ApplyCustomFps(index);
            fpsMenu.Items.Add(option);
        }
        fpsMenu.IsEnabled = limits is { CustomFps: true };
        items.Add(fpsMenu);

        var chromaIndex = SessionQuality.ChromaIndexFor(active.Chroma);
        var chromaMenu = new MenuItem { Header = $"{Strings.ColorFormat} · {vm.ChromaOptions[chromaIndex]}" };
        for (var i = 0; i < vm.ChromaOptions.Count; ++i)
        {
            var index = i;
            var option = new MenuItem
            {
                Header = vm.ChromaOptions[i],
                ToggleType = MenuItemToggleType.Radio,
                GroupName = "CustomChroma",
                IsEnabled = limits?.SupportsChroma(SessionQuality.ChromaValues[i]) != false,
                IsChecked = chromaIndex == index,
            };
            option.Click += (_, _) => ApplyCustomQualityChange(vm, chromaIndex: index);
            chromaMenu.Items.Add(option);
        }
        chromaMenu.IsEnabled = limits is { Custom: true };
        items.Add(chromaMenu);

        var codecIndex = SessionQuality.CodecIndexFor(active.Codec);
        var codecMenu = new MenuItem { Header = $"{Strings.Codec} · {vm.CodecOptions[codecIndex]}" };
        for (var i = 0; i < vm.CodecOptions.Count; ++i)
        {
            var index = i;
            var option = new MenuItem
            {
                Header = vm.CodecOptions[i],
                ToggleType = MenuItemToggleType.Radio,
                GroupName = "CustomCodec",
                IsEnabled = limits?.SupportsCodec(SessionQuality.CodecValues[i]) != false,
                IsChecked = codecIndex == index,
            };
            option.Click += (_, _) => ApplyCustomQualityChange(vm, codecIndex: index);
            codecMenu.Items.Add(option);
        }
        codecMenu.IsEnabled = limits is { Custom: true };
        items.Add(codecMenu);
    }

    private static void ApplyCustomQualityChange(SessionViewModel vm, int? bitrateMbps = null,
                                                 int? fpsIndex = null, int? chromaIndex = null, int? codecIndex = null)
    {
        var active = vm.ResolveCurrentQuality();
        // Host ceilings need not be menu values (e.g. 24 or 45 fps).
        // Do not round them to an unsupported request when editing another field.
        var activeFpsIndex = Math.Max(0, Array.IndexOf(SessionQuality.FpsValues, active.Fps));
        var activeChromaIndex = SessionQuality.ChromaIndexFor(active.Chroma);
        var activeCodecIndex = SessionQuality.CodecIndexFor(active.Codec);
        if ((bitrateMbps is null || bitrateMbps.Value == active.BitrateMbps) &&
            (fpsIndex is null || fpsIndex.Value == activeFpsIndex) &&
            (chromaIndex is null || chromaIndex.Value == activeChromaIndex) &&
            (codecIndex is null || codecIndex.Value == activeCodecIndex))
            return;

        var nextBitrate = bitrateMbps ?? active.BitrateMbps;
        var nextFps = fpsIndex ?? activeFpsIndex;
        var nextChroma = chromaIndex ?? activeChromaIndex;
        var nextCodec = codecIndex ?? activeCodecIndex;
        vm.ApplyCustomQuality(nextBitrate, nextFps, nextChroma, nextCodec);
    }

    private void PopulateMoreMenu(IList items, SessionViewModel vm)
    {
        items.Clear();

        var hudItem = new MenuItem
        {
            Header = Strings.FloatingHud,
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = vm.ShowHud,
        };
        hudItem.Click += (_, _) => vm.ShowHud = !vm.ShowHud;
        items.Add(hudItem);

        items.Add(CreateRemoteCursorMenuItem(vm.ShowRemoteCursor, visible => vm.ShowRemoteCursor = visible));
        items.Add(CreateClipboardSyncMenuItem(vm.SyncClipboard, enabled => vm.SyncClipboard = enabled));
        if (!vm.Main.IsAndroid)
        {
            var viewMode = new MenuItem { Header = Strings.ViewMode };
            foreach (var actual in new[] { false, true })
            {
                var mode = new MenuItem
                {
                    Header = actual ? Strings.ActualSize : Strings.FitToWindow,
                    ToggleType = MenuItemToggleType.Radio,
                    IsChecked = vm.ActualSize == actual,
                };
                mode.Click += (_, _) => vm.ActualSize = actual;
                viewMode.Items.Add(mode);
            }
            items.Add(viewMode);
        }
        if (vm.CanManageVirtualDisplay)
        {
            var display = new MenuItem { Header = Strings.VirtualDisplay };
            display.Click += (_, _) => vm.VirtualDisplayVisible = vm.CanManageVirtualDisplay;
            items.Add(display);
        }
        if (vm.CanManageMonitors)
        {
            var monitors = new MenuItem { Header = Strings.Monitors };
            monitors.Click += (_, _) => vm.OpenMonitors();
            items.Add(monitors);
        }

        if (vm.Main.IsAndroid)
        {
            var qualitySubmenu = new MenuItem { Header = $"{Strings.Quality} · {vm.QualityButtonText}" };
            PopulateQualityMenu(qualitySubmenu.Items, vm);
            items.Add(qualitySubmenu);

            items.Add(CreateVirtualMouseMenuItem(_virtualMouseOn, vm.CanUsePointer && !vm.WatchMode, enabled =>
            {
                CloseMenus();
                SetVirtualMouse(enabled);
            }));

            items.Add(new Separator());

            var readClip = new MenuItem { Header = Strings.ReadRemoteClipboard, IsEnabled = vm.CanReadClipboard };
            readClip.Click += CopyClipboard_Click;
            items.Add(readClip);

            var sendClip = new MenuItem { Header = Strings.SendLocalClipboard, IsEnabled = vm.CanWriteClipboard };
            sendClip.Click += SendClipboard_Click;
            items.Add(sendClip);
        }

        items.Add(new Separator());

        var sendFiles = new MenuItem { Header = Strings.SendFiles, IsEnabled = vm.CanSendFiles };
        sendFiles.Click += SendFile_Click;
        items.Add(sendFiles);

        // The phone sends files with the system picker; both platforms browse
        // the host's file system in the file transfer page.
        var fileTransfer = new MenuItem { Header = Strings.FileTransfer, IsEnabled = vm.CanBrowseFiles };
        fileTransfer.Click += OpenFileTransfer_Click;
        items.Add(fileTransfer);

        if (vm.CanSendSecureAttention)
        {
            var sendSas = new MenuItem { Header = Strings.SendCtrlAltDel };
            sendSas.Click += (_, _) =>
            {
                CloseMenus();
                vm.SendSecureAttention();
                VideoArea.Focus();
            };
            items.Add(sendSas);
        }

        var keyframe = new MenuItem { Header = Strings.RequestKeyframe };
        keyframe.Click += RequestKeyFrame_Click;
        items.Add(keyframe);

        var releaseKeys = new MenuItem { Header = Strings.ReleaseAllKeys };
        releaseKeys.Click += ReleaseKeys_Click;
        items.Add(releaseKeys);

        items.Add(new Separator());

        if (!vm.Main.IsAndroid)
        {
            var windowItem = new MenuItem
            {
                Header = vm.IsDetached ? Strings.DockWindow : Strings.DetachWindow,
            };
            windowItem.Click += (_, _) =>
            {
                CloseMenus();
                if (vm.IsDetached)
                    vm.Main.DockSession(vm);
                else
                    vm.Main.DetachSession(vm);
            };
            items.Add(windowItem);
        }

        var hideBar = new MenuItem { Header = Strings.HideToolbar };
        hideBar.Click += HideChrome_Click;
        items.Add(hideBar);
    }

    internal static MenuItem CreateRemoteCursorMenuItem(bool visible, Action<bool> setVisibility)
    {
        var item = new MenuItem
        {
            Header = Strings.ShowRemoteCursor,
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = visible,
        };
        item.Click += (_, _) => setVisibility(!visible);
        return item;
    }

    internal static MenuItem CreateVirtualMouseMenuItem(bool on, bool available, Action<bool> setOn)
    {
        var item = new MenuItem
        {
            Header = Strings.VirtualMouse,
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = on,
            IsEnabled = available,
        };
        item.Click += (_, _) => setOn(!on);
        return item;
    }

    internal static MenuItem CreateClipboardSyncMenuItem(bool enabled, Action<bool> setEnabled)
    {
        var item = new MenuItem
        {
            Header = Strings.SyncClipboard,
            ToggleType = MenuItemToggleType.CheckBox,
            IsChecked = enabled,
        };
        item.Click += (_, _) => setEnabled(!enabled);
        return item;
    }

    private void MonitorRefresh_Click(object? sender, RoutedEventArgs e) => Vm?.RefreshMonitors();

    private void MonitorHide_Click(object? sender, RoutedEventArgs e)
    {
        Vm?.HideMonitors();
        VideoArea.Focus();
    }

    private void MonitorSelect_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: MonitorOption option })
            Vm?.SelectMonitor(option);
    }

    private void CloseMenus()
    {
        _qualityMenu?.Hide();
        _moreMenu?.Hide();
        QualityButton.Classes.Set("active", false);
        MoreButton.Classes.Set("active", false);
    }

    private void CloseMore()
    {
        CloseMenus();
        VideoArea.Focus();
    }

    private void HideChrome_Click(object? sender, RoutedEventArgs e)
    {
        CloseMenus();
        SetChromeHidden(true);
        Dispatcher.UIThread.Post(UpdateHud, DispatcherPriority.Render);
        VideoArea.Focus();
    }

    private void ChromeHandle_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        SetChromeHidden(false);
        Dispatcher.UIThread.Post(UpdateHud, DispatcherPriority.Render);
        VideoArea.Focus();
        e.Handled = true;
    }

    private void SetChromeHidden(bool hidden)
    {
        _chromeHidden = hidden;
        ChromeBar.IsVisible = !hidden;
        ChromeHandle.IsVisible = hidden;
        if (Vm is { IsActiveTab: true, IsDetached: false } vm)
            vm.Main.TabStripHidden = hidden;
    }

    private void FullScreen_Click(object? sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (OperatingSystem.IsAndroid())
        {
            _fullScreen = !_fullScreen;
            PlatformFeatures.SetFullscreen(_fullScreen);
            SetChromeHidden(_fullScreen);
            return;
        }
        if (_window is null)
            return;
        var enter = _window.WindowState != WindowState.FullScreen;
        _window.WindowState = enter ? WindowState.FullScreen : WindowState.Normal;
        // Full screen is for the picture; the bar comes back on exit.
        SetChromeHidden(enter);
        Dispatcher.UIThread.Post(UpdateHud, DispatcherPriority.Render);
        VideoArea.Focus();
    }

    private void Keyboard_Click(object? sender, RoutedEventArgs e)
    {
        if (_imeOn)
        {
            CloseIme();
            return;
        }
        OpenIme();
    }

    private void FullKeyboard_Click(object? sender, RoutedEventArgs e)
    {
        ToggleKeyboardPanel(shortcuts: false);
    }

    private void Shortcuts_Click(object? sender, RoutedEventArgs e)
    {
        ToggleKeyboardPanel(shortcuts: true);
    }

    private void CloseKeyboardPanel_Click(object? sender, RoutedEventArgs e)
    {
        HideKeyboardPanel();
        VideoArea.Focus();
    }

    private void OpenIme()
    {
        if (Vm is not { } vm)
            return;
        _imeOn = true;
        _typedSoFar = "";
        _pendingImeText = "";
        HideKeyboardPanel();
        SetKeyboardCapture(false);
        if (PlatformFeatures.ImeInput is { } ime)
        {
            _imeTimer.Stop();
            _suppressIme = true;
            ImeBox.Text = "";
            _suppressIme = false;
            _imeInput.Start(ime, SendImeInput, OnNativeImeDismissed);
            vm.ReportStatus(Strings.OnScreenKeyboardOpened);
            return;
        }
        _suppressIme = true;
        ImeBox.Text = "";
        _suppressIme = false;
        // Requesting focus from the UI thread after the click is what actually
        // raises the Android IME.
        Dispatcher.UIThread.Post(() =>
        {
            ImeBox.Focus();
            PlatformFeatures.ShowSoftKeyboard?.Invoke();
            Vm?.ReportStatus(Strings.OnScreenKeyboardOpened);
        }, DispatcherPriority.Input);
        _ = vm;
    }

    private void CloseIme()
    {
        if (_imeInput.UsesNativeBridge)
        {
            _imeTimer.Stop();
            _imeOn = false;
            _typedSoFar = "";
            _pendingImeText = "";
            _suppressIme = true;
            ImeBox.Text = "";
            _suppressIme = false;
            _imeInput.Stop();
            VideoArea.Focus();
            UpdateKeyboardCapture();
            return;
        }
        // Send whatever the IME has committed so far, then reset the mirror.
        FlushIme();
        _imeOn = false;
        _typedSoFar = "";
        _pendingImeText = "";
        _suppressIme = true;
        ImeBox.Text = "";
        _suppressIme = false;
        ImeBox.Clear();
        PlatformFeatures.HideSoftKeyboard?.Invoke();
        VideoArea.Focus();
        UpdateKeyboardCapture();
    }

    private void OnNativeImeDismissed()
    {
        if (!_imeOn)
            return;
        _imeTimer.Stop();
        _imeOn = false;
        _typedSoFar = "";
        _pendingImeText = "";
        _suppressIme = true;
        ImeBox.Text = "";
        _suppressIme = false;
        VideoArea.Focus();
        UpdateKeyboardCapture();
    }

    private bool ImeHasInputFocus => _imeOn && (ImeBox.IsFocused || _imeInput.UsesNativeBridge);

    private void SendImeInput(string input)
    {
        if (string.IsNullOrEmpty(input) || Vm is not { } vm ||
            !ImeInputSession.CanSend(_imeOn, vm.WatchMode, vm.CanUseIme))
            return;
        // Final commits and structural edits from the native Android IME are
        // already ordered; control characters map to Backspace/Enter/Tab in
        // rf_post_text.
        foreach (var chunk in TextSync.Chunk(input))
            vm.Session.PostText(chunk);
    }

    internal bool VirtualMouseOn => _virtualMouseOn;

    internal void SetVirtualMouse(bool enabled)
    {
        if (enabled && Vm is { WatchMode: true } or { CanUsePointer: false })
            enabled = false;
        if (_virtualMouseOn == enabled)
            return;
        _virtualMouseOn = enabled;
        _virtualMouse.Reset();
        // Start where the host pointer is, so the first drag continues from it.
        if (enabled && Vm?.RemotePointer is { } pointer)
            _virtualMouse.SetPosition(pointer.X, pointer.Y);
        UpdateCursor();
        VideoArea.Focus();
    }

    private void UpdateVirtualCursor()
    {
        var vm = Vm;
        var visible = _virtualMouseOn && vm is { SessionConnected: true, IsPresented: true, PromptVisible: false };
        VirtualCursor.IsVisible = visible;
        VirtualMousePanel.IsVisible = visible;
        if (!visible || vm is null)
        {
            SetVideoPan(default);
            return;
        }
        if (LetterboxRect() is { } picture)
        {
            _virtualMouse.SetPictureSize(picture.Size);
            VirtualMousePanel.PlaceNear(
                new Point(picture.X + _virtualMouse.X * picture.Width, picture.Y + _virtualMouse.Y * picture.Height),
                VideoArea.Bounds.Size);
            SetVideoPan(VirtualMousePanel.Pan);
        }
        // Only the hotspot is limited to the picture; the arrow may extend into
        // the rest of VideoArea so it stays visible at the right/bottom edge.
        VirtualCursor.Update(VideoViewport.Geometry.MapCursor(_virtualMouse.X, _virtualMouse.Y, VideoViewport.Scaling),
            true, vm.RemotePointer?.Shape ?? 0, new Rect(new Point(-_videoPan.X, -_videoPan.Y), VideoArea.Bounds.Size));
    }

    private void SetVideoPan(Vector pan)
    {
        if (_videoPan == pan)
            return;
        _videoPan = pan;
        VideoContent.Margin = new Thickness(pan.X, pan.Y, -pan.X, -pan.Y);
        UpdateSessionTransparency();
    }

    // The native picture is not clipped by Avalonia, so once it is panned it
    // also sits behind whatever transparent area surrounds VideoArea (the
    // system bar insets). Keep the top level clear only over VideoArea then.
    private IBrush SessionBackground()
    {
        if (_videoPan == default || _topLevel is null ||
            VideoArea.TranslatePoint(default, _topLevel) is not { } origin)
            return Brushes.Transparent;
        var hole = new Rect(origin, VideoArea.Bounds.Size);
        if (_topLevel.Background is DrawingBrush { Drawing: GeometryDrawing { Geometry: GeometryGroup { Children: [RectangleGeometry outer, RectangleGeometry inner] } } } current &&
            outer.Rect == new Rect(_topLevel.Bounds.Size) &&
            inner.Rect == hole)
            return current;
        return new DrawingBrush
        {
            Stretch = Stretch.None,
            AlignmentX = AlignmentX.Left,
            AlignmentY = AlignmentY.Top,
            Drawing = new GeometryDrawing
            {
                Brush = SessionMaskBrush,
                Geometry = new GeometryGroup
                {
                    FillRule = FillRule.EvenOdd,
                    Children =
                    {
                        new RectangleGeometry(new Rect(_topLevel.Bounds.Size)),
                        new RectangleGeometry(hole),
                    },
                },
            },
        };
    }

    private sealed class SessionMouseSink(SessionView view) : IVirtualMouseSink
    {
        private SessionController? Session => view.Vm is { WatchMode: false } vm ? vm.Session : null;

        public void Move(double x, double y) => Session?.MouseMove(x, y);
        public void Button(int button, bool down, double x, double y) => Session?.MouseButton(button, down, x, y);
        public void Wheel(int dx, int dy, double x, double y) => Session?.Wheel(dx, dy, x, y);
    }

    private void ToggleKeyboardPanel(bool shortcuts)
    {
        if (KeyboardPanelContainer.IsVisible && KeyboardPanel.ShowShortcuts == shortcuts)
        {
            HideKeyboardPanel();
            VideoArea.Focus();
            return;
        }

        CloseIme();
        KeyboardPanel.SendKeyScan = Vm is { } vm ? vm.Session.KeyScan : null;
        KeyboardPanel.SendSecureAttention = Vm is { } owner ? () => owner.SendSecureAttention() : null;
        KeyboardPanel.SecureAttentionAvailable = Vm is { } sasOwner && sasOwner.CanSendSecureAttention;
        KeyboardPanel.ShowShortcuts = shortcuts;
        KeyboardPanelContainer.IsVisible = true;
    }

    private void HideKeyboardPanel()
    {
        KeyboardPanel.CancelCombo();
        KeyboardPanelContainer.IsVisible = false;
    }

    private void ImeBox_TextChanged(object? sender, TextChangedEventArgs e)
    {
        if (_suppressIme || !_imeOn)
            return;
        // Debounce composition updates so only the settled revision is sent;
        // this keeps intermediate pinyin/preview text off the host while the
        // IME is still composing.
        _pendingImeText = ImeBox.Text ?? "";
        _imeTimer.Stop();
        _imeTimer.Start();
    }

    private void FlushIme()
    {
        _imeTimer.Stop();
        if (Vm is not { } vm || !ImeInputSession.CanSend(_imeOn, vm.WatchMode, vm.CanUseIme))
            return;
        var edit = TextSync.BuildEdit(_typedSoFar, _pendingImeText);
        foreach (var chunk in TextSync.Chunk(edit))
            vm.Session.PostText(chunk);
        _typedSoFar = _pendingImeText;
    }

    private void OnSendFileRequested()
    {
        // The request is raised from the connection poll, before the native
        // surface has necessarily been created; let that pass finish first.
        Dispatcher.UIThread.Post(() =>
        {
            if (Vm is not { InSession: true } vm)
                return;
            // The desktop gets the file transfer window of the session; the
            // phone hosts the page inside the session page.
            vm.Main.OpenFileTransfer(vm);
        }, DispatcherPriority.Background);
    }

    // Opens the file transfer page of this session. The desktop shows it in
    // its own window; the phone shows it in the session page. The session
    // itself keeps running either way.
    private void OpenFileTransfer_Click(object? sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (Vm is not { CanBrowseFiles: true } vm)
            return;
        if (OperatingSystem.IsAndroid())
            vm.OpenFileTransfer();
        else
            vm.Main.OpenFileTransfer(vm);
    }

    private void CloseFileTransfer_Click(object? sender, RoutedEventArgs e) => Vm?.CloseFileTransfer();

    internal void OnBackRequested(object? sender, RoutedEventArgs e)
    {
        if (e.Handled || !IsEffectivelyVisible)
            return;
        if (Vm is { FileTransferVisible: true } vm)
        {
            vm.CloseFileTransfer();
        }
        else if (KeyboardPanelContainer.IsVisible)
        {
            HideKeyboardPanel();
            VideoArea.Focus();
        }
        else if (_virtualMouseOn)
        {
            SetVirtualMouse(false);
        }
        else
        {
            return;
        }
        e.Handled = true;
    }

    private async void SendFile_Click(object? sender, RoutedEventArgs e)
    {
        CloseMenus();
        if (Vm is not { CanSendFiles: true } vm)
            return;
        var top = TopLevel.GetTopLevel(this);
        if (top?.StorageProvider is not { } storage)
            return;
        try
        {
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Strings.PickFilesToSend,
                AllowMultiple = false,
            });
            if (files.Count == 0)
                return;
            var path = files[0].TryGetLocalPath();
            if (string.IsNullOrEmpty(path))
            {
                // Android pickers return content:// URIs; copy through the
                // provider into the app cache so the native sender can open a
                // real filesystem path.
                path = await UploadCache.CopyAsync(files[0]);
            }
            vm.Session.SendFile(path);
            vm.ReportStatus(Strings.AddedToTheSendQueue);
        }
        catch (Exception)
        {
            vm.ReportStatus(Strings.CouldNotOpenTheFilePicker);
        }
        VideoArea.Focus();
    }

    private void ReleaseKeys_Click(object? sender, RoutedEventArgs e)
    {
        _heldUsages.Clear();
        _keyInputFilter.Reset();
        Vm?.Session.ReleaseAll();
        CloseMore();
    }

    private void Disconnect_Click(object? sender, RoutedEventArgs e)
    {
        CloseMenus();
        // The confirmation is the shared in-app sheet, so phone and desktop
        // behave the same and no dialog window is needed.
        if (Vm is { } vm)
            vm.Main.ConfirmDisconnect(vm);
    }

    private async void CopyClipboard_Click(object? sender, RoutedEventArgs e)
    {
        CloseMore();
        if (Vm is not { CanReadClipboard: true } vm)
            return;
        var update = vm.TakeRemoteClipboard();
        if (update is null)
        {
            vm.ReportStatus(Strings.NoRemoteClipboardTextReceivedYet);
            return;
        }
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            vm.ReportStatus(Strings.ClipboardUnavailable);
            return;
        }
        var applied = false;
        try
        {
            if (update.Mode == ClipboardMode.Files)
            {
                applied = vm.ApplyRemoteClipboardFiles(update);
                if (!applied)
                    throw new NotSupportedException();
            }
            else
            {
                await ApplyClipboardAsync(clipboard, update, vm);
                applied = true;
            }
            vm.ReportStatus(update.Mode == ClipboardMode.Clear ? Strings.ClipboardClearedFromRemote : Strings.CopiedRemoteClipboard);
        }
        catch (Exception)
        {
            vm.ReportStatus(Strings.ClipboardUnavailable);
        }
        finally
        {
            vm.ReportClipboardResult(update, applied);
        }
    }

    private async void SendClipboard_Click(object? sender, RoutedEventArgs e)
    {
        CloseMore();
        if (Vm is not { CanWriteClipboard: true } vm)
            return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
        {
            vm.ReportStatus(Strings.ClipboardUnavailable);
            return;
        }
        var update = await ReadClipboardAsync(clipboard, () => vm.CanWriteClipboard);
        if (update is null)
        {
            if (OperatingSystem.IsWindows() && vm.SendLocalClipboardFiles() > 0)
                vm.ReportStatus(Strings.TextAddedToTheSendQueue);
            else
                vm.ReportStatus(Strings.NoTextOnTheLocalClipboard);
            return;
        }
        vm.ReportStatus(vm.SendClipboard(update) switch
        {
            1 => Strings.TextAddedToTheSendQueue,
            -1 => Strings.TextSizeLimit,
            _ => Strings.SessionNotConnectedOrAuthorized,
        });
    }
}
