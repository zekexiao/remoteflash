using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using RemoteFlash.App.ViewModels;
using RemoteFlash.App.Views;
using Xunit;

namespace RemoteFlash.App.Tests;

// Headless sessions must not run alongside other UI test collections.
[CollectionDefinition(nameof(SessionHudLayoutTests), DisableParallelization = true)]
[Collection(nameof(SessionHudLayoutTests))]
public sealed class SessionHudLayoutTests
{
    private static SessionHudState SampleState() => SessionHudState.Empty with
    {
        Target = "workshop-desktop-with-a-long-host-name",
        PathLabel = "relay-udp",
        ResolutionText = "2560×1440",
        QualityLabel = "Balanced",
        Connected = true,
        Phase = ConnectionPhase.Connected,
        FpsText = "120",
        BitrateText = "35.5M",
        RttText = "123.4ms",
        DecodeText = "12.3ms",
        LossText = "12.5%",
        LocalSummary = "v0.3.0 · 192.168.100.200 · D3D11VA (HEVC)",
        RemoteSummary = "v0.3.0 · 192.168.100.10 (203.0.113.9) · DXGI · NVENC (HEVC)",
        SystemSummary = "Host CPU 25.0% · Memory 12.5/31.9 GiB (39.2%) · Uptime 1d 02:03:04",
    };

    [Fact]
    public Task NarrowHudWrapsWithinWidthAndKeepsBindings() => RunOnUiThread(() =>
    {
        var state = SampleState();
        var (window, view) = Mount(state, 220);
        try
        {
            var root = view.FindControl<Border>("HudRoot")!;
            var title = view.FindControl<WrapPanel>("HudTitleRow")!;
            var metrics = view.FindControl<WrapPanel>("HudMetricsRow")!;
            var local = view.FindControl<WrapPanel>("HudLocalRow")!;
            var remote = view.FindControl<WrapPanel>("HudRemoteRow")!;
            var system = view.FindControl<TextBlock>("HudSystemSummary")!;

            Assert.Equal(state.Target, view.FindControl<TextBlock>("HudTargetText")!.Text);
            Assert.Equal(state.LocalSummary, view.FindControl<TextBlock>("HudLocalSummaryText")!.Text);
            Assert.Equal(state.RemoteSummary, view.FindControl<TextBlock>("HudRemoteSummaryText")!.Text);
            Assert.Equal(state.SystemSummary, system.Text);
            Assert.True(root.IsVisible && system.IsVisible);

            Assert.True(root.Bounds.Width <= 220.5, $"HUD root width {root.Bounds.Width}");
            Assert.True(system.Bounds.Width <= 220.5, $"system summary width {system.Bounds.Width}");
            foreach (var panel in new[] { title, metrics, local, remote })
            {
                Assert.True(panel.Bounds.Width <= 220.5, $"{panel.Name} width {panel.Bounds.Width}");
                Assert.True(LineCount(panel) > 1, $"{panel.Name} did not wrap at 220 px");
                foreach (var child in panel.Children)
                    Assert.True(child.Bounds.Width <= 220.5, $"{panel.Name} child {(child as Control)?.Name} width {child.Bounds.Width}");
            }
        }
        finally
        {
            window.Close();
        }
    });

    [Fact]
    public Task WideHudKeepsRowsSingleLine() => RunOnUiThread(() =>
    {
        var state = SampleState();
        var (window, view) = Mount(state, 1000);
        try
        {
            var root = view.FindControl<Border>("HudRoot")!;
            Assert.True(root.Bounds.Width <= 1000.5, $"HUD root width {root.Bounds.Width}");
            foreach (var name in new[] { "HudTitleRow", "HudMetricsRow", "HudLocalRow", "HudRemoteRow" })
            {
                var panel = view.FindControl<WrapPanel>(name)!;
                var ys = string.Join(",", panel.Children.Select(child => $"{child.Bounds.Y:0.##}:{child.Bounds.Width:0.##}"));
                Assert.True(LineCount(panel) == 1, $"{name} wrapped: {ys}");
                Assert.True(panel.Bounds.Width <= 1000.5, $"{name} width {panel.Bounds.Width}");
            }
            Assert.Equal(state.SystemSummary, view.FindControl<TextBlock>("HudSystemSummary")!.Text);
        }
        finally
        {
            window.Close();
        }
    });

    private static int LineCount(WrapPanel panel)
    {
        var lines = 0;
        var lineBottom = -1.0;
        foreach (var child in panel.Children.OrderBy(child => child.Bounds.Y))
        {
            var bounds = child.Bounds;
            if (bounds.Width <= 0 || bounds.Height <= 0)
                continue;
            if (lines == 0 || bounds.Y >= lineBottom - 0.01)
            {
                ++lines;
                lineBottom = bounds.Bottom;
            }
            else
            {
                lineBottom = Math.Max(lineBottom, bounds.Bottom);
            }
        }
        return lines;
    }

    private static (Window Window, SessionHudView View) Mount(SessionHudState state, double width)
    {
        var view = new SessionHudView { DataContext = state };
        var container = new Border { Width = width, Child = view };
        var window = new Window { Width = width, Height = 900, Content = container };
        window.Show();
        container.Measure(new Size(width, double.PositiveInfinity));
        container.Arrange(new Rect(0, 0, width, container.DesiredSize.Height));
        return (window, view);
    }

    private static async Task RunOnUiThread(Action action)
    {
        await using var session = HeadlessUnitTestSession.StartNew(typeof(Application));
        await session.Dispatch(action, CancellationToken.None);
    }
}
