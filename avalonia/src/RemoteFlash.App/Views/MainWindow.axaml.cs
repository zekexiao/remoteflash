
namespace RemoteFlash.App.Views;

public partial class MainWindow : Window
{
    private bool _exitRequested;
    private bool _closed;
    private IInputElement? _focusBeforeExitConfirmation;
    private readonly DisconnectAndMinimizeFlow _closeFlow = new();

    public MainWindow()
    {
        InitializeComponent();
        Closed += (_, _) => _closed = true;
    }

    private MainViewModel? ViewModel => DataContext as MainViewModel;

    // Confirming the close disconnects every session and then minimizes this
    // window while the process keeps running. Explicit exits and OS shutdown
    // still close normally.
    internal sealed class DisconnectAndMinimizeFlow
    {
        private bool _running;

        internal bool IsRunning => _running;

        internal async Task RunAsync(Func<Task<bool>> disconnectAll, Action minimize, Func<bool> skipMinimize)
        {
            if (_running)
                return;
            _running = true;
            try
            {
                var allDisconnected = await disconnectAll();
                if (allDisconnected && !skipMinimize())
                    minimize();
            }
            finally
            {
                _running = false;
            }
        }
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        // Logoff, system shutdown and RequestExit (tray, update or installer)
        // must go through even while the confirmation is open or a confirmed
        // disconnect is still running.
        if (!IsUserClose(e.CloseReason, _exitRequested))
        {
            if (ExitConfirmOverlay.IsVisible)
                HideExitConfirmation(restoreFocus: false);
            base.OnClosing(e);
            return;
        }
        // A repeated close request while the confirmed disconnect is still
        // running must not prompt again or bypass the pending minimize.
        if (_closeFlow.IsRunning)
        {
            if (ExitConfirmOverlay.IsVisible)
                HideExitConfirmation(restoreFocus: false);
            e.Cancel = true;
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

    private async void ExitConfirm_Click(object? sender, RoutedEventArgs e)
    {
        if (!ExitConfirmOverlay.IsVisible || _closeFlow.IsRunning)
            return;
        HideExitConfirmation(restoreFocus: false);
        try
        {
            await _closeFlow.RunAsync(
                DisconnectAllSessionsAsync,
                () => WindowState = WindowState.Minimized,
                () => _exitRequested || _closed);
        }
        catch (Exception error)
        {
            ViewModel?.ReportCloseError(error);
            Trace.TraceError($"remoteflash: close flow failed: {error}");
        }
    }

    private async Task<bool> DisconnectAllSessionsAsync()
    {
        return ViewModel is not { } viewModel || await viewModel.CloseAllSessionsForMinimizeAsync();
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
