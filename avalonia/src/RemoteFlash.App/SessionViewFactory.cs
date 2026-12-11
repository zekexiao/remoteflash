using Avalonia.Controls;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App;

// Platform heads register the view that hosts a session (SessionView on
// desktop and Android). MainViewModel binds it through
// SessionViewModel.HostedView so the same instance can move between the main
// window's tab area and a detached window.
public static class SessionViewFactory
{
    public static Func<SessionViewModel, Control>? Create { get; set; }
}
