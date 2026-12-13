using System.Collections.ObjectModel;
using System.Globalization;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlash.App.Services;
using RemoteFlash.Native;

namespace RemoteFlash.App.ViewModels;

public sealed partial class DevicesViewModel : ObservableObject
{
    internal DevicesViewModel(MainViewModel main) => Main = main;

    public MainViewModel Main { get; }

    internal void LoadSettings()
    {
        // Do not persist while the device collections and preferences are loading.
        _loadingSettings = true;
        Cards = Main.Settings.DeviceCards;
        foreach (var device in Main.Settings.Devices)
            Devices.Add(device);
        foreach (var recent in Main.Settings.Recents)
            Recents.Add(recent);
        _loadingSettings = false;
    }

    internal void ObserveCollections()
    {
        Devices.CollectionChanged += (_, _) => { if (!_moving) RefreshDeviceEntries(); };
        Main.Sessions.CollectionChanged += (_, args) =>
        {
            if (args.OldItems != null)
                foreach (SessionViewModel session in args.OldItems)
                    session.PropertyChanged -= SessionChanged;
            if (args.NewItems != null)
                foreach (SessionViewModel session in args.NewItems)
                    session.PropertyChanged += SessionChanged;
            RefreshDeviceEntries();
            NotifySystemStatusChanged();
        };
        Recents.CollectionChanged += (_, _) => RefreshDeviceEntries();
        AccountDevices.CollectionChanged += (_, _) => RefreshDeviceEntries();
        RefreshDeviceEntries();
    }

    private void SessionChanged(object? sender, System.ComponentModel.PropertyChangedEventArgs args)
    {
        if (args.PropertyName is nameof(SessionViewModel.SessionConnected) or nameof(SessionViewModel.InSession))
        {
            RefreshDeviceEntries();
            NotifySystemStatusChanged();
        }
        else if (args.PropertyName == nameof(SessionViewModel.RuntimeDetails) && sender == SelectedSession)
            NotifySystemStatusChanged();
    }

    private SessionViewModel? SelectedSession => SelectedDevice is { } entry && IsCurrent(entry)
        ? Main.Sessions.FirstOrDefault(session => session is { SessionConnected: true, InSession: true, ActiveProfile: { } profile } &&
            (entry.IsDeviceId
                ? MatchesScopedDevice(profile.DeviceId, DeviceScope(profile), entry.DeviceId, entry.DeploymentScope)
                : profile.DeviceId.Length == 0 && string.Equals(TargetKey(profile), entry.Key, StringComparison.OrdinalIgnoreCase)))
        : null;

    private SessionRuntimeDetails SelectedRuntime => SelectedSession?.RuntimeDetails ?? SessionRuntimeDetails.Empty;
    public bool HasSystemStatus => SelectedRuntime is var details &&
        (details.HostCpuBasisPoints.HasValue || details.HostMemoryUsedBytes.HasValue || details.HostUptimeSeconds.HasValue);
    public string SystemStatusNotice => SelectedSession is null ? Strings.DeviceSystemConnectHint : Strings.DeviceSystemWaiting;
    public string SystemCpuText => SessionHudState.FormatSystemCpu(SelectedRuntime);
    public string SystemMemoryText => SessionHudState.FormatSystemMemory(SelectedRuntime);
    public string SystemUptimeText => SessionHudState.FormatSystemUptime(SelectedRuntime);
    public bool HasSystemCpu => SelectedRuntime.HostCpuBasisPoints.HasValue;
    public bool HasSystemMemory => SelectedRuntime.HostMemoryUsedBytes.HasValue && SelectedRuntime.HostMemoryTotalBytes is > 0;
    public double SystemCpuPercent => (SelectedRuntime.HostCpuBasisPoints ?? 0) / 100.0;
    public double SystemMemoryPercent => SelectedRuntime is { HostMemoryUsedBytes: { } used, HostMemoryTotalBytes: > 0 } details
        ? 100.0 * used / details.HostMemoryTotalBytes.Value : 0;

    partial void OnSelectedDeviceChanged(DeviceEntry? value) => NotifySystemStatusChanged();

    private void NotifySystemStatusChanged()
    {
        OnPropertyChanged(nameof(HasSystemStatus));
        OnPropertyChanged(nameof(SystemStatusNotice));
        OnPropertyChanged(nameof(SystemCpuText));
        OnPropertyChanged(nameof(SystemMemoryText));
        OnPropertyChanged(nameof(SystemUptimeText));
        OnPropertyChanged(nameof(HasSystemCpu));
        OnPropertyChanged(nameof(HasSystemMemory));
        OnPropertyChanged(nameof(SystemCpuPercent));
        OnPropertyChanged(nameof(SystemMemoryPercent));
    }

