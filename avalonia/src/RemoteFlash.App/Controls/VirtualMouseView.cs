using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Immutable;

namespace RemoteFlash.App.Controls;

// Control card for the virtual mouse mode, drawn next to the virtual pointer:
// left and right buttons on the sides that stay down while held, a middle pad
// that drags the pointer (and the card with it), and a wheel below it that
// scrolls when dragged and middle-clicks when tapped.
public sealed class VirtualMouseView : UserControl
{
    internal const double Gap = 14;
    private const double WheelSlop = 6;
    private static readonly IBrush BodyBrush = new ImmutableSolidColorBrush(Color.Parse("#E62A2C31"));
    private static readonly IBrush KeyBrush = new ImmutableSolidColorBrush(Color.Parse("#26FFFFFF"));
    private static readonly IBrush KeyPressedBrush = new ImmutableSolidColorBrush(Color.Parse("#990A7AFF"));
    private static readonly IBrush PadBrush = new ImmutableSolidColorBrush(Color.Parse("#14FFFFFF"));
    private static readonly IBrush TextBrush = new ImmutableSolidColorBrush(Color.Parse("#F2FFFFFF"));
    private static readonly IBrush MarkBrush = new ImmutableSolidColorBrush(Color.Parse("#80FFFFFF"));
    private const string MoveGlyph =
        "M12,0 L8,5 L16,5 Z M12,24 L8,19 L16,19 Z M0,12 L5,8 L5,16 Z M24,12 L19,8 L19,16 Z " +
        "M11,5 L13,5 L13,19 L11,19 Z M5,11 L19,11 L19,13 L5,13 Z";

    private readonly ScaleTransform _scale = new();
    private readonly TranslateTransform _offset = new();
    private readonly Border _body;
    private readonly Border _wheel;
    private Point? _moveFrom;
    private IPointer? _movePointer;
    private Point? _wheelFrom;
    private double _wheelTravel;
    private Point _pointer;
    private Size _area;

    public VirtualMouseView()
    {
        RenderTransform = new TransformGroup { Children = { _scale, _offset } };
        RenderTransformOrigin = RelativePoint.TopLeft;

        var left = CreateButton("MouseLeftButton", VirtualMouse.Left, Strings.MouseLeft);
        var right = CreateButton("MouseRightButton", VirtualMouse.Right, Strings.MouseRight);
        var pad = new Border
        {
            Name = "MouseMovePad",
            Background = PadBrush,
            CornerRadius = new CornerRadius(10),
            Child = new Avalonia.Controls.Shapes.Path
            {
                Data = Geometry.Parse(MoveGlyph),
                Fill = MarkBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        _wheel = CreateWheel();

        var grid = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("40,104,40"),
            RowDefinitions = new RowDefinitions("68,32"),
            ColumnSpacing = 4,
            RowSpacing = 4,
        };
        grid.Children.Add(left);
        grid.Children.Add(pad);
        grid.Children.Add(_wheel);
        grid.Children.Add(right);
        Grid.SetRowSpan(left, 2);
        Grid.SetColumn(pad, 1);
        Grid.SetColumn(_wheel, 1);
        Grid.SetRow(_wheel, 1);
        Grid.SetColumn(right, 2);
        Grid.SetRowSpan(right, 2);

        // Everything but the buttons and the wheel drags the pointer.
        _body = new Border
        {
            Name = "MouseBody",
            Background = BodyBrush,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(4),
            BoxShadow = BoxShadows.Parse("0 4 14 0 #66000000"),
            Cursor = new Cursor(StandardCursorType.SizeAll),
            Child = grid,
        };
        _body.PointerPressed += Body_PointerPressed;
        _body.PointerMoved += Body_PointerMoved;
        _body.PointerReleased += (_, e) =>
        {
            if (e.Pointer != _movePointer)
                return;
            _moveFrom = null;
            e.Pointer.Capture(null);
        };
        _body.PointerCaptureLost += (_, _) => _moveFrom = null;
        Content = _body;

        SizeChanged += (_, _) => Place();
    }

    public VirtualMouse? Mouse { get; set; }

    internal Vector Offset => new(_offset.X, _offset.Y);

    internal double Scale => _scale.ScaleX;

    // How far the picture has to shift (up/left, never positive) so the card
    // fits below and right of the pointer inside the video area.
    public Vector Pan { get; private set; }

    public event Action? PanChanged;

    // Keeps the card at the same offset below and right of the pointer. Near
    // the bottom or right edge the picture pans instead of the card flipping;
    // the card only shrinks when the area is smaller than it.
    public void PlaceNear(Point pointer, Size area)
    {
        _pointer = pointer;
        _area = area;
        Place();
    }

    private void Place()
    {
        var size = _body.Bounds.Size is { Width: > 0 } laid ? laid : _body.DesiredSize;
        var scale = 1.0;
        if (size.Width > 0 && size.Height > 0 && _area.Width > 0 && _area.Height > 0)
            scale = Math.Min(1, Math.Min(_area.Width / size.Width, _area.Height / size.Height));
        _scale.ScaleX = _scale.ScaleY = scale;
        size *= scale;
        var pan = new Vector(
            Math.Max(-_pointer.X, Math.Min(0, _area.Width - (_pointer.X + Gap + size.Width))),
            Math.Max(-_pointer.Y, Math.Min(0, _area.Height - (_pointer.Y + Gap + size.Height))));
        _offset.X = Math.Clamp(_pointer.X + pan.X + Gap, 0, Math.Max(0, _area.Width - size.Width));
        _offset.Y = Math.Clamp(_pointer.Y + pan.Y + Gap, 0, Math.Max(0, _area.Height - size.Height));
        if (pan == Pan)
            return;
        Pan = pan;
        PanChanged?.Invoke();
    }

    // Finger travel is measured in the parent so the card following the
    // pointer is not read as a drag.
    private Visual Space => Parent as Visual ?? this;

    private void Body_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        e.Pointer.Capture(_body);
        _movePointer = e.Pointer;
        _moveFrom = e.GetPosition(Space);
    }

