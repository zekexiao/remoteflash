using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using RemoteFlash.App.Controls;
using RemoteFlash.App.Views;
using Xunit;

namespace RemoteFlash.App.Tests;

[CollectionDefinition(nameof(SessionKeyboardPanelTests), DisableParallelization = true)]
[Collection(nameof(SessionKeyboardPanelTests))]
public sealed class SessionKeyboardPanelTests
{
    [Theory]
    [InlineData("FullKeyboardButton", false)]
    [InlineData("ShortcutsButton", true)]
    public Task ToolbarButtonOpensAndCollapsesItsPanel(string buttonName, bool shortcuts) => RunOnUiThread(() =>
    {
        var view = new SessionView();
        var panel = view.FindControl<Border>("KeyboardPanelContainer")!;

        Assert.False(panel.IsVisible);
        Click(view, buttonName);
        Assert.True(panel.IsVisible);
        Assert.Equal(shortcuts, view.FindControl<VirtualKeyboardView>("KeyboardPanel")!.ShowShortcuts);
        Click(view, buttonName);
        Assert.False(panel.IsVisible);
    });

    [Fact]
    public Task SwitchingPanelsKeepsTheCloseButtonAvailable() => RunOnUiThread(() =>
    {
        var view = new SessionView();
        var panel = view.FindControl<Border>("KeyboardPanelContainer")!;

        Click(view, "FullKeyboardButton");
        Click(view, "ShortcutsButton");
        Assert.True(panel.IsVisible);
        Assert.True(view.FindControl<VirtualKeyboardView>("KeyboardPanel")!.ShowShortcuts);
        Click(view, "CloseKeyboardPanelButton");
        Assert.False(panel.IsVisible);
    });

    [Fact]
    public Task BackOnlyClosesTheKeyboardPanelInAVisibleSession() => RunOnUiThread(() =>
    {
        var view = new SessionView();
        var panel = view.FindControl<Border>("KeyboardPanelContainer")!;
        Click(view, "FullKeyboardButton");

        view.IsVisible = false;
        var hidden = new RoutedEventArgs(TopLevel.BackRequestedEvent);
        view.OnBackRequested(null, hidden);
        Assert.False(hidden.Handled);
        Assert.True(panel.IsVisible);

        view.IsVisible = true;
        var open = new RoutedEventArgs(TopLevel.BackRequestedEvent);
        view.OnBackRequested(null, open);
        Assert.True(open.Handled);
        Assert.False(panel.IsVisible);

        var closed = new RoutedEventArgs(TopLevel.BackRequestedEvent);
        view.OnBackRequested(null, closed);
        Assert.False(closed.Handled);
    });

    private static async Task RunOnUiThread(Action action)
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(Application));
        await session.Dispatch(action, CancellationToken.None);
    }

    private static void Click(SessionView view, string buttonName) =>
        view.FindControl<Button>(buttonName)!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
