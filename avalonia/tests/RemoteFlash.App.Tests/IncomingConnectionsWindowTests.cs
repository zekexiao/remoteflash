using Avalonia;
using RemoteFlash.App.Views;
using Xunit;

namespace RemoteFlash.App.Tests;

public class IncomingConnectionsWindowTests
{
    [Theory]
    [InlineData(176, 42, null, 644, 340)]
    [InlineData(176, 42, 320, 644, 320)]
    [InlineData(476, 240, 320, 344, 320)]
    [InlineData(476, 240, 600, 344, 400)]
    [InlineData(176, 42, 600, 644, 598)]
    [InlineData(476, 240, 0, 344, 40)]
    public void DockKeepsRightEdgeAndClampsPreferredHeight(int width, int height, int? preferredY, int x, int y)
    {
        var workArea = new PixelRect(20, 40, 800, 600);
        Assert.Equal(new PixelPoint(x, y), IncomingConnectionsWindow.DockedPosition(workArea, width, height, preferredY));
    }
}
