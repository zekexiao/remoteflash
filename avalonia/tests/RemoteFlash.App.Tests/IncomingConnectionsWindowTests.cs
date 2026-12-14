using Avalonia;
using RemoteFlash.App.Views;
using Xunit;

namespace RemoteFlash.App.Tests;

public class IncomingConnectionsWindowTests
{
    [Theory]
    [InlineData(0, 42, null, 644, 340)]
    [InlineData(0, 42, 320, 644, 320)]
    [InlineData(300, 240, 320, 344, 320)]
    [InlineData(300, 240, 600, 344, 400)]
    [InlineData(0, 42, 600, 644, 598)]
    [InlineData(300, 240, 0, 344, 40)]
    public void DockKeepsTabAtRightEdgeAndPanelImmediatelyToItsLeft(int panelWidth, int height, int? preferredY,
        int panelX, int y)
    {
        var workArea = new PixelRect(20, 40, 800, 600);
        var (tab, panel) = IncomingConnectionsWindow.DockedPositions(workArea, 176, panelWidth, height, preferredY);
        Assert.Equal(new PixelPoint(644, y), tab);
        Assert.Equal(new PixelPoint(panelX, y), panel);
    }
}
