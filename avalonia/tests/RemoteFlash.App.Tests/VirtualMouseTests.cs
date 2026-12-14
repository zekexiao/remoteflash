using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Layout;
using RemoteFlash.App.Controls;
using RemoteFlash.App.Views;
using Xunit;

namespace RemoteFlash.App.Tests;

// Headless sessions must not run alongside other UI test collections.
[CollectionDefinition(nameof(VirtualMouseTests), DisableParallelization = true)]
[Collection(nameof(VirtualMouseTests))]
public sealed class VirtualMouseTests
{
    private sealed class Sink : IVirtualMouseSink
    {
        public List<string> Events { get; } = [];
        public void Move(double x, double y) => Events.Add($"move {x:0.###},{y:0.###}");
        public void Button(int button, bool down, double x, double y) => Events.Add($"{(down ? "down" : "up")} {button}");
        public void Wheel(int dx, int dy, double x, double y) => Events.Add($"wheel {dx},{dy}");
        public IEnumerable<string> Buttons => Events.Where(e => e.StartsWith("down") || e.StartsWith("up"));
        public (int X, int Y) WheelTotal => Events.Where(e => e.StartsWith("wheel"))
            .Select(e => e[6..].Split(',').Select(int.Parse).ToArray())
            .Aggregate((X: 0, Y: 0), (sum, d) => (sum.X + d[0], sum.Y + d[1]));
    }

    private static (VirtualMouse Mouse, Sink Sink) Create()
    {
        var sink = new Sink();
        var mouse = new VirtualMouse(sink);
        mouse.SetPictureSize(new Size(1000, 500));
        return (mouse, sink);
    }

    [Fact]
    public void DraggingMovesThePointerRelativelyWithoutClicking()
    {
        var (mouse, sink) = Create();
        mouse.TouchDown(1, new Point(100, 100), 0);
        mouse.TouchMove(1, new Point(150, 100), 30);
        mouse.TouchMove(1, new Point(200, 150), 60);
        mouse.TouchUp(1, new Point(200, 150), 90);

        Assert.Empty(sink.Buttons);
        Assert.Equal(0.5 + 100 * VirtualMouse.Speed / 1000, mouse.X, 6);
        Assert.Equal(0.5 + 50 * VirtualMouse.Speed / 500, mouse.Y, 6);
        Assert.Equal($"move {mouse.X:0.###},{mouse.Y:0.###}", sink.Events[^1]);
    }

    [Fact]
    public void PointerStaysInsideThePicture()
    {
        var (mouse, _) = Create();
        mouse.TouchDown(1, new Point(0, 0), 0);
        mouse.TouchMove(1, new Point(5000, -5000), 30);
        Assert.Equal(1, mouse.X);
        Assert.Equal(0, mouse.Y);
    }

    [Fact]
    public void TapClicksAtThePointerNotTheFinger()
    {
        var (mouse, sink) = Create();
        mouse.SetPosition(0.25, 0.75);
        mouse.TouchDown(1, new Point(900, 50), 0);
        mouse.TouchUp(1, new Point(902, 51), 100);

        Assert.Equal(["down 0", "up 0"], sink.Buttons);
        Assert.Equal(0.25, mouse.X);
        Assert.Equal(0.75, mouse.Y);
    }

    [Fact]
    public void LongPressRightClicks()
    {
        var (mouse, sink) = Create();
        mouse.TouchDown(1, new Point(10, 10), 0);
        mouse.TouchUp(1, new Point(10, 10), VirtualMouse.LongPressMs + 10);
        Assert.Equal(["down 1", "up 1"], sink.Buttons);
    }

    [Fact]
    public void TwoFingerTapRightClicks()
    {
        var (mouse, sink) = Create();
        mouse.TouchDown(1, new Point(10, 10), 0);
        mouse.TouchDown(2, new Point(60, 10), 20);
        mouse.TouchUp(2, new Point(60, 10), 120);
        mouse.TouchUp(1, new Point(10, 10), 130);
        Assert.Equal(["down 1", "up 1"], sink.Buttons);
    }

    [Fact]
    public void DoubleTapSendsTwoClicks()
    {
        var (mouse, sink) = Create();
        mouse.TouchDown(1, new Point(10, 10), 0);
        mouse.TouchUp(1, new Point(10, 10), 80);
        mouse.TouchDown(1, new Point(12, 12), 200);
        mouse.TouchUp(1, new Point(12, 12), 260);
        Assert.Equal(["down 0", "up 0", "down 0", "up 0"], sink.Buttons);
    }

    [Fact]
    public void TapThenDragHoldsTheLeftButton()
    {
        var (mouse, sink) = Create();
        mouse.TouchDown(1, new Point(10, 10), 0);
        mouse.TouchUp(1, new Point(10, 10), 80);
        mouse.TouchDown(1, new Point(12, 12), 200);
        mouse.TouchMove(1, new Point(112, 12), 260);
        Assert.True(mouse.IsHeld(VirtualMouse.Left));
        mouse.TouchUp(1, new Point(112, 12), 400);

        Assert.Equal(["down 0", "up 0", "down 0", "up 0"], sink.Buttons);
        Assert.False(mouse.IsHeld(VirtualMouse.Left));
        var press = sink.Events.LastIndexOf("down 0");
        Assert.Contains(sink.Events.Skip(press), e => e.StartsWith("move"));
    }

