using Android.App;
using Android.Content.PM;
using Android.Media;
using Android.Net;
using Android.OS;
using Android.Views.InputMethods;
using Avalonia.Android;
using RemoteFlash.App.ViewModels;
using RfApp = RemoteFlash.App.App;

namespace RemoteFlash.Android;

[Activity(
    Label = "remoteflash",
    MainLauncher = true,
    Theme = "@style/MyTheme.NoActionBar",
    // Folding/unfolding changes smallest width, layout and density; handling
    // them keeps the activity (and the video surface) alive instead of relaunching.
    ConfigurationChanges = ConfigChanges.Orientation | ConfigChanges.ScreenSize | ConfigChanges.UiMode |
                           ConfigChanges.Keyboard | ConfigChanges.KeyboardHidden |
                           ConfigChanges.SmallestScreenSize | ConfigChanges.ScreenLayout | ConfigChanges.Density)]
[IntentFilter(new[] { Intent.ActionView },
    Categories = new[] { Intent.CategoryDefault, Intent.CategoryBrowsable },
    DataScheme = "remoteflash")]
public class MainActivity : AvaloniaMainActivity
{
    // The activity that is on screen, for the parts of the app that need one
    // (the document picker of the file transfer page).
    internal static MainActivity? Current { get; private set; }

    private const int SaveLocationRequest = 0x5246;
    private const int QrImageRequest = 0x5247;
    private static readonly TimeSpan PickerTimeout = TimeSpan.FromMinutes(5);
    private TaskCompletionSource<byte[]?>? _pendingQrImage;

    private ConnectivityManager? _connectivity;
    private NetworkCallback? _networkCallback;
    private AndroidImeInput? _imeInput;
    // The Android namespace is relative to this one, so the uri type of the
    // framework needs the global name.
    private TaskCompletionSource<global::Android.Net.Uri?>? _pendingSaveLocation;

    protected override void OnCreate(Bundle? savedInstanceState)
    {
        // The Keystore protector is installed in RemoteFlashApplication, which
        // runs before this activity and before the shared view model reads
        // control.json.
        PlatformFeatures.Fullscreen = SetFullscreen;
        PlatformFeatures.ShowSoftKeyboard = ShowSoftKeyboard;
        PlatformFeatures.HideSoftKeyboard = HideSoftKeyboard;
        PlatformFeatures.PickQrImage = PickQrImageAsync;
        base.OnCreate(savedInstanceState);
        Current = this;
        _imeInput = new AndroidImeInput(this);
        PlatformFeatures.ImeInput = _imeInput;
        // The phone has no storage permission: the file transfer page stages
        // its downloads in the app's own folder and moves them to a visible
        // place afterwards. The application context keeps the static hooks
        // from holding the activity.
        AndroidFileTransfer.Install(ApplicationContext ?? this);
        AndroidClipboard.Install(ApplicationContext ?? this);
        PromoteAvaloniaSurface();
        // Pre-Android 15 keeps the viewport above the soft keyboard this way.
        // Newer releases force edge-to-edge and ignore AdjustResize, so the
        // window is no longer resized; MainView resizes itself from the
        // IInputPane inset in both cases.
        Window?.SetSoftInputMode(SoftInput.AdjustResize);
        if (MainViewModel.Current is { } vm)
            vm.CodecCaps = QueryCodecCaps();
        HandleIncomingIntent(Intent);
        RegisterNetworkMonitor();
    }

    protected override void OnNewIntent(Intent? intent)
    {
        base.OnNewIntent(intent);
        HandleIncomingIntent(intent);
    }

    private static void HandleIncomingIntent(Intent? intent)
    {
        string? link = intent?.DataString;
        if (IncomingLink.LooksLikeLink(link))
            RfApp.RequestIncomingLink(link);
    }

    private void SetSleepInhibition(bool enabled, Action failed)
    {
        if (Window is not { } window)
            failed();
        else if (enabled)
            window.AddFlags(WindowManagerFlags.KeepScreenOn);
        else
            window.ClearFlags(WindowManagerFlags.KeepScreenOn);
    }

