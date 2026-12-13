using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App.Views;

public partial class ShareView : UserControl
{
    public ShareView()
    {
        InitializeComponent();
    }

    private SharingViewModel? Vm => DataContext as SharingViewModel;

    private void GoSettings_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
        {
            vm.Main.Preferences.SelectedSection = 2;
            vm.Main.SelectedTabIndex = 2;
        }
    }

    private async void CopyPassword_Click(object? sender, RoutedEventArgs e) =>
        await CopyAsync(Vm?.SharePassword, Strings.AccessPassword);

    private async void CopyDeviceId_Click(object? sender, RoutedEventArgs e) =>
        await CopyAsync(Vm?.HostDeviceId, Strings.DeviceID);

    private async void CopyFingerprint_Click(object? sender, RoutedEventArgs e) =>
        await CopyAsync(Vm?.HostFingerprint, Strings.HostFingerprint);

    private async void CopyShareLink_Click(object? sender, RoutedEventArgs e) =>
        await CopyAsync(Vm?.ShareLink, Strings.ShareLink);

    private async Task CopyAsync(string? text, string what)
    {
        if (string.IsNullOrEmpty(text))
            return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return;
        await clipboard.SetTextAsync(text);
        Vm?.HostStatus = Strings.Format(Strings.CopiedItem, what);
    }
}
