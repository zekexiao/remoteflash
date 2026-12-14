using Avalonia;
using RemoteFlash.App.Controls;
using Xunit;

namespace RemoteFlash.App.Tests;

public class VideoViewportGeometryTests
{
    [Fact]
    public void FitMapsPointerAndCursorThroughLetterboxAtFractionalDpi()
    {
        var geometry = VideoViewportGeometry.Create(new PixelSize(1000, 750), new PixelSize(1920, 1080),
            false, new PixelPoint(50, 100));

        Assert.Equal(new PixelRect(0, 94, 1000, 562), geometry.Picture);
        Assert.Equal(geometry.Picture, geometry.Visible);
        Assert.Equal(default, geometry.ScrollRange);
        var cursor = geometry.MapCursor(.25, .5, 1.25);
        Assert.Equal(new Point(200, 300), cursor);
        Assert.Equal(new Point(250.0 / 999, 281.0 / 561), geometry.MapPointer(cursor, 1.25));
        Assert.Equal(new Point(250.0 / 999, 0), geometry.MapPointer(new Point(200, 45), 1.25));
    }

    [Fact]
    public void ActualSizeUsesPhysicalPixelsAndBothScrollOffsets()
    {
        var geometry = VideoViewportGeometry.Create(new PixelSize(1000, 700), new PixelSize(1920, 1080),
            true, new PixelPoint(320, 170));

        Assert.Equal(new PixelRect(-320, -170, 1920, 1080), geometry.Picture);
        Assert.Equal(new PixelRect(0, 0, 1000, 700), geometry.Visible);
        Assert.Equal(new PixelSize(920, 380), geometry.ScrollRange);
        var cursor = geometry.MapCursor(.25, .5, 2);
        Assert.Equal(new Point(80, 185), cursor);
        Assert.Equal(new Point(480.0 / 1919, 540.0 / 1079), geometry.MapPointer(cursor, 2));
        Assert.Equal(80.5, geometry.MapCursor(481.0 / 1919, .5, 2).X);
    }

    [Fact]
    public void ActualSizeCentersAnAxisThatFitsAndClampsScrollOnTheOther()
    {
        var geometry = VideoViewportGeometry.Create(new PixelSize(1000, 700), new PixelSize(800, 1080),
            true, new PixelPoint(900, 700));

        Assert.Equal(new PixelRect(100, -380, 800, 1080), geometry.Picture);
        Assert.Equal(new PixelRect(100, 0, 800, 700), geometry.Visible);
        Assert.Equal(new PixelSize(0, 380), geometry.ScrollRange);
        Assert.Equal(new Point(0, 540.0 / 1079), geometry.MapPointer(new Point(10, 160), 1));
    }
}
