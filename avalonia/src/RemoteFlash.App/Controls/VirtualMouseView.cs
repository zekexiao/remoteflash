using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;

namespace RemoteFlash.App.Controls;

// Floating mouse for the virtual mouse mode: left and right buttons that stay
// down while held (so another finger can drag on the picture), a wheel strip
// that scrolls when dragged and middle-clicks when tapped, and a grip that
// moves the panel out of the way within its parent.
public sealed class VirtualMouseView : UserControl
{
    private const double WheelSlop = 6;
    private static readonly IBrush PanelBrush = new SolidColorBrush(Color.Parse("#D91C1D21"));
    private static readonly IBrush KeyBrush = new SolidColorBrush(Color.Parse("#2EFFFFFF"));
    private static readonly IBrush KeyPressedBrush = new SolidColorBrush(Color.Parse("#990A7AFF"));
    private static readonly IBrush TextBrush = new SolidColorBrush(Color.Parse("#F2FFFFFF"));
    private static readonly IBrush GripBrush = new SolidColorBrush(Color.Parse("#66FFFFFF"));

    private readonly TranslateTransform _offset = new();
    private readonly Border _wheel;
    private readonly TextBlock _hint;
    private Point? _gripFrom;
    private Point? _wheelFrom;
    private double _wheelTravel;

    public VirtualMouseView()
    {
        RenderTransform = _offset;
        Width = 188;

        var grip = new Border
        {
            Name = "MouseGrip",
            Background = Brushes.Transparent,
            Height = 26,
            Cursor = new Cursor(StandardCursorType.SizeAll),
            Child = new Border
            {
                Width = 44,
                Height = 5,
                CornerRadius = new CornerRadius(3),
                Background = GripBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        grip.PointerPressed += Grip_PointerPressed;
        grip.PointerMoved += Grip_PointerMoved;
        grip.PointerReleased += (_, e) => EndGrip(e.Pointer);
        grip.PointerCaptureLost += (_, _) => _gripFrom = null;

        var close = new Button
        {
            Name = "CloseMouseButton",
            Classes = { "chrome" },
            Content = Strings.Close,
            MinHeight = 22,
            Padding = new Thickness(8, 0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
        };
        close.Click += (_, e) =>
        {
            e.Handled = true;
            CloseRequested?.Invoke();
        };

        var header = new Grid();
        header.Children.Add(grip);
        header.Children.Add(close);

        var left = CreateButton("MouseLeftButton", Strings.MouseLeft, VirtualMouse.Left,
            new CornerRadius(12, 4, 4, 12));
        var right = CreateButton("MouseRightButton", Strings.MouseRight, VirtualMouse.Right,
            new CornerRadius(4, 12, 12, 4));
        _wheel = CreateWheel();

        var buttons = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("*,44,*"),
            ColumnSpacing = 4,
            Height = 76,
        };
        buttons.Children.Add(left);
        buttons.Children.Add(_wheel);
        buttons.Children.Add(right);
        Grid.SetColumn(_wheel, 1);
        Grid.SetColumn(right, 2);

        _hint = new TextBlock
        {
            Name = "VirtualMouseHint",
            Text = Strings.VirtualMouseHint,
            FontSize = 11,
            TextWrapping = TextWrapping.Wrap,
            Foreground = TextBrush,
            Margin = new Thickness(2, 2, 2, 0),
            IsVisible = false,
        };

        var root = new StackPanel { Spacing = 4 };
        root.Children.Add(header);
        root.Children.Add(buttons);
        root.Children.Add(_hint);
        Content = new Border
        {
            Background = PanelBrush,
            CornerRadius = new CornerRadius(14),
            Padding = new Thickness(8, 2, 8, 8),
            BoxShadow = BoxShadows.Parse("0 4 16 0 #66000000"),
            Child = root,
        };
    }

    public VirtualMouse? Mouse { get; set; }

    public event Action? CloseRequested;

    // How-to text shown when the mode turns on, until the mouse is first used.
    public bool HintVisible
    {
        get => _hint.IsVisible;
        set => _hint.IsVisible = value;
    }

    internal Vector Offset => new(_offset.X, _offset.Y);

    // Brings the panel back to its default corner, e.g. for the next session.
    public void ResetPosition()
    {
        _offset.X = 0;
        _offset.Y = 0;
    }

    internal void MoveBy(Vector delta)
    {
        if (Parent is not Visual parent)
            return;
        // Keep the whole panel inside the picture row; Bounds is the laid-out
        // slot before the drag offset.
        var area = parent.Bounds.Size;
        var minX = -Bounds.X;
        var maxX = area.Width - Bounds.Right;
        var minY = -Bounds.Y;
        var maxY = area.Height - Bounds.Bottom;
        _offset.X = Math.Clamp(_offset.X + delta.X, Math.Min(minX, 0), Math.Max(maxX, 0));
        _offset.Y = Math.Clamp(_offset.Y + delta.Y, Math.Min(minY, 0), Math.Max(maxY, 0));
    }

    private Border CreateButton(string name, string label, int button, CornerRadius radius)
    {
        var key = new Border
        {
            Name = name,
            Background = KeyBrush,
            CornerRadius = radius,
            Child = new TextBlock
            {
                Text = label,
                FontSize = 13,
                Foreground = TextBrush,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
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
            Spacing = 5,
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        ridges.Children.Add(new TextBlock { Text = "\u25B2", FontSize = 9, Foreground = GripBrush, HorizontalAlignment = HorizontalAlignment.Center });
        for (var i = 0; i < 4; i++)
            ridges.Children.Add(new Rectangle { Width = 18, Height = 2, Fill = GripBrush });
        ridges.Children.Add(new TextBlock { Text = "\u25BC", FontSize = 9, Foreground = GripBrush, HorizontalAlignment = HorizontalAlignment.Center });

        var wheel = new Border
        {
            Name = "MouseWheelStrip",
            Background = KeyBrush,
            CornerRadius = new CornerRadius(10),
            Child = ridges,
        };
        wheel.PointerPressed += (_, e) =>
        {
            e.Handled = true;
            e.Pointer.Capture(wheel);
            HintVisible = false;
            wheel.Background = KeyPressedBrush;
            _wheelFrom = e.GetPosition(WheelSpace);
            _wheelTravel = 0;
        };
        wheel.PointerMoved += (_, e) =>
        {
            if (_wheelFrom is not { } from)
                return;
            var at = e.GetPosition(WheelSpace);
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

    // Measured in the parent so the panel resizing (the hint collapsing) or
    // moving under the finger is not read as wheel travel.
    private Visual WheelSpace => Parent as Visual ?? this;

    private void EndWheel()
    {
        _wheelFrom = null;
        _wheel.Background = KeyBrush;
    }

    private void Grip_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        e.Handled = true;
        e.Pointer.Capture(sender as IInputElement);
        _gripFrom = Parent is Visual parent ? e.GetPosition(parent) : null;
    }

    private void Grip_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (_gripFrom is not { } from || Parent is not Visual parent)
            return;
        var at = e.GetPosition(parent);
        _gripFrom = at;
        MoveBy(at - from);
        e.Handled = true;
    }

    private void EndGrip(IPointer pointer)
    {
        _gripFrom = null;
        pointer.Capture(null);
    }
}
