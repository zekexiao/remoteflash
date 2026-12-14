using Avalonia;

namespace RemoteFlash.App.Controls;

public interface INativeVideoViewport
{
    void SetPictureBounds(PixelRect picture, double scaling);
}

internal readonly record struct VideoViewportGeometry(PixelRect Picture, PixelRect Visible, PixelSize ScrollRange)
{
    public static VideoViewportGeometry Create(PixelSize viewport, PixelSize frame, bool actualSize, PixelPoint scroll)
    {
        if (viewport.Width < 1 || viewport.Height < 1 || frame.Width < 1 || frame.Height < 1)
            return default;

        var width = frame.Width;
        var height = frame.Height;
        if (!actualSize)
        {
            var fit = Math.Min((double)viewport.Width / width, (double)viewport.Height / height);
            width = Math.Max(1, (int)Math.Round(width * fit));
            height = Math.Max(1, (int)Math.Round(height * fit));
        }

        var overflowX = Math.Max(0, width - viewport.Width);
        var overflowY = Math.Max(0, height - viewport.Height);
        var x = overflowX == 0 ? (viewport.Width - width) / 2 : -Math.Clamp(scroll.X, 0, overflowX);
        var y = overflowY == 0 ? (viewport.Height - height) / 2 : -Math.Clamp(scroll.Y, 0, overflowY);
        return new(new PixelRect(x, y, width, height),
            new PixelRect(Math.Max(0, x), Math.Max(0, y), Math.Min(width, viewport.Width), Math.Min(height, viewport.Height)),
            new PixelSize(overflowX, overflowY));
    }

    public Point? MapPointer(Point point, double scaling) =>
        Picture.Width == 0 || Picture.Height == 0 ? null : new Point(
            Math.Clamp((point.X * scaling - Picture.X) / Math.Max(1, Picture.Width - 1), 0, 1),
            Math.Clamp((point.Y * scaling - Picture.Y) / Math.Max(1, Picture.Height - 1), 0, 1));

    public Point MapCursor(double x, double y, double scaling) =>
        new((Picture.X + Math.Round(x * Math.Max(0, Picture.Width - 1), MidpointRounding.AwayFromZero)) / scaling,
            (Picture.Y + Math.Round(y * Math.Max(0, Picture.Height - 1), MidpointRounding.AwayFromZero)) / scaling);
}
