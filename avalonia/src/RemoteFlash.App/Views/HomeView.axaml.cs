using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Input;
using Avalonia.Input.Platform;
using Avalonia.Styling;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App.Views;

public partial class HomeView : UserControl
{
    public HomeView()
    {
        InitializeComponent();
        SizeChanged += (_, _) => UpdateColumns();
        DataContextChanged += (_, _) => UpdateColumns();
    }

    private MainViewModel? Vm => DataContext as MainViewModel;

    private void IdMode_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.QuickById = true;
    }

    private void LanMode_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null) Vm.QuickById = false;
    }

    private void UpdateColumns()
    {
        var single = Vm?.Sharing.CanShareHost != true || Bounds.Width < 660;
        Classes.Set("narrow", Bounds.Width < 660 || Vm?.IsAndroid == true);
        ConnectPanels.ColumnDefinitions = new ColumnDefinitions(single ? "*" : "*,*");
        ConnectPanels.RowDefinitions = new RowDefinitions(single ? "Auto,Auto" : "Auto");
        ConnectPanels.RowSpacing = single ? 16 : 0;
        Grid.SetColumn(QuickCard, single ? 0 : 1);
        Grid.SetRow(QuickCard, single && Vm?.Sharing.CanShareHost == true ? 1 : 0);
    }

    private void AllDevices_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null)
            Vm.SelectedTabIndex = 1;
    }

    private void Connect_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DeviceEntry entry })
            Vm?.ConnectDeviceCommand.Execute(entry);
    }

    private void Details_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Button { DataContext: DeviceEntry entry } && Vm is not null)
        {
            Vm.DeviceList.OpenDeviceDetail(entry);
            Vm.SelectedTabIndex = 1;
        }
    }

    private void Theme_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not null)
            Vm.Preferences.SelectedAppearance = ActualThemeVariant == ThemeVariant.Dark ? 1 : 2;
    }

    private void Address_KeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter)
            Vm?.OpenQuickConnectCommand.Execute(null);
    }

    private async void CopyLink_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm?.Sharing.ShareLink is { Length: > 0 } link && TopLevel.GetTopLevel(this)?.Clipboard is { } clipboard)
            await clipboard.SetTextAsync(link);
    }
}
