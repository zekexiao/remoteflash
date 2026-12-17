using RemoteFlash.App.Views;

namespace RemoteFlash.App;

// Tray icon and close-to-tray for the desktop head. The control center and the
// active session share one window, so hiding it keeps the share and session
// alive until the user chooses 退出.
public static class DesktopTray
{
    private static TrayIcon? _tray;

    public static void Attach(Application application, MainWindow window)
    {
        var icon = new WindowIcon(AssetLoader.Open(new Uri("avares://RemoteFlash.App/Assets/appicon.png")));
        var open = new NativeMenuItem(Strings.OpenRemoteFlash);
        open.Click += (_, _) => window.ShowFromTray();
        var exit = new NativeMenuItem(Strings.Quit);
        exit.Click += (_, _) => window.RequestExit();

        var menu = new NativeMenu();
        menu.Items.Add(open);
        menu.Items.Add(new NativeMenuItemSeparator());
        menu.Items.Add(exit);

        var tray = new TrayIcon
        {
            Icon = icon,
            ToolTipText = "remoteflash",
            IsVisible = true,
            Menu = menu,
        };
        tray.Clicked += (_, _) => window.ShowFromTray();
        TrayIcon.SetIcons(application, new TrayIcons { tray });
        _tray = tray;
    }

    public static void Detach()
    {
        _tray?.Dispose();
        _tray = null;
    }
}
