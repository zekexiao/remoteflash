using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using Avalonia.Threading;
using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;
using RemoteFlash.App.Views;

namespace RemoteFlash.App;

public partial class App : Application
{
    public MainViewModel? Main { get; private set; }
    private static string? _pendingLink;

    /// <summary>
    /// Delivers a remoteflash:// link from argv, a second instance, macOS
    /// LaunchServices or Android. Before the window exists the link waits
    /// until Main is constructed; the user still confirms the action.
    /// </summary>
    public static void RequestIncomingLink(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return;
        if (Current is App { Main: { } main })
            Dispatcher.UIThread.Post(() => main.ApplyIncomingLink(text));
        else
            _pendingLink = text;
    }

    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        var settings = ControlSettings.Load();
        AppLocalization.Configure(settings.Language);
        Main = new MainViewModel(settings);
        if (Interlocked.Exchange(ref _pendingLink, null) is { } pending)
            Dispatcher.UIThread.Post(() => Main.ApplyIncomingLink(pending));

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var window = new MainWindow { DataContext = Main };
            desktop.MainWindow = window;
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
            var incoming = OperatingSystem.IsWindows() || OperatingSystem.IsLinux()
                ? new IncomingConnectionsWindow(Main.Sharing.Hosting)
                : null;
            if (OperatingSystem.IsWindows())
                DesktopTray.Attach(this, window);
            desktop.Exit += (_, _) =>
            {
                incoming?.Dispose();
                DesktopTray.Detach();
                Main?.Dispose();
                Main = null;
            };
        }
        else if (ApplicationLifetime is IActivityApplicationLifetime activity)
        {
            // Android can recreate the activity; the factory supplies a fresh
            // view for the same shared session.
            activity.MainViewFactory = () => new MainView { DataContext = Main };
        }
        else if (ApplicationLifetime is ISingleViewApplicationLifetime singleView)
        {
            singleView.MainView = new MainView { DataContext = Main };
        }

        // Automation hook used by the loopback smoke test; interactive runs
        // leave these variables unset.
        var autoConnect = Main.ApplyEnvironment();
        if (int.TryParse(Environment.GetEnvironmentVariable("REMOTEFLASH_START_TAB"), out var tab))
            Main.SelectedTabIndex = Math.Clamp(tab, 0, 2);
        if (Environment.GetEnvironmentVariable("REMOTEFLASH_AUTOSTART_SHARE") == "1")
            _ = StartShareThenConnectAsync(Main, autoConnect);
        else if (autoConnect)
            _ = Main.ConnectNewSessionAsync();

        base.OnFrameworkInitializationCompleted();
        Main.Updates.Start();
    }

    private static async Task StartShareThenConnectAsync(MainViewModel main, bool autoConnect)
    {
        await main.Sharing.StartShareCommand.ExecuteAsync(null);
        if (!autoConnect)
            return;
        // The host needs a moment to bind the port and apply the permanent
        // password before a same-process loopback connect can authenticate.
        await Task.Delay(2500);
        await main.ConnectNewSessionAsync();
    }
}
