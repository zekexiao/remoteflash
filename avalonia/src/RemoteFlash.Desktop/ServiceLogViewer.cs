using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Themes.Fluent;
using RemoteFlash.App;

namespace RemoteFlash.Desktop;

internal sealed class ServiceLogViewerApplication : Application
{
    private readonly IReadOnlyList<FileInfo> _logs;
    private readonly ServiceLogContent _initial;

    public ServiceLogViewerApplication(IReadOnlyList<FileInfo> logs, ServiceLogContent initial)
    {
        _logs = logs;
        _initial = initial;
    }

    public override void Initialize() => Styles.Add(new FluentTheme());

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            desktop.MainWindow = new ServiceLogViewerWindow(_logs, _initial);
            desktop.ShutdownMode = ShutdownMode.OnMainWindowClose;
        }
        base.OnFrameworkInitializationCompleted();
    }
}

internal sealed class ServiceLogViewerWindow : Window
{
    public ServiceLogViewerWindow(IReadOnlyList<FileInfo> logs, ServiceLogContent initial)
    {
        Title = Strings.ServiceDiagnosticLogTitle;
        Width = 900;
        Height = 650;
        MinWidth = 640;
        MinHeight = 420;
        WindowStartupLocation = WindowStartupLocation.CenterScreen;

        var notice = new TextBlock
        {
            Text = Strings.ServiceDiagnosticLogReadOnlyNotice,
            TextWrapping = TextWrapping.Wrap,
        };
        var fileLabel = new TextBlock
        {
            Text = Strings.ServiceDiagnosticLogFile,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var selector = new ComboBox
        {
            ItemsSource = logs.Select(file => file.Name).ToList(),
            SelectedIndex = 0,
            Width = 280,
            HorizontalAlignment = HorizontalAlignment.Left,
        };
        var truncatedNotice = new TextBlock
        {
            Text = Strings.DiagnosticLogTruncated,
            IsVisible = initial.Truncated,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };
        var logText = new TextBox
        {
            Text = initial.Text,
            IsReadOnly = true,
            AcceptsReturn = true,
            TextWrapping = TextWrapping.NoWrap,
            FontFamily = new FontFamily("Consolas, Courier New"),
            FontSize = 12,
            VerticalContentAlignment = VerticalAlignment.Top,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };
        ScrollViewer.SetHorizontalScrollBarVisibility(logText, ScrollBarVisibility.Auto);
        ScrollViewer.SetVerticalScrollBarVisibility(logText, ScrollBarVisibility.Auto);

        var status = new TextBlock
        {
            IsVisible = false,
            TextWrapping = TextWrapping.Wrap,
            VerticalAlignment = VerticalAlignment.Center,
        };
        var close = new Button
        {
            Content = Strings.Close,
            MinWidth = 96,
            HorizontalAlignment = HorizontalAlignment.Right,
        };
        close.Click += (_, _) => Close();

        selector.SelectionChanged += (_, _) =>
        {
            if (selector.SelectedIndex < 0 || selector.SelectedIndex >= logs.Count)
                return;
            try
            {
                var content = DiagnosticLogElevationHelper.ReadServiceLog(logs[selector.SelectedIndex]);
                logText.Text = content.Text;
                truncatedNotice.IsVisible = content.Truncated;
                status.Text = null;
                status.IsVisible = false;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
            {
                logText.Text = "";
                truncatedNotice.IsVisible = false;
                status.Text = Strings.CouldNotOpenDiagnosticLog;
                status.IsVisible = true;
            }
        };

        var fileRow = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            Spacing = 8,
            Children = { fileLabel, selector, truncatedNotice },
        };
        var footer = new Grid();
        footer.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Star));
        footer.ColumnDefinitions.Add(new ColumnDefinition(GridLength.Auto));
        footer.Children.Add(status);
        Grid.SetColumn(close, 1);
        footer.Children.Add(close);

        var root = new Grid { Margin = new Thickness(12) };
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        root.RowDefinitions.Add(new RowDefinition(GridLength.Star));
        root.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        root.Children.Add(notice);
        Grid.SetRow(fileRow, 1);
        fileRow.Margin = new Thickness(0, 8, 0, 8);
        root.Children.Add(fileRow);
        Grid.SetRow(logText, 2);
        root.Children.Add(logText);
        Grid.SetRow(footer, 3);
        footer.Margin = new Thickness(0, 8, 0, 0);
        root.Children.Add(footer);
        Content = root;
    }
}
