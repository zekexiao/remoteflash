using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using RemoteFlash.App.Services;

namespace RemoteFlash.App.Views;

public partial class IncomingConnectionsWindow : Window, IDisposable
{
    private const double CollapsedWidth = 176;
    private const double DetailsWidth = 300;
    private const double DragThreshold = 4;

    private readonly HostManager? _host;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<(IncomingSession Session, TextBlock Label)> _durations = [];
    private IncomingConnectionsDetailsWindow? _details;
    private int? _preferredY;
    private IPointer? _dragPointer;
    private int _pressY;
    private int _pressWindowY;
    private bool _dragging;
    private bool _disposed;

    public IncomingConnectionsWindow()
    {
        InitializeComponent();
        Width = CollapsedWidth;
        Title = Strings.IncomingConnectionsTitle;
        _timer.Tick += (_, _) => RefreshDurations();
        Screens.Changed += OnScreensChanged;
        PositionChanged += (_, _) => Dispatcher.UIThread.Post(Dock);
        ToggleButton.AddHandler(PointerPressedEvent, OnTabPressed, RoutingStrategies.Tunnel);
        AddHandler(PointerMovedEvent, OnTabMoved, RoutingStrategies.Tunnel);
        AddHandler(PointerReleasedEvent, OnTabReleased, RoutingStrategies.Tunnel);
        PointerCaptureLost += (_, e) =>
        {
            if (e.Pointer == _dragPointer && e.Source == this)
                EndDrag();
        };
    }

    internal IncomingConnectionsWindow(HostManager host) : this()
    {
        _host = host;
        host.IncomingSessionsChanged += OnSessionsChanged;
        OnSessionsChanged();
    }

    private void OnSessionsChanged() => Dispatcher.UIThread.Post(RefreshSessions);

    private void RefreshSessions()
    {
        if (_disposed || _host is null)
            return;
        var sessions = _host.IncomingSessions;
        if (sessions.Count == 0)
        {
            EndDrag();
            SetExpanded(false);
            _details?.Cards.Clear();
            _durations.Clear();
            Hide();
            return;
        }

        Caption.Text = Strings.Format(Strings.IncomingConnectionsCount, sessions.Count);
        AutomationProperties.SetName(ToggleButton, Caption.Text);
        if (_details?.IsVisible == true)
        {
            PopulateRows(sessions);
            Dock();
        }
        if (!IsVisible)
        {
            Show();
            Dispatcher.UIThread.Post(Dock);
        }
    }

    private void TogglePanel(object? sender, RoutedEventArgs e) => SetExpanded(_details?.IsVisible != true);

    private void OnTabPressed(object? sender, PointerPressedEventArgs e)
    {
        if (_dragPointer is not null || !e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
            return;
        _dragPointer = e.Pointer;
        _pressY = this.PointToScreen(e.GetPosition(this)).Y;
        _pressWindowY = Position.Y;
    }

    private void OnTabMoved(object? sender, PointerEventArgs e)
    {
        if (e.Pointer != _dragPointer)
            return;
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            EndDrag();
            return;
        }
        var delta = this.PointToScreen(e.GetPosition(this)).Y - _pressY;
        if (!_dragging)
        {
            if (Math.Abs(delta) < DragThreshold * RenderScaling)
                return;
            _dragging = true;
            e.Pointer.Capture(this);
        }
        _preferredY = _pressWindowY + delta;
        Dock();
        e.Handled = true;
    }

