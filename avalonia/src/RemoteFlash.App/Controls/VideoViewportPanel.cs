using Avalonia;
using Avalonia.Controls;

namespace RemoteFlash.App.Controls;

public sealed class VideoViewportPanel : Decorator
{
    private PixelSize _frame;
    private PixelPoint _scroll;
    private bool _actualSize;
    private double _scaling = 1;

    internal VideoViewportGeometry Geometry { get; private set; }
    internal double Scaling { get; private set; } = 1;
    internal event EventHandler? GeometryChanged;

    internal void Update(PixelSize frame, bool actualSize, PixelPoint scroll, double scaling)
    {
        if ((_frame, _actualSize, _scroll, _scaling) == (frame, actualSize, scroll, scaling))
            return;

        (_frame, _actualSize, _scroll, _scaling) = (frame, actualSize, scroll, scaling);
        InvalidateArrange();
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        Child?.Measure(availableSize);
        // Fill the viewport; ArrangeOverride centers the picture inside it.
        return new Size(
            double.IsInfinity(availableSize.Width) ? Child?.DesiredSize.Width ?? 0 : availableSize.Width,
            double.IsInfinity(availableSize.Height) ? Child?.DesiredSize.Height ?? 0 : availableSize.Height);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        if (Child is not { } child)
            return finalSize;

        var viewport = new PixelSize((int)Math.Round(finalSize.Width * _scaling),
            (int)Math.Round(finalSize.Height * _scaling));
        var hasFrame = _frame.Width > 0 && _frame.Height > 0;
        var geometry = VideoViewportGeometry.Create(viewport, hasFrame ? _frame : new PixelSize(16, 9),
            hasFrame && _actualSize, _scroll);
        var visible = geometry.Visible;
        child.Arrange(new Rect(visible.X / _scaling, visible.Y / _scaling,
            visible.Width / _scaling, visible.Height / _scaling));

        if (child is ContentControl { Content: INativeVideoViewport native })
        {
            var picture = geometry.Picture;
            native.SetPictureBounds(new PixelRect(picture.X - visible.X, picture.Y - visible.Y,
                picture.Width, picture.Height), _scaling);
        }

        if (Geometry != geometry || Scaling != _scaling)
        {
            Geometry = geometry;
            Scaling = _scaling;
            GeometryChanged?.Invoke(this, EventArgs.Empty);
        }
        return finalSize;
    }
}
