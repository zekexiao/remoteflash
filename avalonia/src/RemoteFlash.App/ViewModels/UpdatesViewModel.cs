
namespace RemoteFlash.App.ViewModels;

public sealed partial class UpdatesViewModel : ObservableObject, IDisposable
{
    private readonly ControlSettings _settings;
    private readonly string _currentVersion;
    private readonly Func<string, bool, HttpProxyOptions, CancellationToken, Task<AvailableRelease?>> _getRelease;
    private readonly DispatcherTimer _timer = new() { Interval = TimeSpan.FromHours(6) };
    private readonly bool _windowsX64 = OperatingSystem.IsWindows() && RuntimeInformation.ProcessArchitecture == Architecture.X64;
    private CancellationTokenSource? _check;
    private bool _manualCheck;
    [ObservableProperty, NotifyPropertyChangedFor(nameof(HasUpdate), nameof(Notice), nameof(ActionText))]
    internal partial AvailableRelease? Release { get; set; }
    private bool _started;

    [ObservableProperty] private bool _busy;
    [ObservableProperty] private string _status = "";
    [ObservableProperty] private string _checkStatus = "";

    [ObservableProperty] private bool _automaticChecks;

    partial void OnAutomaticChecksChanged(bool value)
    {
        _settings.AutomaticUpdateChecks = value;
        _settings.Save();
        if (_started)
            ConfigureChecks();
    }

    public bool HasUpdate => Release is not null;
    public string Notice => Release is { } update ? Strings.Format(Strings.UpdateAvailable, update.Version) : "";
    public string ActionText => Release?.Installer is not null ? Strings.DownloadAndInstall : Strings.ViewReleasePage;

    internal UpdatesViewModel(ControlSettings settings, string currentVersion,
        Func<string, bool, HttpProxyOptions, CancellationToken, Task<AvailableRelease?>>? getRelease = null)
    {
        _settings = settings;
        _currentVersion = currentVersion;
        _getRelease = getRelease ?? ReleaseUpdates.CheckAsync;
        _automaticChecks = settings.AutomaticUpdateChecks;
        _timer.Tick += (_, _) => _ = CheckAsync();
    }

    internal void Start()
    {
        _started = true;
        ConfigureChecks();
    }

    private void ConfigureChecks()
    {
        if (AutomaticChecks)
        {
            _ = CheckAsync();
            _timer.Start();
        }
        else
        {
            StopAutomaticChecks();
            Release = null;
        }
    }

    private void StopAutomaticChecks()
    {
        _timer.Stop();
        if (!_manualCheck)
            CancelCheck();
    }

    private void CancelCheck()
    {
        var check = _check;
        _check = null;
        _manualCheck = false;
        check?.Cancel();
    }

    internal void RefreshProxyRoute()
    {
        if (!_started || !AutomaticChecks)
            return;
        StopAutomaticChecks();
        ConfigureChecks();
    }

    [RelayCommand]
    private Task CheckForUpdatesAsync() => CheckAsync(manual: true);

    private async Task CheckAsync(bool manual = false)
    {
        if (_manualCheck || (!manual && (_check is not null || !AutomaticChecks)))
            return;
        if (manual)
            CancelCheck();

        using var check = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        _check = check;
        _manualCheck = manual;
        try
        {
            if (manual)
                CheckStatus = Strings.CheckingForUpdates;
            var release = await _getRelease(_currentVersion, _windowsX64, _settings.UpdateProxy, check.Token);
            check.Token.ThrowIfCancellationRequested();
            Release = release;
            if (manual)
                CheckStatus = release is null ? Strings.YouAreUpToDate : Notice;
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or OperationCanceledException or
                                         JsonException or InvalidOperationException or KeyNotFoundException)
        {
            if (manual && ReferenceEquals(_check, check))
                CheckStatus = Strings.UpdateCheckFailed;
        }
        finally
        {
            if (ReferenceEquals(_check, check))
            {
                _check = null;
                _manualCheck = false;
            }
        }
    }

    partial void OnReleaseChanged(AvailableRelease? value) => Status = "";

    internal async Task ApplyAsync(Func<Uri, Task<bool>> openPage, Action installerStarted)
    {
        if (Busy || Release is not { } release)
            return;

        Busy = true;
        try
        {
            if (release.Installer is not null)
            {
                Status = Strings.DownloadingAndStartingTheInstaller;
                await ReleaseUpdates.LaunchInstallerAsync(release, _settings.UpdateProxy);
                Status = "";
                installerStarted();
            }
            else
            {
                Status = await openPage(release.Page) ? "" : Strings.CouldNotOpenTheReleasePage;
            }
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or InvalidDataException or
                                         UnauthorizedAccessException or OperationCanceledException or
                                         InvalidOperationException or Win32Exception)
        {
            Status = Strings.UpdateFailed;
        }
        finally
        {
            Busy = false;
        }
    }

    public void Dispose()
    {
        _timer.Stop();
        CancelCheck();
    }
}