    private void ReleaseSleepInhibition()
    {
        PlatformFeatures.SetSleepInhibition -= SetSleepInhibition;
        Window?.ClearFlags(WindowManagerFlags.KeepScreenOn);
    }

    protected override void OnPause()
    {
        ReleaseSleepInhibition();
        MainViewModel.Current?.SetBackground(true);
        base.OnPause();
    }

    protected override void OnResume()
    {
        base.OnResume();
        PlatformFeatures.SetSleepInhibition -= SetSleepInhibition;
        PlatformFeatures.SetSleepInhibition += SetSleepInhibition;
        if (MainViewModel.Current?.Preferences is { } preferences)
            preferences.ApplySleepInhibition(preferences.PreventSleep);
        MainViewModel.Current?.SetBackground(false);
    }

    protected override void OnDestroy()
    {
        ReleaseSleepInhibition();
        UnregisterNetworkMonitor();
        _imeInput?.Detach();
        if (ReferenceEquals(PlatformFeatures.ImeInput, _imeInput))
            PlatformFeatures.ImeInput = null;
        _imeInput = null;
        if (ReferenceEquals(Current, this))
            Current = null;
        base.OnDestroy();
    }

    // The document picker of API 28: the user chooses where a finished
    // download goes. Answers the chosen document, or null when the picker
    // was cancelled or did not come back.
    internal async Task<global::Android.Net.Uri?> PickSaveLocationAsync(string fileName)
    {
        var pending = new TaskCompletionSource<global::Android.Net.Uri?>();
        _pendingSaveLocation = pending;
        var intent = new Intent(Intent.ActionCreateDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("*/*");
        intent.PutExtra(Intent.ExtraTitle, fileName);
        try
        {
            StartActivityForResult(intent, SaveLocationRequest);
        }
        catch (Exception)
        {
            _pendingSaveLocation = null;
            return null;
        }
        // The activity can be recreated while the picker is open; the wait
        // ends then instead of hanging the transfer.
        var finished = await Task.WhenAny(pending.Task, Task.Delay(PickerTimeout));
        if (!ReferenceEquals(finished, pending.Task))
            return null;
        return await pending.Task;
    }

    protected override async void OnActivityResult(int requestCode, Result resultCode, Intent? data)
    {
        base.OnActivityResult(requestCode, resultCode, data);
        if (requestCode == QrImageRequest)
        {
            var pending = _pendingQrImage;
            _pendingQrImage = null;
            if (pending is null)
                return;
            var uri = resultCode == Result.Ok ? data?.Data : null;
            if (uri is null)
            {
                pending.TrySetResult(null);
                return;
            }
            _ = Task.Run(() =>
            {
                try
                {
                    using var input = ContentResolver?.OpenInputStream(uri);
                    if (input is null)
                    {
                        pending.TrySetResult(null);
                        return;
                    }
                    using var memory = new MemoryStream();
                    input.CopyTo(memory);
                    pending.TrySetResult(memory.ToArray());
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException
                                                  or System.Security.SecurityException or InvalidOperationException)
                {
                    pending.TrySetResult(null);
                }
            });
            return;
        }
        if (requestCode != SaveLocationRequest)
            return;
        var save = _pendingSaveLocation;
        _pendingSaveLocation = null;
        save?.TrySetResult(resultCode == Result.Ok ? data?.Data : null);
    }

    internal async Task<byte[]?> PickQrImageAsync()
    {
        var pending = new TaskCompletionSource<byte[]?>();
        _pendingQrImage = pending;
        var intent = new Intent(Intent.ActionOpenDocument);
        intent.AddCategory(Intent.CategoryOpenable);
        intent.SetType("image/*");
        try
        {
            StartActivityForResult(intent, QrImageRequest);
        }
        catch (Exception error) when (error is ActivityNotFoundException or InvalidOperationException)
        {
            _pendingQrImage = null;
            return null;
        }
        var finished = await Task.WhenAny(pending.Task, Task.Delay(PickerTimeout));
        if (!ReferenceEquals(finished, pending.Task))
        {
            _pendingQrImage = null;
            return null;
        }
        return await pending.Task;
    }

    // Avalonia composites its whole UI into a SurfaceView of its own, and the
    // video host adds a second SurfaceView next to it. SurfaceView only defines
    // an order between different composition layers: two regular surface views
    // have an undefined relative order (in practice the later one wins), so the
    // picture ended up above every Avalonia overlay - toolbars, in-app sheets,
    // the on-screen keyboard and the remote cursor. Moving Avalonia's surface to
    // the media-overlay layer puts it back on top of the picture. Android only
    // honours the call while the window is still detached (the activity has not
    // been resumed yet), which is why this runs from OnCreate.
    private void PromoteAvaloniaSurface() =>
        FindFirstSurfaceView(Window?.DecorView)?.SetZOrderMediaOverlay(true);

    // The AvaloniaView renders through the first SurfaceView in the window;
    // the video host is only created once a session connects, so it cannot be
    // the one found here.
    private static SurfaceView? FindFirstSurfaceView(View? view)
    {
        switch (view)
        {
            case SurfaceView surface:
                return surface;
            case ViewGroup group:
                for (var i = 0; i < group.ChildCount; i++)
                {
                    if (FindFirstSurfaceView(group.GetChildAt(i)) is { } found)
                        return found;
                }
                break;
        }
        return null;
    }

    // Prefer codecs that have a hardware implementation, and tell the host
    // nothing when none is identified. H.264 4:4:4 is advertised only when
    // the AVC decoder that would actually be selected (hardware first, same
    // precedence as the codec mask below) reports the AVC High 4:4:4
    // Predictive profile. Merely listing an AVC decoder is not enough: a
    // device may only expose Baseline/Main/High, and the host would then send
    // 4:4:4 video it cannot decode. HEVC 4:4:4 stays clear because MediaCodec
    // has no stable profile binding to request HEVC Main 4:4:4. Only the
    // per-codec bits are sent; bit 2 is reserved. AV1/VP9 (bits 5/6) stay
    // clear until the raw access-unit dimension parsing needed before
    // MediaCodec configure is implemented, so the host keeps sending
    // H.264/HEVC to Android. Keep this mask in sync with kCodecCap* in
    // protocol.h.
    private static int QueryCodecCaps()
    {
        const int h264 = 1 << 0;
        const int hevc = 1 << 1;
        const int h264Chroma444 = 1 << 3;
        const string avcMime = "video/avc";
        var any = 0;
        var hardware = 0;
        MediaCodecInfo? selectedAvc = null;
        MediaCodecInfo? fallbackAvc = null;
        var list = new MediaCodecList(MediaCodecListKind.RegularCodecs);
        foreach (var info in list.GetCodecInfos() ?? [])
        {
            if (info.IsEncoder)
                continue;
            var hasAvc = false;
            // MediaCodecInfo.IsHardwareAccelerated was added in API 29;
            // the app's minimum is API 28.
            var isHardware = OperatingSystem.IsAndroidVersionAtLeast(29) && info.IsHardwareAccelerated;
            foreach (var type in info.GetSupportedTypes() ?? [])
            {
                var bit = type?.ToLowerInvariant() switch
                {
                    avcMime => h264,
                    "video/hevc" => hevc,
                    _ => 0,
                };
                if (bit == 0)
                    continue;
                if (bit == h264)
                    hasAvc = true;
                any |= bit;
                if (isHardware)
                    hardware |= bit;
            }
            if (!hasAvc)
                continue;
            if (fallbackAvc is null)
                fallbackAvc = info;
            if (isHardware && selectedAvc is null)
                selectedAvc = info;
        }

        var caps = hardware != 0 ? hardware : any;
        if ((caps & h264) != 0)
        {
            var avc = hardware != 0 ? selectedAvc : fallbackAvc;
            if (avc is not null && SupportsAvcHigh444(avc))
                caps |= h264Chroma444;
        }
        return caps;
    }

    private static bool SupportsAvcHigh444(MediaCodecInfo info)
    {
        // New .NET Android bindings expose CodecProfileLevel.Profile as the
        // MediaCodecProfileType enum (and mark the old AVCProfileHigh444 int
        // constant obsolete). The framework's profile constant is 0x40 (64),
        // while H.264 profile_idc 244 identifies High 4:4:4 Predictive.
        // Compare the numeric value so both the framework constant and a raw
        // profile_idc listing are accepted; any other profile means 4:2:0 only.
        const int avcProfileHigh444 = 0x40;
        const int avcProfileHigh444Idc = 244;
        try
        {
            var capabilities = info.GetCapabilitiesForType("video/avc");
            foreach (var level in capabilities?.ProfileLevels ?? [])
            {
                if (level is null)
                    continue;
                var profile = (int)level.Profile;
                if (profile == avcProfileHigh444 || profile == avcProfileHigh444Idc)
                    return true;
            }
        }
        catch (Exception)
        {
            // A vendor codec can reject capability probing; treat it as no
            // 4:4:4 support instead of failing startup.
            return false;
        }
        return false;
    }

#pragma warning disable CA1422 // Android 15 deprecates SetDecorFitsSystemWindows; the legacy path covers API 28-29.
    private void SetFullscreen(bool enabled)
    {
        if (Window is null)
            return;
        if (enabled)
        {
            Window.AddFlags(WindowManagerFlags.Fullscreen);
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                Window.SetDecorFitsSystemWindows(false);
                Window.InsetsController?.Hide(WindowInsets.Type.SystemBars());
                if (Window.InsetsController is { } controller)
                    controller.SystemBarsBehavior = (int)WindowInsetsControllerBehavior.ShowTransientBarsBySwipe;
            }
            else
            {
                Window.DecorView.SystemUiFlags =
                    SystemUiFlags.LayoutStable | SystemUiFlags.LayoutFullscreen |
                    SystemUiFlags.LayoutHideNavigation | SystemUiFlags.ImmersiveSticky |
                    SystemUiFlags.HideNavigation | SystemUiFlags.Fullscreen;
            }
        }
        else
        {
            Window.ClearFlags(WindowManagerFlags.Fullscreen);
            if (OperatingSystem.IsAndroidVersionAtLeast(30))
            {
                Window.SetDecorFitsSystemWindows(true);
                Window.InsetsController?.Show(WindowInsets.Type.SystemBars());
            }
            else
            {
                Window.DecorView.SystemUiFlags = SystemUiFlags.Visible;
            }
        }
    }
#pragma warning restore CA1422

