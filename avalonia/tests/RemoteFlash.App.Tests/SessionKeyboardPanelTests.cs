using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.LogicalTree;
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

    [Fact]
    public Task ComboSendsModifiersFirstAndReleasesInReverseOrder() => RunOnUiThread(() =>
    {
        var keyboard = new VirtualKeyboardView();
        var events = new List<(int Scan, bool Down)>();
        keyboard.SendKeyScan = (scan, down) => events.Add((scan, down));
        var send = KeyboardButton<Button>(keyboard, Strings.SendCombo);
        Assert.False(send.IsVisible);
        KeyboardButton<ToggleButton>(keyboard, Strings.ComboKeys).IsChecked = true;
        Assert.True(send.IsVisible);
        Assert.False(send.IsEnabled);

        Click(KeyboardButton<Button>(keyboard, "c"));
        Click(KeyboardButton<Button>(keyboard, "Ctrl"));
        Click(KeyboardButton<Button>(keyboard, "F2"));
        Click(KeyboardButton<Button>(keyboard, "Win"));
        Click(KeyboardButton<Button>(keyboard, "c"));
        Assert.False(KeyboardButton<ToggleButton>(keyboard, "c").IsChecked);
        Click(KeyboardButton<Button>(keyboard, "←"));
        Assert.True(KeyboardButton<ToggleButton>(keyboard, "←").IsChecked);
        Assert.Empty(events);
        Assert.True(send.IsEnabled);

        Click(send);
        Assert.Equal(new (int, bool)[]
        {
            (0x1D, true), (0xE05B, true), (0x3C, true), (0xE04B, true),
            (0xE04B, false), (0x3C, false), (0xE05B, false), (0x1D, false),
        }, events);
        Assert.False(send.IsEnabled);
        Assert.All(keyboard.GetLogicalDescendants().OfType<ToggleButton>()
            .Where(button => !Equals(button.Content, Strings.ComboKeys)), button => Assert.False(button.IsChecked));

        events.Clear();
        Click(KeyboardButton<Button>(keyboard, "Alt"));
        Click(send);
        Assert.Equal(new[] { (0x38, true), (0x38, false) }, events);
    });

    [Fact]
    public Task FullKeyboardUsesStandardRowsWithNoDuplicateKeys() => RunOnUiThread(() =>
    {
        var keyboard = new VirtualKeyboardView();
        string[][] expected =
        [
            ["Esc", "Del"],
            ["`", "1", "2", "3", "4", "5", "6", "7", "8", "9", "0", "-", "=", "⌫"],
            ["Tab", "q", "w", "e", "r", "t", "y", "u", "i", "o", "p", "[", "]", "\\"],
            ["Caps", "a", "s", "d", "f", "g", "h", "j", "k", "l", ";", "'", "⏎"],
            ["Shift", "z", "x", "c", "v", "b", "n", "m", ",", ".", "/"],
            ["Ctrl", "Win", "Alt", "Space"],
        ];
        var keys = keyboard.GetLogicalDescendants().OfType<ToggleButton>()
            .Where(button => button.Parent is Grid).ToArray();
        Assert.Equal(expected.Sum(row => row.Length), keys.Length);
        for (var row = 0; row < expected.Length; row++)
            Assert.Equal(expected[row], keys.Where(button => Grid.GetRow(button) == row)
                .OrderBy(Grid.GetColumn).Select(button => (string)button.Content!));
        foreach (var label in new[] { "Shift", "⏎", "⌫" })
            Assert.Single(keyboard.GetLogicalDescendants().OfType<ToggleButton>(), button => Equals(button.Content, label));
    });

    [Fact]
    public Task TurningComboOffDiscardsSelection() => RunOnUiThread(() =>
    {
        var keyboard = new VirtualKeyboardView();
        var events = new List<(int Scan, bool Down)>();
        keyboard.SendKeyScan = (scan, down) => events.Add((scan, down));
        var mode = KeyboardButton<ToggleButton>(keyboard, Strings.ComboKeys);
        var shift = KeyboardButton<ToggleButton>(keyboard, "Shift");
        var c = KeyboardButton<ToggleButton>(keyboard, "c");

        mode.IsChecked = true;
        Click(shift);
        Assert.True(shift.IsChecked);
        Click(shift);
        Assert.False(shift.IsChecked);
        Click(shift);
        Click(c);
        mode.IsChecked = false;
        Assert.Empty(events);
        Assert.False(shift.IsChecked);
        Assert.False(c.IsChecked);
        Assert.False(KeyboardButton<Button>(keyboard, Strings.SendCombo).IsVisible);

        Click(c);
        Assert.Equal(new[] { (0x2E, true), (0x2E, false) }, events);
    });

    [Theory]
    [InlineData("Ctrl", 0x1D)]
    [InlineData("Shift", 0x2A)]
    [InlineData("Alt", 0x38)]
    [InlineData("Win", 0xE05B)]
    public Task ModifierTapSendsStandaloneKeyWhenComboIsOff(string label, int scan) => RunOnUiThread(() =>
    {
        var keyboard = new VirtualKeyboardView();
        var events = new List<(int Scan, bool Down)>();
        keyboard.SendKeyScan = (key, down) => events.Add((key, down));
        var buttons = keyboard.GetLogicalDescendants().OfType<ToggleButton>()
            .Where(button => Equals(button.Content, label)).ToArray();
        Assert.NotEmpty(buttons);

        var modifier = buttons[0];
        modifier.IsChecked = true;
        Click(modifier);
        Assert.Equal(new[] { (scan, true), (scan, false) }, events);
        Assert.All(buttons, button => Assert.False(button.IsChecked));

        events.Clear();
        Click(KeyboardButton<Button>(keyboard, "c"));
        Assert.Equal(new[] { (0x2E, true), (0x2E, false) }, events);
    });

    [Theory]
    [InlineData("CloseKeyboardPanelButton")]
    [InlineData("ShortcutsButton")]
    public Task LeavingFullKeyboardDiscardsComboSelection(string buttonName) => RunOnUiThread(() =>
    {
        var view = new SessionView();
        Click(view, "FullKeyboardButton");
        var keyboard = view.FindControl<VirtualKeyboardView>("KeyboardPanel")!;
        var events = new List<(int Scan, bool Down)>();
        keyboard.SendKeyScan = (scan, down) => events.Add((scan, down));
        var mode = KeyboardButton<ToggleButton>(keyboard, Strings.ComboKeys);
        var win = KeyboardButton<ToggleButton>(keyboard, "Win");
        mode.IsChecked = true;
        Click(win);
        Assert.True(win.IsChecked);

        Click(view, buttonName);
        Assert.Empty(events);
        Assert.False(mode.IsChecked);
        Assert.False(win.IsChecked);
        Click(view, "FullKeyboardButton");
        mode.IsChecked = true;
        Assert.False(KeyboardButton<Button>(keyboard, Strings.SendCombo).IsEnabled);
    });

    private static T KeyboardButton<T>(VirtualKeyboardView keyboard, string label) where T : Button =>
        keyboard.GetLogicalDescendants().OfType<T>().Single(button => Equals(button.Content, label));

    private static void Click(Button button) => button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
}
