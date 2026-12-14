using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RemoteFlash.App.Controls;

// On-screen mouse for the virtual mouse mode, drawn next to the virtual
// pointer: left and right buttons on top that stay down while held, a middle
// pad that drags the pointer (and the mouse with it), and a wheel below that
// scrolls when dragged and middle-clicks when tapped.
public sealed class VirtualMouseView : UserControl
{
    internal const double Gap = 14;
    private const double WheelSlop = 6;
    private static readonly IBrush BodyBrush = new SolidColorBrush(Color.Parse("#E62A2C31"));
    private static readonly IBrush KeyBrush = new SolidColorBrush(Color.Parse("#26FFFFFF"));
    private static readonly IBrush KeyPressedBrush = new SolidColorBrush(Color.Parse("#990A7AFF"));
    private static readonly IBrush TextBrush = new SolidColorBrush(Color.Parse("#F2FFFFFF"));
    private static readonly IBrush MarkBrush = new SolidColorBrush(Color.Parse("#80FFFFFF"));
    private static readonly Geometry MoveGlyph = Geometry.Parse(
        "M0,-12 L-4,-7 L4,-7 Z M0,12 L-4,7 L4,7 Z M-12,0 L-7,-4 L-7,4 Z M12,0 L7,-4 L7,4 Z " +
        "M-1,-7 L1,-7 L1,7 L-1,7 Z M-7,-1 L7,-1 L7,1 L-7,1 Z");

    private readonly ScaleTransform _scale = new();
    private readonly TranslateTransform _offset = new();
    private readonly Border _body;
    private readonly Border _wheel;
    private readonly Border _hint;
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

        var left = CreateButton("MouseLeftButton", VirtualMouse.Left, new CornerRadius(40, 4, 4, 4));
        var right = CreateButton("MouseRightButton", VirtualMouse.Right, new CornerRadius(4, 40, 4, 4));
        var buttons = new Grid { ColumnDefinitions = new ColumnDefinitions("*,*"), ColumnSpacing = 3, Height = 50 };
        buttons.Children.Add(left);
        buttons.Children.Add(right);
        Grid.SetColumn(right, 1);

        var pad = new Border
        {
            Name = "MouseMovePad",
            Height = 44,
            Background = Brushes.Transparent,
            Child = new Avalonia.Controls.Shapes.Path
            {
                Data = MoveGlyph,
                Fill = MarkBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        _wheel = CreateWheel();

        var parts = new StackPanel { Spacing = 3 };
        parts.Children.Add(buttons);
        parts.Children.Add(pad);
        parts.Children.Add(_wheel);

        // The whole body drags the pointer; the buttons and wheel handle their
        // own presses first.
        _body = new Border
        {
            Name = "MouseBody",
            Width = 84,
            Background = BodyBrush,
            CornerRadius = new CornerRadius(42, 42, 36, 36),
            Padding = new Thickness(3, 3, 3, 12),
            BoxShadow = BoxShadows.Parse("0 4 14 0 #66000000"),
            Cursor = new Cursor(StandardCursorType.SizeAll),
            HorizontalAlignment = HorizontalAlignment.Left,
            Child = parts,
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

        _hint = new Border
        {
            Name = "VirtualMouseHint",
            Background = BodyBrush,
            CornerRadius = new CornerRadius(8),
            Padding = new Thickness(8, 5),
            MaxWidth = 220,
            VerticalAlignment = VerticalAlignment.Top,
            IsVisible = false,
            Child = new TextBlock
            {
                Text = Strings.VirtualMouseHint,
                FontSize = 11,
                TextWrapping = TextWrapping.Wrap,
                Foreground = TextBrush,
            },
        };

        // The hint sits beside the mouse: a phone in landscape has width to
        // spare but not height.
        var root = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };
        root.Children.Add(_body);
        root.Children.Add(_hint);
        Content = root;

        SizeChanged += (_, _) => Place();
    }

    public VirtualMouse? Mouse { get; set; }

    // How-to text shown when the mode turns on, until the mouse is first used.
    public bool HintVisible
    {
        get => _hint.IsVisible;
        set => _hint.IsVisible = value;
    }

    internal Vector Offset => new(_offset.X, _offset.Y);

    internal double Scale => _scale.ScaleX;

    // Puts the mouse just below and right of the pointer, flipping to the other
    // side near the right or bottom edge so it never covers the pointer, and
    // shrinks it when the picture is shorter than the mouse (e.g. landscape
    // with the full keyboard open) so the wheel stays reachable.
    public void PlaceNear(Point pointer, Size area)
    {
        _pointer = pointer;
        _area = area;
        Place();
    }

    private void Place()
    {
        var body = _body.Bounds.Size is { Width: > 0 } laid ? laid : _body.DesiredSize;
        var whole = Bounds.Size is { Width: > 0 } all ? all : DesiredSize;
        var size = new Size(HintVisible ? Math.Max(body.Width, whole.Width) : body.Width, body.Height);
        var scale = size.Height > 0 && _area.Height > 0 ? Math.Min(1, _area.Height / size.Height) : 1;
        _scale.ScaleX = _scale.ScaleY = scale;
        size *= scale;
        var x = _pointer.X + Gap;
        if (x + size.Width > _area.Width)
            x = _pointer.X - Gap - size.Width;
        var y = _pointer.Y + Gap;
        if (y + size.Height > _area.Height)
            y = _pointer.Y - Gap - size.Height;
        _offset.X = Math.Clamp(x, 0, Math.Max(0, _area.Width - size.Width));
        _offset.Y = Math.Clamp(y, 0, Math.Max(0, _area.Height - size.Height));
    }

    // Finger travel is measured in the parent so the mouse following the
    // pointer (or resizing as the hint collapses) is not read as a drag.
    private Visual Space => Parent as Visual ?? this;

    private void Body_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        e.Pointer.Capture(_body);
        HintVisible = false;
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

    private Border CreateButton(string name, int button, CornerRadius radius)
    {
        var key = new Border
        {
            Name = name,
            Background = KeyBrush,
            CornerRadius = radius,
            Cursor = new Cursor(StandardCursorType.Arrow),
        };
        key.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            e.Pointer.Capture(key);
            HintVisible = false;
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
        for (var i = 0; i < 5; i++)
            ridges.Children.Add(new Rectangle { Width = 12, Height = 2, Fill = MarkBrush });

        var wheel = new Border
        {
            Name = "MouseWheelStrip",
            Width = 26,
            Height = 46,
            Background = KeyBrush,
            CornerRadius = new CornerRadius(13),
            HorizontalAlignment = HorizontalAlignment.Center,
            Cursor = new Cursor(StandardCursorType.SizeNorthSouth),
            Child = ridges,
        };
        wheel.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            e.Pointer.Capture(wheel);
            HintVisible = false;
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
