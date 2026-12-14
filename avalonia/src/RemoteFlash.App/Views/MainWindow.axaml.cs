using Avalonia.Controls;

namespace RemoteFlash.App.Views;

public partial class MainWindow : Window
{
    private bool _exitRequested;

    public MainWindow()
    {
        InitializeComponent();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (HidesToTray(e.CloseReason, _exitRequested, OperatingSystem.IsWindows()))
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    // The close button keeps the share/session alive and the tray owns the real
    // exit. Shutdown requests (logoff, or Restart Manager closing the app for an
    // installer or uninstaller) must go through, or Windows reports the client
    // as refusing to close.
    internal static bool HidesToTray(WindowCloseReason reason, bool exitRequested, bool isWindows) =>
        isWindows && !exitRequested &&
        reason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown);

    public void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    public void RequestExit()
    {
        _exitRequested = true;
        DesktopTray.Detach();
        Close();
    }
}
