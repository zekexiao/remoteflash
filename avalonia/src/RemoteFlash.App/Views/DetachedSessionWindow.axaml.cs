using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App.Views;

// Hosts one session's SessionView outside the main window. Closing the window
// is a dock request: the view returns to the main window's tab area and the
// session keeps running. Only a session that ended (or app shutdown) lets the
// window actually close.
public partial class DetachedSessionWindow : Window
{
    private SessionViewModel? _session;
    private bool _forceClose;

    public DetachedSessionWindow()
    {
        InitializeComponent();
    }

    internal void Attach(SessionViewModel session, Control view)
    {
        _session = session;
        DataContext = session;
        SessionSlot.Content = view;
    }

    // Drops the session view so it can be re-hosted elsewhere without two
    // parents claiming it.
    internal void ReleaseView() => SessionSlot.Content = null;

    internal void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    internal void RequestDisconnect()
    {
        if (_session is not { } session)
            return;
        if (!session.InSession)
        {
            session.CancelPendingConnect();
            return;
        }
        ConfirmOverlay.IsVisible = true;
    }

    private void ConfirmCancel_Click(object? sender, RoutedEventArgs e)
    {
        ConfirmOverlay.IsVisible = false;
    }

    private void ConfirmDisconnect_Click(object? sender, RoutedEventArgs e)
    {
        ConfirmOverlay.IsVisible = false;
        if (_session is { } session)
            _ = session.CloseSessionAsync(false);
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_forceClose && _session?.DetachedWindow is not null &&
            e.CloseReason is not (WindowCloseReason.ApplicationShutdown or
                WindowCloseReason.OSShutdown or WindowCloseReason.OwnerWindowClosing))
        {
            e.Cancel = true;
            var session = _session;
            Dispatcher.UIThread.Post(() => session.Main.DockSession(session));
            return;
        }
        base.OnClosing(e);
    }
}
