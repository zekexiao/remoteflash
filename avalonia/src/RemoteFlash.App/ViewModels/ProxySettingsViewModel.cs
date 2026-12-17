
namespace RemoteFlash.App.ViewModels;

public sealed partial class ProxySettingsViewModel : ObservableObject
{
    private readonly ControlSettings _settings;
    private readonly Action _refreshUpdates;
    private readonly Action _refreshApp;
    private string _proxyAddress;

    internal ProxySettingsViewModel(ControlSettings settings, Action refreshUpdates, Action refreshApp)
    {
        _settings = settings;
        _refreshUpdates = refreshUpdates;
        _refreshApp = refreshApp;
        _useAppProxy = settings.UseAppProxy;
        _useUpdateProxy = settings.UseUpdateProxy;
        _proxyAddress = settings.ProxyAddress ?? "";
    }

    public bool ProxyEnabled => UseAppProxy || UseUpdateProxy;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ProxyEnabled))]
    private bool _useAppProxy;

    [ObservableProperty, NotifyPropertyChangedFor(nameof(ProxyEnabled))]
    private bool _useUpdateProxy;

    partial void OnUseAppProxyChanged(bool value) => Apply(() => _settings.UseAppProxy = value);
    partial void OnUseUpdateProxyChanged(bool value) => Apply(() => _settings.UseUpdateProxy = value);

    public string ProxyAddress
    {
        get => _proxyAddress;
        set
        {
            if (!SetProperty(ref _proxyAddress, value?.Trim() ?? ""))
                return;
            OnPropertyChanged(nameof(InvalidProxyAddress));
            var valid = !InvalidProxyAddress;
            Apply(() =>
            {
                _settings.DraftProxyAddress = valid ? null : _proxyAddress;
                if (valid)
                    _settings.ProxyAddress = _proxyAddress;
            }, save: valid);
        }
    }

    public bool InvalidProxyAddress => !HttpProxyOptions.TryParseAddress(ProxyAddress, out _);

    private void Apply(Action change, bool save = true)
    {
        var app = _settings.AppProxy;
        var update = _settings.UpdateProxy;
        change();
        if (save)
            _settings.Save();
        if (update != _settings.UpdateProxy)
            _refreshUpdates();
        if (app != _settings.AppProxy)
            _refreshApp();
    }
}
