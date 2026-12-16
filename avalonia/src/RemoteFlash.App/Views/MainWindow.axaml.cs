using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App.Views;

public partial class MainWindow : Window
{
    private bool _exitRequested;
    private IInputElement? _focusBeforeExitConfirmation;

    public MainWindow()
    {
        InitializeComponent();
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Logoff, system shutdown and RequestExit (tray, update or installer)
        // must go through even while the confirmation is open.
        if (!IsUserClose(e.CloseReason, _exitRequested))
        {
            if (ExitConfirmOverlay.IsVisible)
                HideExitConfirmation(restoreFocus: false);
            base.OnClosing(e);
            return;
        }
        // A repeated close request must not stack another prompt or bypass the
        // answer still pending.
        if (ExitConfirmOverlay.IsVisible)
        {
            e.Cancel = true;
            return;
        }
        if (NeedsExitConfirmation(e.CloseReason, _exitRequested, ViewModel?.HasSessions == true))
        {
            e.Cancel = true;
            ShowExitConfirmation();
            return;
        }
        // With no session there is nothing to disconnect: Windows still keeps
        // the old close-to-tray behavior, while other platforms close as before.
        if (HidesToTray(e.CloseReason, _exitRequested, OperatingSystem.IsWindows()))
        {
            e.Cancel = true;
            Hide();
            return;
        }
        base.OnClosing(e);
    }

    internal static bool IsUserClose(WindowCloseReason reason, bool exitRequested) =>
        !exitRequested &&
        reason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown);

    internal static bool NeedsExitConfirmation(WindowCloseReason reason, bool exitRequested, bool hasSessions) =>
        IsUserClose(reason, exitRequested) && hasSessions;

    // The close button keeps the empty control center in the tray; when a
    // session exists the confirmation above owns the close instead. Shutdown
    // requests (logoff, or Restart Manager closing the app for an installer or
    // uninstaller) must go through, or Windows reports the client as refusing
    // to close.
    internal static bool HidesToTray(WindowCloseReason reason, bool exitRequested, bool isWindows) =>
        isWindows && !exitRequested &&
        reason is not (WindowCloseReason.ApplicationShutdown or WindowCloseReason.OSShutdown);

    private void ShowExitConfirmation()
    {
        if (!ExitConfirmOverlay.IsVisible)
            _focusBeforeExitConfirmation = FocusManager?.GetFocusedElement();
        if (ViewModel is { } viewModel)
            viewModel.ExitConfirmationVisible = true;
        ExitConfirmOverlay.IsVisible = true;
        if (WindowState == WindowState.Minimized)
            WindowState = WindowState.Normal;
        Show();
        Activate();
        // Moving focus off the session video runs the view's existing
        // LostFocus handler, which drops keyboard capture and releases every
        // held remote key. Post once more in case activation was asynchronous.
        ExitCancelButton.Focus();
        Dispatcher.UIThread.Post(() =>
        {
            if (ExitConfirmOverlay.IsVisible)
                ExitCancelButton.Focus();
        }, DispatcherPriority.Input);
    }

    private void HideExitConfirmation(bool restoreFocus)
    {
        ExitConfirmOverlay.IsVisible = false;
        if (ViewModel is { } viewModel)
            viewModel.ExitConfirmationVisible = false;
        var previous = _focusBeforeExitConfirmation;
        _focusBeforeExitConfirmation = null;
        if (restoreFocus && previous is { } target)
            target.Focus();
    }

    private void ExitConfirm_Click(object? sender, RoutedEventArgs e)
    {
        if (!ExitConfirmOverlay.IsVisible)
            return;
        HideExitConfirmation(restoreFocus: false);
        RequestExit();
    }

    private void ExitCancel_Click(object? sender, RoutedEventArgs e)
    {
        if (!ExitConfirmOverlay.IsVisible)
            return;
        HideExitConfirmation(restoreFocus: true);
    }

    public void ShowFromTray()
    {
        Show();
        WindowState = WindowState.Normal;
        Activate();
    }

    public void RequestExit()
    {
        if (ExitConfirmOverlay.IsVisible)
            HideExitConfirmation(restoreFocus: false);
        _exitRequested = true;
        DesktopTray.Detach();
        Close();
    }
}
