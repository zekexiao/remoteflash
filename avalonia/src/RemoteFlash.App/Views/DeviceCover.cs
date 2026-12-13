using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App.Views;

// Keep the motif stable across refreshes and identical in both device lists.
public sealed class DeviceCover : Control
{
    public static readonly StyledProperty<IBrush?> LineBrushProperty =
        AvaloniaProperty.Register<DeviceCover, IBrush?>(nameof(LineBrush));

    public IBrush? LineBrush
    {
        get => GetValue(LineBrushProperty);
        set => SetValue(LineBrushProperty, value);
    }

    private StreamGeometry[]? _bands;

    static DeviceCover() => AffectsRender<DeviceCover>(LineBrushProperty);

    public DeviceCover()
    {
        ClipToBounds = true;
        IsHitTestVisible = false;
    }

    protected override void OnDataContextChanged(EventArgs e)
    {
        base.OnDataContextChanged(e);
        _bands = null;
        InvalidateVisual();
    }

    public override void Render(DrawingContext context)
    {
        if (LineBrush is null || Bounds.Width <= 0 || Bounds.Height <= 0)
            return;
        _bands ??= CreateBands((DataContext as DeviceEntry)?.Key ?? "");
        using var clip = context.PushClip(new Rect(Bounds.Size));
        using var transform = context.PushTransform(Matrix.CreateScale(Bounds.Width / 360, Bounds.Height / 110));
        var color = (LineBrush as ISolidColorBrush)?.Color ?? Colors.Gray;
        for (var i = 0; i < _bands.Length; i++)
        {
            // Broad translucent folds leave the status label readable and avoid
            // moire at fractional display scales. All colours follow the theme.
            var fill = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops = new GradientStops
                {
                    new GradientStop(Color.FromArgb((byte)(7 + i * 2), color.R, color.G, color.B), 0),
                    new GradientStop(Color.FromArgb((byte)(22 + i * 3), color.R, color.G, color.B), .6),
                    new GradientStop(Color.FromArgb(3, color.R, color.G, color.B), 1),
                },
            };
            context.DrawGeometry(fill, null, _bands[i]);
            using var opacity = context.PushOpacity(.12);
            context.DrawGeometry(null, new Pen(LineBrush, .65), _bands[i]);
        }
    }

    private static StreamGeometry[] CreateBands(string key)
    {
        uint hash = 2166136261;
        foreach (var c in key)
            hash = unchecked((hash ^ c) * 16777619);
        var shape = (int)(hash % 4);
        var offset = (int)((hash >> 8) % 19) - 9;
        var bands = new StreamGeometry[5];
        for (var i = 0; i < bands.Length; i++)
        {
            var y = 30 + i * 19 + offset;
            var geometry = new StreamGeometry();
            using (var path = geometry.Open())
            {
                path.BeginFigure(new Point(-20, y + 20), true);
                path.CubicBezierTo(new Point(95, y + 85 - shape * 22),
                    new Point(200, y - 110 + shape * 24), new Point(380, y - 32), true);
                path.LineTo(new Point(380, 150));
                path.LineTo(new Point(-20, 150));
                path.EndFigure(true);
            }
            bands[i] = geometry;
        }
        return bands;
    }
}
