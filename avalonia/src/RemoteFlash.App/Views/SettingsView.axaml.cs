using System.Windows.Input;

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

    private bool _openingClientLog;
    private bool _openingHostLog;

    private async void OpenClientLogFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (_openingClientLog || TopLevel.GetTopLevel(this)?.Launcher is not { } launcher)
            return;

        _openingClientLog = true;
        ClientLogStatus.Text = null;
        try
        {
            if (!ClientLog.TryEnsureDirectory(out var directory))
            {
                ClientLogStatus.Text = Strings.CouldNotOpenDiagnosticLog;
                return;
            }
            if (!await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(directory)))
                ClientLogStatus.Text = Strings.CouldNotOpenDiagnosticLog;
        }
        catch (UnauthorizedAccessException)
        {
            ClientLogStatus.Text = Strings.DiagnosticLogAccessDenied;
        }
        catch (Exception error) when (error is IOException or Win32Exception or ArgumentException or NotSupportedException)
        {
            ClientLogStatus.Text = Strings.CouldNotOpenDiagnosticLog;
        }
        finally
        {
            _openingClientLog = false;
        }
    }

    private async void OpenHostLogFolder_Click(object? sender, RoutedEventArgs e)
    {
        if (_openingHostLog || Vm is not { } vm ||
            TopLevel.GetTopLevel(this)?.Launcher is not { } launcher)
            return;

        _openingHostLog = true;
        HostLogStatus.Text = null;
        try
        {
            var lookup = vm.Main.Sharing.Hosting.FindDiagnosticLogFolderLookup();
            switch (lookup.Status)
            {
                case DiagnosticLogFolderLookupStatus.ServiceAccessDenied:
                    await OpenServiceDiagnosticLogAsync(HostLogStatus);
                    return;
                case DiagnosticLogFolderLookupStatus.PortableAccessDenied:
                    HostLogStatus.Text = Strings.DiagnosticLogAccessDenied;
                    return;
                case DiagnosticLogFolderLookupStatus.NotFound:
                    HostLogStatus.Text = Strings.DiagnosticLogNotFound;
                    return;
            }

            var directory = lookup.Directory;
            if (string.IsNullOrEmpty(directory))
            {
                HostLogStatus.Text = Strings.DiagnosticLogNotFound;
                return;
            }

            if (lookup.Status == DiagnosticLogFolderLookupStatus.FoundService)
            {
                try
                {
                    using var entries = Directory.EnumerateFileSystemEntries(directory).GetEnumerator();
                    _ = entries.MoveNext();
                }
                catch (UnauthorizedAccessException)
                {
                    await OpenServiceDiagnosticLogAsync(HostLogStatus);
                    return;
                }
                catch (DirectoryNotFoundException)
                {
                    HostLogStatus.Text = Strings.DiagnosticLogNotFound;
                    return;
                }
                catch (IOException)
                {
                    // Let the launcher decide for non-permission failures.
                }
            }

            try
            {
                if (!await launcher.LaunchDirectoryInfoAsync(new DirectoryInfo(directory)))
                    HostLogStatus.Text = Strings.CouldNotOpenDiagnosticLog;
            }
            catch (UnauthorizedAccessException)
            {
                if (lookup.Status == DiagnosticLogFolderLookupStatus.FoundService)
                    await OpenServiceDiagnosticLogAsync(HostLogStatus);
                else
                    HostLogStatus.Text = Strings.DiagnosticLogAccessDenied;
            }
            catch (Win32Exception error) when (error.NativeErrorCode == 5 &&
                                               lookup.Status == DiagnosticLogFolderLookupStatus.FoundService)
            {
                await OpenServiceDiagnosticLogAsync(HostLogStatus);
            }
            catch (Exception error) when (error is IOException or Win32Exception)
            {
                HostLogStatus.Text = Strings.CouldNotOpenDiagnosticLog;
            }
        }
        catch (UnauthorizedAccessException)
        {
            HostLogStatus.Text = Strings.DiagnosticLogAccessDenied;
        }
        catch (Exception error) when (error is IOException or Win32Exception)
        {
            HostLogStatus.Text = Strings.CouldNotOpenDiagnosticLog;
        }
        finally
        {
            _openingHostLog = false;
        }
    }

    private async Task OpenServiceDiagnosticLogAsync(TextBlock status)
    {
        var open = PlatformFeatures.OpenServiceDiagnosticLog;
        if (!OperatingSystem.IsWindows() || open is null)
        {
            status.Text = Strings.DiagnosticLogAccessDenied;
            return;
        }

        var result = await open();
        status.Text = result switch
        {
            ServiceDiagnosticLogOpenResult.Canceled => Strings.DiagnosticLogElevationCanceled,
            ServiceDiagnosticLogOpenResult.NotFound => Strings.DiagnosticLogNotFound,
            ServiceDiagnosticLogOpenResult.CannotOpen or ServiceDiagnosticLogOpenResult.Failed =>
                Strings.CouldNotOpenDiagnosticLog,
            _ => null,
        };
    }

    private async void ScanJoinQrCode_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        var (text, error) = await QrCodeScanner.ScanAsync(TopLevel.GetTopLevel(this));
        if (error.Length > 0)
            vm.JoinStatus = error;
        else if (text is { } value && !vm.Main.ApplyIncomingLink(value))
            vm.JoinStatus = Strings.QrCodeInvalidLink;
    }

    private async void CopyRelayLink_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        var link = vm.GetRelayLink();
        if (link.Length == 0)
            vm.RelayLinkStatus = Strings.EnterAValidRelayAddressFirst;
        else if (await ClipboardText.CopyAsync(TopLevel.GetTopLevel(this), link))
            vm.RelayLinkStatus = Strings.RelayStringCopied;
    }

    private async void PasteRelayLink_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is not { } vm)
            return;
        var text = await ClipboardText.PasteAsync(TopLevel.GetTopLevel(this));
        if (string.IsNullOrWhiteSpace(text))
        {
            vm.RelayLinkStatus = Strings.NoTextOnTheLocalClipboard;
            return;
        }
        vm.RelayLinkInput = text;
        vm.ApplyRelayLink(text);
    }
}