    private void ShowSoftKeyboard()
    {
        if (GetSystemService(InputMethodService) is not InputMethodManager manager)
            return;
        var view = CurrentFocus ?? Window?.DecorView;
        if (view is not null)
            manager.ShowSoftInput(view, ShowFlags.Implicit);
    }

    private void HideSoftKeyboard()
    {
        if (GetSystemService(InputMethodService) is not InputMethodManager manager)
            return;
        var token = CurrentFocus?.WindowToken ?? Window?.DecorView?.WindowToken;
        if (token is not null)
            manager.HideSoftInputFromWindow(token, HideSoftInputFlags.None);
    }

    // Wi-Fi/cellular/VPN changes: let the session re-probe relay, direct and
    // TCP paths instead of waiting out the heartbeat timeout.
    private void RegisterNetworkMonitor()
    {
        _connectivity = GetSystemService(ConnectivityService) as ConnectivityManager;
        if (_connectivity is null)
            return;
        _networkCallback = new NetworkCallback(() => MainViewModel.Current?.NotifyNetworkChanged());
        try
        {
            _connectivity.RegisterDefaultNetworkCallback(_networkCallback);
        }
        catch (Java.Lang.Exception)
        {
            _networkCallback = null;
        }
    }

    private void UnregisterNetworkMonitor()
    {
        if (_connectivity is not null && _networkCallback is not null)
        {
            try
            {
                _connectivity.UnregisterNetworkCallback(_networkCallback);
            }
            catch (Java.Lang.Exception)
            {
            }
        }
        _connectivity = null;
        _networkCallback = null;
    }

    private sealed class NetworkCallback : ConnectivityManager.NetworkCallback
    {
        private readonly Action _onChanged;

        public NetworkCallback(Action onChanged) => _onChanged = onChanged;

        public override void OnAvailable(Network network) => _onChanged();

        public override void OnLost(Network network) => _onChanged();

        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities capabilities)
        {
        }
    }
}