    private void Body_PointerMoved(object? sender, PointerEventArgs e)
    {
        // A finger holding a button bubbles its moves up here too.
        if (_moveFrom is not { } from || e.Pointer != _movePointer)
            return;
        var at = e.GetPosition(Space);
        _moveFrom = at;
        Mouse?.DragBy(at - from);
        e.Handled = true;
    }

    private Border CreateButton(string name, int button, string label)
    {
        var key = new Border
        {
            Name = name,
            Background = KeyBrush,
            CornerRadius = new CornerRadius(10),
            Cursor = new Cursor(StandardCursorType.Arrow),
            Child = new TextBlock
            {
                Text = label,
                FontSize = 12,
                Foreground = TextBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        key.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            e.Pointer.Capture(key);
            key.Background = KeyPressedBrush;
            Mouse?.PressButton(button, true);
        };
        void Release()
        {
            key.Background = KeyBrush;
            Mouse?.PressButton(button, false);
        }
        key.PointerReleased += (_, e) =>
        {
            e.Handled = true;
            Release();
            e.Pointer.Capture(null);
        };
        key.PointerCaptureLost += (_, _) => Release();
        return key;
    }

    private Border CreateWheel()
    {
        var ridges = new StackPanel
        {
            Spacing = 4,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        for (var i = 0; i < 3; i++)
            ridges.Children.Add(new Rectangle { Width = 12, Height = 2, Fill = MarkBrush });

        var wheel = new Border
        {
            Name = "MouseWheelStrip",
            Background = KeyBrush,
            CornerRadius = new CornerRadius(10),
            Cursor = new Cursor(StandardCursorType.SizeNorthSouth),
            Child = ridges,
        };
        wheel.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            e.Pointer.Capture(wheel);
            wheel.Background = KeyPressedBrush;
            _wheelFrom = e.GetPosition(Space);
            _wheelTravel = 0;
        };
        wheel.PointerMoved += (_, e) =>
        {
            if (_wheelFrom is not { } from)
                return;
            var at = e.GetPosition(Space);
            var dy = at.Y - from.Y;
            _wheelFrom = at;
            _wheelTravel += Math.Abs(dy);
            if (_wheelTravel > WheelSlop)
                Mouse?.WheelBy(dy);
            e.Handled = true;
        };
        wheel.PointerReleased += (_, e) =>
        {
            e.Handled = true;
            var tapped = _wheelFrom is not null && _wheelTravel <= WheelSlop;
            EndWheel();
            e.Pointer.Capture(null);
            if (tapped && Mouse is { } mouse)
            {
                mouse.PressButton(VirtualMouse.Middle, true);
                mouse.PressButton(VirtualMouse.Middle, false);
            }
        };
        wheel.PointerCaptureLost += (_, _) => EndWheel();
        return wheel;
    }

    private void EndWheel()
    {
        _wheelFrom = null;
        _wheel.Background = KeyBrush;
    }
}
