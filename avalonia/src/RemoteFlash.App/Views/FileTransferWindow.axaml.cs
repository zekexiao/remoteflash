using Avalonia.Controls;
using System.Runtime.CompilerServices;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App.Views;

// The desktop window of the file transfer page. It owns no session state: the
// page asks the session's native controller for the listing and the queue, so
// closing the window leaves the session running (the same rule the detached
// session window follows) and the session page can open it again.
public partial class FileTransferWindow : Window
{
    private FileTransferViewModel? _viewModel;
    private static readonly ConditionalWeakTable<SessionViewModel, FileTransferViewModel> Pages = new();

    public FileTransferWindow()
    {
        InitializeComponent();
    }

    // The session this window browses. The main view model uses it to close
    // the window when the session ends.
    internal SessionViewModel? Session { get; private set; }

    // Must be awaited before Session.StopAsync clears native transfer snapshots.
    internal static Task PrepareSessionCloseAsync(SessionViewModel session) =>
        Pages.TryGetValue(session, out var page) ? page.PrepareSessionCloseAsync() : Task.CompletedTask;

    internal static void CompleteAfterNativeStop(SessionViewModel session)
    {
        if (Pages.TryGetValue(session, out var page))
            page.CompleteAfterNativeStop();
    }

    internal void Attach(SessionViewModel session)
    {
        Session = session;
        _viewModel = Pages.GetValue(session, owner =>
        {
            var page = new FileTransferViewModel(owner);
            owner.PropertyChanged += SessionChanged;
            void SessionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs e)
            {
                if (e.PropertyName != nameof(owner.InSession) || owner.InSession)
                    return;
                owner.PropertyChanged -= SessionChanged;
                Pages.Remove(owner);
                page.Dispose();
            }
            return page;
        });
        DataContext = _viewModel;
        Title = $"{Strings.FileTransfer} · {session.TabTitle}";
    }

    // The session ended or the app is going away: the window goes with it.
    internal void ForceClose()
    {
        Close();
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        base.OnClosing(e);
        if (!e.Cancel)
        {
            _viewModel?.StopPolling();
            _viewModel = null;
        }
    }
}
