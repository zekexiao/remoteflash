using System.ComponentModel;
using System.Windows.Input;
using Avalonia.Controls;
using Avalonia.Input.Platform;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
        SizeChanged += (_, _) =>
        {
            var compact = Bounds.Width < 560 || Vm?.Main.IsAndroid == true;
            SettingsLayout.Classes.Set("phone", compact);
            SettingsLayout.Margin = compact ? new Avalonia.Thickness(16, 16, 16, 0) : new Avalonia.Thickness(24, 20, 24, 0);
            SettingsLayout.Width = Math.Max(0, Math.Min(800, Bounds.Width - SettingsLayout.Margin.Left - SettingsLayout.Margin.Right));
        };
        DataContextChanged += (_, _) => ObserveSettings(IsLoaded ? Vm : null);
        Loaded += (_, _) => ObserveSettings(Vm);
        Unloaded += (_, _) => ObserveSettings(null);
    }

    private SettingsViewModel? Vm => DataContext as SettingsViewModel;
    private SettingsViewModel? _observed;
    private ICommand? _pendingClear;

    private void ObserveSettings(SettingsViewModel? settings)
    {
        if (_observed != null)
            _observed.PropertyChanged -= SettingsChanged;
        _observed = settings;
        if (_observed != null)
            _observed.PropertyChanged += SettingsChanged;
        ResetSection();
    }

    private void SettingsChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(SettingsViewModel.SelectedSection))
            ResetSection();
    }

    private void ResetSection()
    {
        SectionScroll.Offset = default;
        _pendingClear = null;
        ClearPrompt.IsVisible = ClearResult.IsVisible = false;
    }

    private void RequestClear_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Button { Tag: ICommand command } button)
            return;
        _pendingClear = command;
        ClearTarget.Text = button.Content?.ToString();
        ClearResult.IsVisible = false;
        ClearPrompt.IsVisible = true;
    }

    private void CancelClear_Click(object? sender, RoutedEventArgs e)
    {
        _pendingClear = null;
        ClearPrompt.IsVisible = false;
    }

    private void ConfirmClear_Click(object? sender, RoutedEventArgs e)
    {
        var command = _pendingClear;
        CancelClear_Click(sender, e);
        if (command?.CanExecute(null) != true || Vm is not { } vm)
            return;
        command.Execute(null);
        ClearResult.Text = vm.Main.RemoteSession.Status;
        ClearResult.IsVisible = true;
    }

    private async void BrowserSignIn_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm && TopLevel.GetTopLevel(this)?.Launcher is { } launcher)
            await vm.LoginBrowserAsync(launcher.LaunchUriAsync);
    }

    private async void OpenDiagnosticLog_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm || TopLevel.GetTopLevel(this)?.Launcher is not { } launcher)
            return;

        DiagnosticLogStatus.Text = null;
        try
        {
            var file = vm.Main.Sharing.Hosting.FindDiagnosticLog();
            if (file is null || !file.Exists)
                DiagnosticLogStatus.Text = Strings.DiagnosticLogNotFound;
            else if (!await launcher.LaunchFileInfoAsync(file))
                DiagnosticLogStatus.Text = Strings.CouldNotOpenDiagnosticLog;
        }
        catch (UnauthorizedAccessException)
        {
            DiagnosticLogStatus.Text = Strings.DiagnosticLogAccessDenied;
        }
        catch (Exception error) when (error is IOException or Win32Exception)
        {
            DiagnosticLogStatus.Text = Strings.CouldNotOpenDiagnosticLog;
        }
    }

    private async void CopyRelayLink_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        var link = vm.GetRelayLink();
        if (link.Length == 0)
        {
            vm.RelayLinkStatus = Strings.EnterAValidRelayAddressFirst;
            return;
        }
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return;
        await clipboard.SetTextAsync(link);
        vm.RelayLinkStatus = Strings.RelayStringCopied;
    }

    private async void PasteRelayLink_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        var clipboard = TopLevel.GetTopLevel(this)?.Clipboard;
        if (clipboard is null)
            return;
        var text = await clipboard.TryGetTextAsync();
        if (string.IsNullOrWhiteSpace(text))
        {
            vm.RelayLinkStatus = Strings.NoTextOnTheLocalClipboard;
            return;
        }
        vm.RelayLinkInput = text;
        vm.ApplyRelayLink(text);
    }
}
