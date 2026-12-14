using Avalonia;
using Avalonia.Automation;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using RemoteFlash.App.Services;

namespace RemoteFlash.App.Views;

public partial class IncomingConnectionsWindow : Window, IDisposable
{
    private const double CollapsedWidth = 176;
    private const double ExpandedWidth = 364;

    private readonly HostManager? _host;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromSeconds(1) };
    private readonly List<(IncomingSession Session, TextBlock Label)> _durations = [];
    private bool _disposed;

    public IncomingConnectionsWindow()
    {
        InitializeComponent();
        Width = CollapsedWidth;
        Title = Strings.IncomingConnectionsTitle;
        _timer.Tick += (_, _) => RefreshDurations();
        Screens.Changed += OnScreensChanged;
        PositionChanged += (_, _) => Dispatcher.UIThread.Post(Dock);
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
            SetExpanded(false);
            Rows.Children.Clear();
            _durations.Clear();
            Hide();
            return;
        }

        Caption.Text = Strings.Format(Strings.IncomingConnectionsCount, sessions.Count);
        AutomationProperties.SetName(ToggleButton, Caption.Text);
        if (Details.IsVisible)
            PopulateRows(sessions);
        if (!IsVisible)
        {
            Show();
            Dispatcher.UIThread.Post(Dock);
        }
    }

    private void TogglePanel(object? sender, RoutedEventArgs e) => SetExpanded(!Details.IsVisible);

    private void SetExpanded(bool expanded)
    {
        if (Details.IsVisible == expanded)
            return;
        Details.IsVisible = expanded;
        Width = expanded ? ExpandedWidth : CollapsedWidth;
        Chevron.Data = Geometry.Parse(expanded ? "M 0,0 L 5,5 L 10,0" : "M 0,5 L 5,0 L 10,5");
        if (expanded)
        {
            PopulateRows(_host?.IncomingSessions ?? []);
            _timer.Start();
        }
        else
            _timer.Stop();
        Dock();
    }

    private void PopulateRows(IReadOnlyList<IncomingSession> sessions)
    {
        Rows.Children.Clear();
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
            Rows.Children.Add(card);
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

    private void Dock()
    {
        if (_disposed || !IsVisible || (Screens.Primary ?? Screens.All.FirstOrDefault()) is not { } screen)
            return;
        var area = screen.WorkingArea;
        var width = (int)Math.Round(Width * screen.Scaling);
        var height = (int)Math.Round(Math.Max(40, ClientSize.Height) * screen.Scaling);
        var target = new PixelPoint(area.Right - width, Math.Max(area.Y, area.Bottom - height));
        if (Position != target)
            Position = target;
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
        _timer.Stop();
        Close();
    }
}
