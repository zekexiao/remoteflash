using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Threading;
using RemoteFlash.App;
using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;
using RemoteFlash.App.Views;
using RemoteFlash.Native;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using RfApp = RemoteFlash.App.App;

namespace RemoteFlash.Desktop;

internal static class Program
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void MacUrlHandler(IntPtr utf8);

    [DllImport("remoteflash_ffi", EntryPoint = "rf_mac_set_url_handler")]
    private static extern void RfMacSetUrlHandler(MacUrlHandler handler);

    private static MacUrlHandler? _macUrlHandler;

    private static void RegisterMacUrlHandler()
    {
        if (!OperatingSystem.IsMacOS())
            return;
        _macUrlHandler = pointer =>
        {
            try
            {
                string? value = Marshal.PtrToStringUTF8(pointer);
                if (!string.IsNullOrWhiteSpace(value))
                    RfApp.RequestIncomingLink(value);
            }
            catch (Exception)
            {
            }
        };
        try
        {
            RfMacSetUrlHandler(_macUrlHandler);
        }
        catch (Exception error) when (error is DllNotFoundException or EntryPointNotFoundException)
        {
        }
    }

    [STAThread]
    public static void Main(string[] args)
    {
        // A UAC helper re-runs this executable with the start line. It must not
        // touch the single-instance mutex or create a second Avalonia app.
        if (ServiceElevationHelper.TryRun(args))
            return;
        RegisterMacUrlHandler();
        if (DiagnosticLogElevationHelper.TryRun(args))
            return;
        try
        {
            UriSchemeRegistration.EnsureRegistered();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
        }
        string? incomingLink = args.FirstOrDefault(IncomingLink.LooksLikeLink);

        if (!SingleInstance.TryAcquire())
        {
            for (var i = 0; i < 10 && !SingleInstance.SignalExisting(incomingLink ?? "activate"); ++i)
                Thread.Sleep(200);
            return;
        }

        // Credentials in control.json use the platform protector. Android
        // installs its Keystore implementation in RemoteFlashApplication before
        // the shared view model is built.
        if (OperatingSystem.IsWindows())
        {
            SecretStore.Current = new DpapiSecretStore();
        }
        else if (OperatingSystem.IsMacOS())
        {
            SecretStore.Current = new MacKeychainSecretStore();
        }
        else if (OperatingSystem.IsLinux())
        {
            // Sealed with a per-user key file; without it the store stays
            // uninstalled and blobs are left alone.
            var secrets = new LinuxSecretStore();
            if (secrets.Ready)
                SecretStore.Current = secrets;
        }

        if (OperatingSystem.IsWindows())
        {
            PlatformFeatures.CursorOverlayFactory = window => new DesktopCursorOverlay(window);
            PlatformFeatures.OpenServiceDiagnosticLog = DiagnosticLogElevationHelper.OpenAsync;
        }
        else if (OperatingSystem.IsMacOS())
            PlatformFeatures.CursorOverlayFactory = window => new MacCursorOverlay(window);
        else if (OperatingSystem.IsLinux())
            // The X11 presenter draws the remote pointer into the video frame.
            PlatformFeatures.CursorOverlayFactory = _ => new LinuxCursorOverlay();

        PlatformFeatures.SetSleepInhibition = SleepInhibitor.Set;
        PlatformFeatures.HudOverlayFactory = window => new DesktopSessionHudOverlay(window);

        // The native session presents frames into the platform video surface
        // hosted by Avalonia's NativeControlHost (child HWND, NSView or X11 window).
        VideoHostFactory.Create = session =>
            OperatingSystem.IsMacOS() ? new MacVideoHost(session)
            : OperatingSystem.IsLinux() ? new LinuxVideoHost(session)
            : new DesktopVideoHost(session);
        SessionViewFactory.Create = session => new SessionView { DataContext = session };
        SingleInstance.StartServer(message => Dispatcher.UIThread.Post(() =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                { MainWindow: MainWindow window })
            {
                window.ShowFromTray();
                // Avalonia's Activate() is an application-sourced request that
                // KWin downgrades to "demands attention" for a background app.
                if (OperatingSystem.IsLinux() && window.TryGetPlatformHandle() is { } handle)
                    X11VideoWindow.Activate(handle.Handle);
            }
            if (message != "activate")
                RfApp.RequestIncomingLink(message);
        }));

        SingleInstance.StartQuitListener(() => Dispatcher.UIThread.Post(() =>
        {
            if (Application.Current?.ApplicationLifetime is IClassicDesktopStyleApplicationLifetime
                { MainWindow: MainWindow window })
                window.RequestExit();
        }));

        // Interface changes (Wi-Fi/Ethernet/VPN) must re-probe paths and
        // rebind UDP. Android gets the same callback from ConnectivityManager.
        NetworkChange.NetworkAddressChanged += (_, _) => MainViewModel.Current?.NotifyNetworkChanged();
        NetworkChange.NetworkAvailabilityChanged += (_, _) => MainViewModel.Current?.NotifyNetworkChanged();

        if (incomingLink is not null)
            RfApp.RequestIncomingLink(incomingLink);
        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
    }

    public static AppBuilder BuildAvaloniaApp() => AppBuilder.Configure<RfApp>()
        .UsePlatformDetect()
        .WithInterFont()
        .With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
        .LogToTrace();
}
