using Avalonia;

namespace RemoteFlash.App.Controls;

public interface IVirtualMouseSink
{
    void Move(double x, double y);
    void Button(int button, bool down, double x, double y);
    void Wheel(int dx, int dy, double x, double y);
}

// Touchpad-style mouse for touch screens. Fingers on the picture move a
// pointer kept in normalized picture coordinates instead of clicking where they
// land: one finger drags the pointer, a tap clicks, a long press right-clicks,
// tap then drag holds the left button, two fingers scroll and a two-finger tap
// right-clicks. The on-screen panel holds buttons through PressButton.
public sealed class VirtualMouse
{
    public const int Left = 0;
    public const int Right = 1;
    public const int Middle = 2;

    internal const double TapSlop = 10;
    internal const ulong TapMs = 280;
    internal const ulong LongPressMs = 550;
    internal const ulong DoubleTapMs = 320;
    internal const double DoubleTapSlop = 40;
    internal const double Speed = 1.4;
    // 120 units is one wheel notch; one notch per this many pixels of drag.
    internal const double PixelsPerNotch = 24;

    private readonly IVirtualMouseSink _sink;
    private readonly Dictionary<long, Point> _touches = new();
    private readonly HashSet<int> _held = new();
    private Size _picture;
    private Point _start;
    private Point _last;
    private ulong _startTime;
    private bool _moved;
    private bool _multi;
    private bool _dragging;
    private bool _dragCandidate;
    private Point _lastTapAt;
    private ulong _lastTapTime;
    private bool _hasLastTap;
    private double _slopX;
    private double _slopY;
    private double _wheelX;
    private double _wheelY;

    public VirtualMouse(IVirtualMouseSink sink) => _sink = sink;

    public double X { get; private set; } = 0.5;
    public double Y { get; private set; } = 0.5;

    public event Action? PositionChanged;

    public bool IsHeld(int button) => _held.Contains(button);

    // The picture size in view units, so finger travel maps to pointer travel.
    public void SetPictureSize(Size picture) => _picture = picture;

    public void SetPosition(double x, double y)
    {
        X = Math.Clamp(x, 0, 1);
        Y = Math.Clamp(y, 0, 1);
        PositionChanged?.Invoke();
    }

    public void TouchDown(long id, Point point, ulong timestamp)
    {
        _touches[id] = point;
        if (_touches.Count == 1)
        {
            _start = _last = point;
            _startTime = timestamp;
            _moved = false;
            _multi = false;
            _slopX = _slopY = 0;
            _dragCandidate = _hasLastTap && timestamp - _lastTapTime <= DoubleTapMs &&
                             Distance(point, _lastTapAt) <= DoubleTapSlop;
            return;
        }
        // A second finger turns the gesture into scrolling; it never drags.
        _multi = true;
        _dragCandidate = false;
        _last = Centroid();
    }

    public void TouchMove(long id, Point point, ulong timestamp)
    {
        if (!_touches.ContainsKey(id))
            return;
        _touches[id] = point;
        if (_multi)
        {
            var centroid = Centroid();
            var delta = centroid - _last;
            _last = centroid;
            if (!_moved)
            {
                _slopX += delta.X;
                _slopY += delta.Y;
                if (Math.Abs(_slopX) <= TapSlop && Math.Abs(_slopY) <= TapSlop)
                    return;
                _moved = true;
                delta = new Point(_slopX, _slopY);
            }
            Scroll(delta);
            return;
        }

        if (!_moved && Distance(point, _start) <= TapSlop)
            return;
        if (!_moved)
        {
            _moved = true;
            _last = _start;
            if (_dragCandidate)
            {
                _dragging = true;
                _held.Add(Left);
                _sink.Button(Left, true, X, Y);
            }
        }
        var step = point - _last;
        _last = point;
        MoveBy(step);
    }

    public void TouchUp(long id, Point point, ulong timestamp)
    {
        if (!_touches.Remove(id))
            return;
        if (_touches.Count > 0)
        {
            if (_multi)
                _last = Centroid();
            return;
        }

        var duration = timestamp - _startTime;
        if (_dragging)
        {
            _dragging = false;
            if (_held.Remove(Left))
                _sink.Button(Left, false, X, Y);
            _hasLastTap = false;
            return;
        }
        if (_moved)
        {
            _hasLastTap = false;
            return;
        }
        if (_multi)
        {
            if (duration <= LongPressMs)
                Click(Right);
            _hasLastTap = false;
            return;
        }
        if (duration >= LongPressMs)
        {
            Click(Right);
            _hasLastTap = false;
            return;
        }
        if (duration <= TapMs || _dragCandidate)
        {
            Click(Left);
            _lastTapAt = point;
            _lastTapTime = timestamp;
            _hasLastTap = !_dragCandidate;
        }
    }

    public void TouchCancel(long id)
    {
        _touches.Remove(id);
        if (_touches.Count == 0 && _dragging)
        {
            _dragging = false;
            if (_held.Remove(Left))
                _sink.Button(Left, false, X, Y);
        }
    }

    public void PressButton(int button, bool down)
    {
        if (down ? !_held.Add(button) : !_held.Remove(button))
            return;
        _sink.Button(button, down, X, Y);
    }

    // The mouse's wheel turns like a physical one: dragging down scrolls down.
    public void WheelBy(double dyPixels) => SendWheel(0, -dyPixels);

    // Releases held buttons and forgets fingers, e.g. when the mode is turned
    // off or the session loses focus.
    public void Reset()
    {
        foreach (var button in _held.ToArray())
            _sink.Button(button, false, X, Y);
        _held.Clear();
        _touches.Clear();
        _dragging = false;
        _dragCandidate = false;
        _hasLastTap = false;
    }

    private void Click(int button)
    {
        if (_held.Contains(button))
            return;
        _sink.Button(button, true, X, Y);
        _sink.Button(button, false, X, Y);
    }

    private void MoveBy(Point step) => Shift(step.X * Speed, step.Y * Speed);

    // Dragging the on-screen mouse moves the pointer as far as the finger, so
    // the mouse (which sits next to the pointer) stays under it.
    public void DragBy(Vector pixels) => Shift(pixels.X, pixels.Y);

    private void Shift(double dxPixels, double dyPixels)
    {
        if (_picture.Width <= 0 || _picture.Height <= 0)
            return;
        X = Math.Clamp(X + dxPixels / _picture.Width, 0, 1);
        Y = Math.Clamp(Y + dyPixels / _picture.Height, 0, 1);
        _sink.Move(X, Y);
        PositionChanged?.Invoke();
    }

    // Two-finger scrolling follows the content like a phone: fingers moving up
    // scroll the page down, fingers moving left scroll it right. Positive wheel
    // units are up and right, as on Windows.
    private void Scroll(Point delta) => SendWheel(-delta.X, delta.Y);

    private void SendWheel(double xPixels, double yPixels)
    {
        _wheelX += xPixels * 120 / PixelsPerNotch;
        _wheelY += yPixels * 120 / PixelsPerNotch;
        var dx = (int)_wheelX;
        var dy = (int)_wheelY;
        _wheelX -= dx;
        _wheelY -= dy;
        if (dx != 0 || dy != 0)
            _sink.Wheel(dx, dy, X, Y);
    }

    private Point Centroid()
    {
        double x = 0, y = 0;
        foreach (var point in _touches.Values)
        {
            x += point.X;
            y += point.Y;
        }
        return new Point(x / _touches.Count, y / _touches.Count);
    }

    private static double Distance(Point a, Point b)
    {
        var d = a - b;
        return Math.Sqrt(d.X * d.X + d.Y * d.Y);
    }
}
