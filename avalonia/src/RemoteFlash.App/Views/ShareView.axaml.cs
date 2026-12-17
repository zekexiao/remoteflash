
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

    private async Task CopyAsync(string? text, string what)
    {
        if (await ClipboardText.CopyAsync(TopLevel.GetTopLevel(this), text))
            Vm?.HostStatus = Strings.Format(Strings.CopiedItem, what);
    }
}