    private void OnTabReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (e.Pointer != _dragPointer || e.InitialPressMouseButton != MouseButton.Left)
            return;
        if (_dragging)
            e.Handled = true;
        EndDrag();
    }

    private void EndDrag()
    {
        var pointer = _dragPointer;
        _dragPointer = null;
        _dragging = false;
        if (pointer?.Captured == this)
            pointer.Capture(null);
    }

    private void SetExpanded(bool expanded)
    {
        if ((_details?.IsVisible == true) == expanded)
            return;
        Chevron.Data = Geometry.Parse(expanded ? "M 0,0 L 5,5 L 0,10" : "M 5,0 L 0,5 L 5,10");
        if (expanded)
        {
            var details = _details ??= CreateDetailsWindow();
            PopulateRows(_host?.IncomingSessions ?? []);
            Dock(includeDetails: true);
            details.Show(this);
            Dock();
            _timer.Start();
        }
        else
        {
            _details?.Hide();
            _timer.Stop();
            Dock();
        }
    }

    private IncomingConnectionsDetailsWindow CreateDetailsWindow()
    {
        var details = new IncomingConnectionsDetailsWindow();
        details.SizeChanged += (_, _) => Dispatcher.UIThread.Post(Dock);
        details.Closing += (_, e) =>
        {
            if (!_disposed && e.CloseReason == WindowCloseReason.WindowClosing)
            {
                e.Cancel = true;
                SetExpanded(false);
            }
        };
        return details;
    }

    private void PopulateRows(IReadOnlyList<IncomingSession> sessions)
    {
        var cards = _details!.Cards;
        cards.Clear();
        _durations.Clear();
        foreach (var session in sessions)
        {
            var peer = new TextBlock
            {
                Text = session.DisplayPeer,
                FontWeight = FontWeight.SemiBold,
                TextWrapping = TextWrapping.Wrap,
            };
            var permissions = new TextBlock { Text = session.Permissions, TextWrapping = TextWrapping.Wrap };
            permissions.Classes.Add("muted");
            var duration = new TextBlock { VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center };
            duration.Classes.Add("muted");
            _durations.Add((session, duration));

            var disconnect = new Button
            {
                Content = Strings.Disconnect,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Right,
                MinHeight = 30,
            };
            disconnect.Classes.Add("danger");
            AutomationProperties.SetName(disconnect, Strings.Format(Strings.IncomingDisconnectPeer, session.DisplayPeer));
            disconnect.Click += (_, _) => _host?.DisconnectIncomingSession(session.Id);

            var footer = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
            Grid.SetColumn(disconnect, 1);
            footer.Children.Add(duration);
            footer.Children.Add(disconnect);

            var card = new Border
            {
                Padding = new Thickness(10, 8),
                Child = new StackPanel { Spacing = 5, Children = { peer, permissions, footer } },
            };
            card.Bind(Border.BackgroundProperty, card.GetResourceObservable("SurfaceRaisedBrush"));
            card.Bind(Border.CornerRadiusProperty, card.GetResourceObservable("ControlRadius"));
            cards.Add(card);
        }
        RefreshDurations();
    }

    private void RefreshDurations()
    {
        var now = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        foreach (var (session, label) in _durations)
            label.Text = session.Duration(now);
    }

    private void OnScreensChanged(object? sender, EventArgs e) => Dock();

    protected override void OnSizeChanged(SizeChangedEventArgs e)
    {
        base.OnSizeChanged(e);
        Dock();
    }

    private void Dock() => Dock(includeDetails: _details?.IsVisible == true);

    private void Dock(bool includeDetails)
    {
        if (_disposed || !IsVisible || (Screens.Primary ?? Screens.All.FirstOrDefault()) is not { } screen)
            return;
        var area = screen.WorkingArea;
        var areaWidth = area.Width / screen.Scaling;
        Width = Math.Min(CollapsedWidth, includeDetails ? areaWidth / 2 : areaWidth);
        var tabWidth = (int)Math.Round(Width * screen.Scaling);
        var tabHeight = Math.Max(42, ClientSize.Height);
        var panelWidth = 0;
        var panelHeight = 0d;
        if (includeDetails && _details is { } details)
        {
            var width = Math.Min(DetailsWidth, areaWidth - Width);
            panelWidth = (int)Math.Round(width * screen.Scaling);
            panelHeight = details.MeasureHeight(width, area.Height / screen.Scaling);
        }
        var height = (int)Math.Ceiling(Math.Max(tabHeight, panelHeight) * screen.Scaling);
        var (tab, panel) = DockedPositions(area, tabWidth, panelWidth, height, _preferredY);
        if (Position != tab)
            Position = tab;
        if (includeDetails && _details is { } panelWindow && panelWindow.Position != panel)
            panelWindow.Position = panel;
    }

    internal static (PixelPoint Tab, PixelPoint Panel) DockedPositions(
        PixelRect area, int tabWidth, int panelWidth, int height, int? preferredY)
    {
        var bottom = Math.Max(area.Y, area.Bottom - height);
        var y = Math.Clamp(preferredY ?? area.Center.Y, area.Y, bottom);
        var x = area.Right - tabWidth;
        return (new PixelPoint(x, y), new PixelPoint(x - panelWidth, y));
    }

    protected override void OnClosing(WindowClosingEventArgs e)
    {
        if (!_disposed && e.CloseReason == WindowCloseReason.WindowClosing)
        {
            e.Cancel = true;
            SetExpanded(false);
        }
        base.OnClosing(e);
    }

    public void Dispose()
    {
        _disposed = true;
        if (_host is not null)
            _host.IncomingSessionsChanged -= OnSessionsChanged;
        Screens.Changed -= OnScreensChanged;
        EndDrag();
        _timer.Stop();
        _details?.Close();
        Close();
    }
}