    [Fact]
    public void LateSecondTapIsJustAMove()
    {
        var (mouse, sink) = Create();
        mouse.TouchDown(1, new Point(10, 10), 0);
        mouse.TouchUp(1, new Point(10, 10), 80);
        mouse.TouchDown(1, new Point(12, 12), 80 + VirtualMouse.DoubleTapMs + 100);
        mouse.TouchMove(1, new Point(112, 12), 1000);
        mouse.TouchUp(1, new Point(112, 12), 1100);
        Assert.Equal(["down 0", "up 0"], sink.Buttons);
    }

    [Fact]
    public void TwoFingersScrollLikeAPhone()
    {
        var (mouse, sink) = Create();
        mouse.TouchDown(1, new Point(100, 300), 0);
        mouse.TouchDown(2, new Point(200, 300), 10);
        for (var i = 1; i <= 10; i++)
        {
            mouse.TouchMove(1, new Point(100, 300 - i * 12), (ulong)(10 + i * 16));
            mouse.TouchMove(2, new Point(200, 300 - i * 12), (ulong)(10 + i * 16));
        }
        mouse.TouchUp(1, new Point(100, 180), 400);
        mouse.TouchUp(2, new Point(200, 180), 410);

        Assert.Empty(sink.Buttons);
        Assert.DoesNotContain(sink.Events, e => e.StartsWith("move"));
        // Fingers up 120 px scroll the page down by 5 notches.
        Assert.Equal((0, -5 * 120), sink.WheelTotal);
    }

    [Fact]
    public void PanelButtonsHoldUntilReleasedAndResetLetsGo()
    {
        var (mouse, sink) = Create();
        mouse.PressButton(VirtualMouse.Left, true);
        mouse.PressButton(VirtualMouse.Left, true);
        mouse.TouchDown(1, new Point(0, 0), 0);
        mouse.TouchMove(1, new Point(100, 0), 50);
        mouse.TouchUp(1, new Point(100, 0), 400);
        mouse.PressButton(VirtualMouse.Right, true);
        mouse.Reset();

        Assert.Equal(["down 0", "down 1", "up 0", "up 1"], sink.Buttons.Order());
        Assert.Equal(4, sink.Buttons.Count());
    }

    [Fact]
    public void PanelWheelTurnsLikeAMouseWheel()
    {
        var (mouse, sink) = Create();
        mouse.WheelBy(VirtualMouse.PixelsPerNotch / 2);
        mouse.WheelBy(VirtualMouse.PixelsPerNotch / 2);
        Assert.Equal((0, -120), sink.WheelTotal);
    }

    [Fact]
    public void DraggingTheMouseMovesThePointerWithTheFinger()
    {
        var (mouse, sink) = Create();
        mouse.DragBy(new Vector(100, -50));
        Assert.Equal(0.6, mouse.X, 6);
        Assert.Equal(0.4, mouse.Y, 6);
        Assert.Empty(sink.Buttons);
        Assert.Equal("move 0.6,0.4", sink.Events[^1]);
    }

    [Fact]
    public void MoreMenuItemTogglesTheVirtualMouse()
    {
        bool? set = null;
        var item = SessionView.CreateVirtualMouseMenuItem(false, true, on => set = on);
        Assert.Equal(Strings.VirtualMouse, item.Header);
        Assert.False(item.IsChecked);
        item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
        Assert.True(set);

        var off = SessionView.CreateVirtualMouseMenuItem(true, false, _ => { });
        Assert.True(off.IsChecked);
        Assert.False(off.IsEnabled);
    }

    [Fact]
    public Task BackTurnsTheVirtualMouseOff() => RunOnUiThread(() =>
    {
        var view = new SessionView();
        var panel = view.FindControl<VirtualMouseView>("VirtualMousePanel")!;

        view.SetVirtualMouse(true);
        Assert.True(view.VirtualMouseOn);

        var back = new RoutedEventArgs(TopLevel.BackRequestedEvent);
        view.OnBackRequested(null, back);
        Assert.True(back.Handled);
        Assert.False(view.VirtualMouseOn);
        Assert.False(panel.IsVisible);
    });

    [Fact]
    public Task MouseKeepsItsOffsetFromThePointer() => RunOnUiThread(() =>
    {
        var panel = new VirtualMouseView { HorizontalAlignment = HorizontalAlignment.Left, VerticalAlignment = VerticalAlignment.Top };
        var window = new Window { Width = 800, Height = 400, Content = panel };
        window.Show();
        panel.Measure(Size.Infinity);
        panel.Arrange(new Rect(panel.DesiredSize));
        Assert.True(panel.Bounds.Height > 100);
        var area = new Size(800, 400);
        var gap = VirtualMouseView.Gap;

        panel.PlaceNear(new Point(100, 100), area);
        Assert.Equal(new Vector(100 + gap, 100 + gap), panel.Offset);
        Assert.Equal(default, panel.Pan);
        panel.PlaceNear(new Point(300, 150), area);
        Assert.Equal(new Vector(300 + gap, 150 + gap), panel.Offset);

        // Near the edges the picture pans up/left instead of the card flipping.
        var size = panel.Bounds.Size;
        panel.PlaceNear(new Point(790, 390), area);
        Assert.Equal(new Vector(800 - size.Width - gap - 790, 400 - size.Height - gap - 390), panel.Pan);
        Assert.Equal(new Vector(800 - size.Width, 400 - size.Height), panel.Offset);
        Assert.Equal(1, panel.Scale);

        panel.PlaceNear(new Point(100, 50), new Size(800, 100));
        Assert.True(panel.Scale < 1);
        Assert.Equal(-50, panel.Pan.Y);
        Assert.Equal(0, panel.Offset.Y);
    });

    private static async Task RunOnUiThread(Action action)
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(Application));
        await session.Dispatch(action, CancellationToken.None);
    }
}