    internal void NotifyRelayChanged() => OnPropertyChanged(nameof(DeviceFilterPlaceholder));

    internal void NotifyControlPolicyChanged()
    {
        OnPropertyChanged(nameof(CanControlOthers));
        OnPropertyChanged(nameof(ControlPolicyNotice));
    }

    /// <summary>Whether this computer may remote others; the server decides for enterprise servers.</summary>
    public bool CanControlOthers => Main.Preferences.CanControlOthers;

    public string ControlPolicyNotice => Main.Preferences.ControlPolicyText;

    public ObservableCollection<ManagedDevice> Devices { get; } = [];
    public ObservableCollection<RecentConnection> Recents { get; } = [];
    public ObservableCollection<AccountDevice> AccountDevices { get; } = [];
    internal string AccountDeviceScope { get; set; } = "";

    [ObservableProperty] private string _newDeviceId = "";
    // Kept for settings and quick-connect compatibility. LAN editing uses the
    // single address field and TryParseLanTarget, so this is not rendered.
    [ObservableProperty] private string _newDevicePort = "47800";
    [ObservableProperty] private string _newDeviceName = "";
    [ObservableProperty] private string _newDeviceGroup = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NewDeviceByAddress),
        nameof(NewDeviceLabel), nameof(NewDevicePlaceholder))]
    private bool _newDeviceByDeviceId;

    public bool NewDeviceByAddress
    {
        get => !NewDeviceByDeviceId;
        set
        {
            if (value)
                NewDeviceByDeviceId = false;
        }
    }

    public string NewDeviceLabel => NewDeviceByDeviceId ? Strings.DeviceID : Strings.HostAddress;
    public string NewDevicePlaceholder => NewDeviceByDeviceId ? "123456789" : Strings.DeviceLanHint;

    [ObservableProperty] private string _deviceFilter = "";
    [ObservableProperty] private string _deviceError = "";
    [ObservableProperty] private bool _addPanelOpen;
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private DeviceEntry? _selectedDevice;
    [ObservableProperty] private bool _deviceDetailOpen;
    private int _deviceCount;

    public double DeviceDetailWidth => Main.IsAndroid ? 340 : 400;

    public ObservableCollection<DeviceEntry> DeviceEntries { get; } = [];
    public ObservableCollection<DeviceEntry> RecentEntries { get; } = [];

    public bool HasDevices => DeviceEntries.Count > 0;
    public bool HasAnyDevices => _deviceCount > 0;
    public bool NoMatches => _deviceCount > 0 && DeviceEntries.Count == 0;
    public string DeviceCountText => _deviceCount == 0 ? "" : _deviceCount.ToString(CultureInfo.InvariantCulture);

    public string DeviceFilterPlaceholder => Main.Preferences.RelayEnabled
        ? Strings.SearchByNameDeviceIDAddressOr
        : Strings.SearchByNameAddressOrGroup;

    internal static string TargetKey(ConnectionProfile profile) =>
        !string.IsNullOrEmpty(profile.DeviceId) ? profile.DeviceId : $"{profile.Host}:{profile.Port}";

    internal string CurrentDeviceScope => Main.Preferences.Server.DeviceScope(Main.Preferences.DeploymentId);

    internal static string DeviceScope(ConnectionProfile profile) =>
        new ServerProfile(profile.ServerMode, profile.Relay).DeviceScope(profile.DeploymentId);

    internal static bool MatchesScopedDevice(string deviceId, string scope, string expectedId, string expectedScope) =>
        deviceId.Length > 0 && scope.Length > 0 && scope == expectedScope && deviceId == expectedId;

    internal bool IsCurrent(DeviceEntry entry) => !entry.IsDeviceId ||
        MatchesScopedDevice(entry.DeviceId, entry.DeploymentScope, entry.DeviceId, CurrentDeviceScope);

    private string PasswordKey(string target) => ConnectionTarget.ValidDeviceId(target)
        ? Main.Preferences.Server.PasswordScope(target, Main.Preferences.DeploymentId)
        : target;

    internal string? CachedPassword(string target) =>
        SecretStore.Unprotect(Main.Settings.PasswordBlobs.GetValueOrDefault(PasswordKey(target)));

    internal void CachePassword(ConnectionProfile profile, string password)
    {
        var target = profile.DeviceId.Length == 0 ? TargetKey(profile) :
            new ServerProfile(profile.ServerMode, profile.Relay).PasswordScope(profile.DeviceId, profile.DeploymentId);
        if (target.Length == 0)
            return;
        if (!Main.Preferences.RememberPasswords || string.IsNullOrEmpty(password))
        {
            Main.Settings.PasswordBlobs.Remove(target);
            RefreshDeviceEntries();
            return;
        }
        // Without a protector the password cannot be stored at all; leave any
        // existing ciphertext alone instead of dropping it.
        if (!SecretStore.Available)
            return;
        var blob = SecretStore.Protect(password);
        if (blob is not null)
            Main.Settings.PasswordBlobs[target] = blob;
        RefreshDeviceEntries();
    }

    internal void RefreshDeviceEntries()
    {
        var scope = CurrentDeviceScope;
        bool IsVisible(string id, string storedScope) => id.Length == 0 ||
            MatchesScopedDevice(id, storedScope, id, scope);
        var lastSeen = new Dictionary<string, DateTime>(StringComparer.OrdinalIgnoreCase);
        foreach (var recent in Recents)
            if (IsVisible(recent.DeviceId, recent.DeploymentScope))
                lastSeen[recent.Target] = recent.LastSeen;

        var ordered = new List<(DateTime Seen, DeviceEntry Entry)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Account devices are device-ID rows. They need both a relay and an
        // account-enabled master; otherwise they cannot be reached.
        if (scope.Length > 0 && scope == AccountDeviceScope && Main.Preferences.ShowAccountDevices)
        {
            foreach (var account in AccountDevices)
            {
                if (account.DeviceId.Length == 0 || !seen.Add(account.DeviceId))
                    continue;
                var local = Devices.FirstOrDefault(d => MatchesScopedDevice(d.Id, d.DeploymentScope, account.DeviceId, scope));
                AddEntry(account.DeviceId, DisplayTitle(local is { Name.Length: > 0 } ? local.Name : account.Name, account.DeviceId, ""),
                    account.DeviceId, account.Owner ? Strings.AccountDevice : Strings.SharedWithYou,
                    account.DeviceId, saved: local, account: account);
            }
        }

        foreach (var device in Devices)
        {
            var key = device.Key;
            if (key.Length == 0 || !IsVisible(device.Id, device.DeploymentScope) || !seen.Add(key))
                continue;
            var byId = device.Id.Length > 0;
            if (byId && !Main.Preferences.RelayEnabled)
                continue;
            AddEntry(key, DisplayTitle(device.Name, device.Id, device.Host),
                byId ? device.Id : $"{device.Host}:{device.Port}",
                device.Group.Length > 0 ? device.Group : Strings.Saved,
                device.Id, device.Host, device.Port, saved: device);
        }

        foreach (var recent in Recents)
        {
            if (recent.Target.Length == 0 || !IsVisible(recent.DeviceId, recent.DeploymentScope) || !seen.Add(recent.Target))
                continue;
            var byId = recent.DeviceId.Length > 0;
            if (byId && !Main.Preferences.RelayEnabled)
                continue;
            AddEntry(recent.Target, DisplayTitle("", recent.DeviceId, recent.Host),
                byId ? recent.DeviceId : Strings.Format(Strings.DirectIpPort, recent.Port),
                Strings.RecentConnections, recent.DeviceId, recent.Host, recent.Port, recent: recent);
        }

        void AddEntry(string key, string title, string subtitle, string source, string deviceId,
            string host = "", int port = 47800, ManagedDevice? saved = null, AccountDevice? account = null,
            RecentConnection? recent = null)
        {
            var seenAt = recent?.LastSeen ?? lastSeen.GetValueOrDefault(key);
            ordered.Add((seenAt, new DeviceEntry
            {
                Key = key, Title = title, Subtitle = subtitle, Source = source,
                IsOnline = Main.Sessions.Any(s => s is { SessionConnected: true, InSession: true, ActiveProfile: { } p } &&
                    (deviceId.Length == 0 ? p.DeviceId.Length == 0 && string.Equals(TargetKey(p), key, StringComparison.OrdinalIgnoreCase)
                        : MatchesScopedDevice(p.DeviceId, DeviceScope(p), deviceId, scope))),
                LastSeenText = DescribeLastSeen(seenAt),
                HasSavedPassword = Main.Settings.PasswordBlobs.ContainsKey(PasswordKey(key)),
                DeviceId = deviceId, Host = host, PortText = port.ToString(CultureInfo.InvariantCulture),
                Saved = saved, Account = account, DeploymentScope = deviceId.Length == 0 ? "" : scope,
                Recent = recent,
            }));
        }

        var filter = DeviceFilter.Trim();
        _deviceCount = ordered.Count;
        var marked = DeviceEntries.Where(e => e.Marked).Select(e => (e.Key, e.DeploymentScope)).ToHashSet();
        _allEntries = ordered.OrderByDescending(item => item.Seen).Select(item => item.Entry).ToList();
        RecentEntries.Clear();
        foreach (var entry in _allEntries
                     .Where(e => e.ShowLastSeen)
                     .OrderByDescending(e => Recents.FirstOrDefault(r => r.Target == e.Key)?.LastSeen ?? DateTime.MinValue)
                     .Take(3))
            RecentEntries.Add(entry);
        if (DeviceDetailOpen && SelectedDevice is { } selected)
        {
            SelectedDevice = _allEntries.FirstOrDefault(e => e.Key == selected.Key && e.DeploymentScope == selected.DeploymentScope);
            DeviceDetailOpen = SelectedDevice != null;
        }
        DeviceEntries.Clear();
        foreach (var entry in _allEntries)
        {
            if (OnlyOnline && !entry.IsOnline) continue;
            if (filter.Length > 0 &&
                !entry.Address.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !entry.Group.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !entry.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !entry.Subtitle.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !entry.Source.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            entry.Marked = marked.Contains((entry.Key, entry.DeploymentScope));
            DeviceEntries.Add(entry);
        }
        BuildGroups();

        OnPropertyChanged(nameof(HasDevices));
        OnPropertyChanged(nameof(HasAnyDevices));
        OnPropertyChanged(nameof(NoMatches));
        OnPropertyChanged(nameof(DeviceCountText));
    }

    private static string DisplayTitle(string name, string deviceId, string host) =>
        name.Length > 0 ? name : deviceId.Length > 0 ? Strings.Format(Strings.DeviceLabel, deviceId) : host;

    private static string DescribeLastSeen(DateTime when)
    {
        if (when == default)
            return "";
        var span = DateTime.Now - when;
        if (span < TimeSpan.FromMinutes(1))
            return Strings.ConnectedJustNow;
        if (span < TimeSpan.FromHours(1))
            return Strings.Format(Strings.ConnectedMinutesAgo, (int)span.TotalMinutes);
        if (span < TimeSpan.FromDays(1))
            return Strings.Format(Strings.ConnectedHoursAgo, (int)span.TotalHours);
        if (span < TimeSpan.FromDays(2))
            return Strings.ConnectedYesterday;
        return Strings.Format(Strings.ConnectedOnDate, when.ToString("MM-dd", CultureInfo.CurrentCulture));
    }

    partial void OnDeviceFilterChanged(string value) => RefreshDeviceEntries();

    // Selecting a row opens the detail pane; the mode buttons then feed the
    // same password prompt the inline Connect button uses. Selecting another
    // row only swaps SelectedDevice, so the pane stays put.
    public void OpenDeviceDetail(DeviceEntry? entry)
    {
        if (entry is null || !IsCurrent(entry))
            return;
        SelectedDevice = entry;
        DeviceDetailOpen = true;
    }

    public void CloseDeviceDetail() => DeviceDetailOpen = false;

    [RelayCommand]
    private void DeleteEntry(DeviceEntry? entry)
    {
        if (entry is null || !IsCurrent(entry))
            return;
        if (SelectedDevice == entry)
            DeviceDetailOpen = false;
        if (entry.Saved is { } device)
        {
            Devices.Remove(device);
        }
        else if (entry.Recent is { } recent)
        {
            Recents.Remove(recent);
        }
        else
        {
            return;
        }
        Main.Settings.PasswordBlobs.Remove(PasswordKey(entry.Key));
        Main.Preferences.SaveSettings();
        RefreshDeviceEntries();
        Notice = Strings.Format(Strings.RemovedDevice, entry.Title);
    }

    [RelayCommand]
    private void ForgetEntryPassword(DeviceEntry? entry)
    {
        if (entry is null || entry.Key.Length == 0 || !IsCurrent(entry))
            return;
        if (SelectedDevice == entry)
            DeviceDetailOpen = false;
        Main.Settings.PasswordBlobs.Remove(PasswordKey(entry.Key));
        Main.Preferences.SaveSettings();
        Notice = Strings.Format(Strings.ClearedDevicePassword, entry.Title);
        RefreshDeviceEntries();
    }

    [RelayCommand]
    private void AddDevice()
    {
        var targetText = NewDeviceId.Trim();
        var name = NewDeviceName.Trim();
        var group = NewDeviceGroup.Trim();
        if (_editing is { } original && (!IsCurrent(original) || original.Saved is { } old && !Devices.Contains(old)))
        {
            DeviceError = Strings.ServerProfileMismatch;
            return;
        }
        if (targetText.Length == 0)
        {
            DeviceError = NewDeviceByDeviceId
                ? Strings.EnterTheDigitDeviceID
                : Strings.LocalHostAddressHint;
            return;
        }

        if (NewDeviceByDeviceId)
        {
            if (!Main.Preferences.RelayEnabled)
            {
                DeviceError = Strings.RelayRequiredForDeviceId;
                return;
            }
            if (!ConnectionTarget.ValidDeviceId(targetText))
            {
                DeviceError = Strings.DeviceIDsMustBeDigits;
                return;
            }
            var scope = CurrentDeviceScope;
            if (scope.Length == 0)
            {
                DeviceError = Strings.ServerProfileMismatch;
                return;
            }
            var existing = Devices.FirstOrDefault(d => MatchesScopedDevice(d.Id, d.DeploymentScope, targetText, scope));
            if (!SaveDevice(existing, new ManagedDevice { Id = targetText, DeploymentScope = scope, Name = name, Group = group })) return;
            Notice = Strings.Format(Strings.AddedDevice, targetText);
            FinishAddingDevice();
            return;
        }

        if (!TryParseLanTarget(targetText, out var host, out var port))
        {
            DeviceError = Strings.DeviceLanHint;
            return;
        }
        var device = Devices.FirstOrDefault(d => d.Id.Length == 0 &&
                                                 string.Equals(d.Host, host, StringComparison.OrdinalIgnoreCase) &&
                                                 d.Port == port);
        if (!SaveDevice(device, new ManagedDevice { Host = host, Port = port, Name = name, Group = group })) return;
        Notice = Strings.Format(Strings.AddedDeviceWithPort, host, port);
        FinishAddingDevice();
    }

    private bool SaveDevice(ManagedDevice? existing, ManagedDevice updated)
    {
        if (_editing != null && existing != null && existing != _editing.Saved)
        {
            DeviceError = Strings.DeviceDuplicate;
            return false;
        }
        RememberGroup(updated.Group);
        if ((_editing?.Saved ?? existing) is { } previous)
            Devices[Devices.IndexOf(previous)] = updated;
        else
            Devices.Add(updated);
        return true;
    }

    internal static bool TryParseLanTarget(string text, out string host, out int port)
    {
        host = text.Trim().Replace('：', ':');
        port = 47800;
        if (host.Length == 0 || host.Any(char.IsWhiteSpace)) return false;
        string suffix;
        if (host.StartsWith('['))
        {
            var end = host.IndexOf(']');
            if (end < 2) return false;
            suffix = host[(end + 1)..];
            host = host[1..end];
            if (!host.Contains(':') || !System.Net.IPAddress.TryParse(host, out _)) return false;
        }
        else
        {
            var colon = host.IndexOf(':');
            if (colon != host.LastIndexOf(':')) return System.Net.IPAddress.TryParse(host, out _);
            suffix = colon < 0 ? "" : host[colon..];
            if (colon >= 0) host = host[..colon];
            if (host.Length == 0 || host.IndexOfAny(['[', ']', '/', '\\']) >= 0) return false;
        }
        return suffix.Length == 0 || suffix.StartsWith(':') &&
            int.TryParse(suffix.AsSpan(1), NumberStyles.None, CultureInfo.InvariantCulture, out port) && port is >= 1 and <= 65535;
    }

    private void FinishAddingDevice()
    {
        _editing = null;
        NewDeviceId = "";
        NewDeviceName = "";
        NewDeviceGroup = "";
        DeviceError = "";
        AddPanelOpen = false;
        Main.Preferences.SaveSettings();
    }

    [RelayCommand]
    private void ClearRecents()
    {
        Recents.Clear();
        Main.Preferences.SaveSettings();
        RefreshDeviceEntries();
        Main.RemoteSession.Status = Strings.ClearedRecentConnections;
    }

    internal void RecordRecent(ConnectionProfile profile)
    {
        var target = TargetKey(profile);
        var scope = DeviceScope(profile);
        var existing = Recents.FirstOrDefault(r => profile.DeviceId.Length > 0
            ? MatchesScopedDevice(r.DeviceId, r.DeploymentScope, target, scope)
            : r.DeviceId.Length == 0 && string.Equals(r.Target, target, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
            Recents.Remove(existing);
        Recents.Insert(0, new RecentConnection
        {
            Target = target,
            DeploymentScope = profile.DeviceId.Length == 0 ? "" : scope,
            Host = profile.Host,
            Port = profile.Port,
            DeviceId = profile.DeviceId,
            LastSeen = DateTime.Now,
        });
        while (Recents.Count > 20)
            Recents.RemoveAt(Recents.Count - 1);
        Main.Preferences.SaveSettings();
    }
}
