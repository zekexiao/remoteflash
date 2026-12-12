using Avalonia.Controls;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App.Views;

// The desktop window of the file transfer page. It owns no session state: the
// page asks the session's native controller for the listing and the queue, so
// closing the window leaves the session running (the same rule the detached
// session window follows) and the session page can open it again.
public partial class FileTransferWindow : Window
{
    private FileTransferViewModel? _viewModel;
    private bool _forceClose;

    public FileTransferWindow()
    {
        InitializeComponent();
    }

    // The session this window browses. The main view model uses it to close
    // the window when the session ends.
    internal SessionViewModel? Session { get; private set; }

    internal void Attach(SessionViewModel session)
    {
        Session = session;
        _viewModel = new FileTransferViewModel(session);
        DataContext = _viewModel;
        Title = $"{Strings.FileTransfer} · {session.TabTitle}";
    }

    // The session ended or the app is going away: the window goes with it.
    internal void ForceClose()
    {
        _forceClose = true;
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_forceClose && e.CloseReason is not (WindowCloseReason.ApplicationShutdown or
            WindowCloseReason.OSShutdown or WindowCloseReason.OwnerWindowClosing))
        {
            // A user close ends the page, never the session: the polling stops
            // and the session keeps running in its tab.
            _viewModel?.StopPolling();
        }
        _viewModel?.Dispose();
        _viewModel = null;
        base.OnClosing(e);
    }
}
