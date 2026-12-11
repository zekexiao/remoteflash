using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.VisualTree;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App.Views;

public partial class DevicesView : UserControl
{
    public DevicesView()
    {
        InitializeComponent();
    }

    private DevicesViewModel? Vm => DataContext as DevicesViewModel;

    private void ToggleAddPanel_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
        {
            vm.AddPanelOpen = !vm.AddPanelOpen;
            vm.DeviceError = "";
        }
    }

    private void Connect_Click(object? sender, RoutedEventArgs e)
    {
        if (Entry(sender) is { } entry)
            Vm?.Main.ConnectDeviceCommand.Execute(entry);
    }

    private void Detail_Click(object? sender, RoutedEventArgs e)
    {
        if (Entry(sender) is { } entry)
            Vm?.OpenDeviceDetail(entry);
    }

    private void Row_Tapped(object? sender, TappedEventArgs e)
    {
        if (Vm is not { } vm || sender is not Control row)
            return;
        // The row also hosts connect/share/remove buttons; only a tap on the
        // row itself opens the detail sheet.
        if (e.Source is Visual source && source.FindAncestorOfType<Button>() is not null)
            return;
        if (row.DataContext is DeviceEntry entry)
            vm.OpenDeviceDetail(entry);
    }

    private void CloseDetail_Click(object? sender, RoutedEventArgs e) => Vm?.CloseDeviceDetail();

    private void DetailConnect_Click(object? sender, RoutedEventArgs e) =>
        Vm?.Main.StartDeviceMode(DeviceConnectMode.Control);

    private void DetailWatch_Click(object? sender, RoutedEventArgs e) =>
        Vm?.Main.StartDeviceMode(DeviceConnectMode.Watch);

    private void DetailFiles_Click(object? sender, RoutedEventArgs e) =>
        Vm?.Main.StartDeviceMode(DeviceConnectMode.Files);

    private void DetailForgetPassword_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { SelectedDevice: { } entry } vm)
            vm.ForgetEntryPasswordCommand.Execute(entry);
    }

    private void DetailDelete_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { SelectedDevice: { } entry } vm)
            vm.DeleteEntryCommand.Execute(entry);
    }

    private void Delete_Click(object? sender, RoutedEventArgs e)
    {
        if (Entry(sender) is { } entry)
            Vm?.DeleteEntryCommand.Execute(entry);
    }

    private void ForgetPassword_Click(object? sender, RoutedEventArgs e)
    {
        if (Entry(sender) is { } entry)
            Vm?.ForgetEntryPasswordCommand.Execute(entry);
    }

    private static DeviceEntry? Entry(object? sender) =>
        sender is Button { DataContext: DeviceEntry entry } ? entry : null;
}
