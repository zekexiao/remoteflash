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
        foreach (var device in Main.Settings.Devices)
            Devices.Add(device);
        foreach (var recent in Main.Settings.Recents)
            Recents.Add(recent);
        ScopeLegacyRecords(Main.Settings.EffectiveServer);
    }

    internal void ObserveCollections()
    {
        Devices.CollectionChanged += (_, _) => RefreshDeviceEntries();
        Recents.CollectionChanged += (_, _) => RefreshDeviceEntries();
        AccountDevices.CollectionChanged += (_, _) => RefreshDeviceEntries();
        RefreshDeviceEntries();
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
    [ObservableProperty] private string _newDevicePort = "47800";
    [ObservableProperty] private string _newDeviceName = "";
    [ObservableProperty] private string _newDeviceGroup = "";
    [ObservableProperty, NotifyPropertyChangedFor(nameof(NewDeviceByAddress), nameof(NewDevicePortVisible),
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

    public bool NewDevicePortVisible => !NewDeviceByDeviceId;
    public string NewDeviceLabel => NewDeviceByDeviceId ? Strings.DeviceID : Strings.HostAddress;
    public string NewDevicePlaceholder => NewDeviceByDeviceId ? "123456789" : "192.168.1.20";

    partial void OnNewDeviceByDeviceIdChanged(bool value)
    {
        if (value && NewDevicePort.Length == 0)
            NewDevicePort = "47800";
    }

    [ObservableProperty] private string _deviceFilter = "";
    [ObservableProperty] private string _deviceError = "";
    [ObservableProperty] private bool _addPanelOpen;
    [ObservableProperty] private string _notice = "";
    [ObservableProperty] private DeviceEntry? _selectedDevice;
    [ObservableProperty] private bool _deviceDetailOpen;
    private int _deviceCount;

    public double DeviceDetailWidth => Main.IsAndroid ? 340 : 400;

    public ObservableCollection<DeviceEntry> DeviceEntries { get; } = [];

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

    internal void ScopeLegacyRecords(ServerProfile server)
    {
        var scope = LegacyDeviceScope(server);
        if (scope.Length == 0)
            return;
        foreach (var device in Devices.Where(device => device.Id.Length > 0 && device.DeploymentScope.Length == 0))
            device.DeploymentScope = scope;
        foreach (var recent in Recents.Where(recent => recent.DeviceId.Length > 0 && recent.DeploymentScope.Length == 0))
            recent.DeploymentScope = scope;
    }

    internal static string LegacyDeviceScope(ServerProfile server) =>
        server.Mode == ServerMode.Legacy ? server.DeviceScope("") : "";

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
        var lastSeen = new Dictionary<string, DateTime>(StringComparer.Ordinal);
        foreach (var recent in Recents)
            if (IsVisible(recent.DeviceId, recent.DeploymentScope))
                lastSeen[recent.Target] = recent.LastSeen;

        var ordered = new List<(DateTime Seen, DeviceEntry Entry)>();
        var seen = new HashSet<string>(StringComparer.Ordinal);

        // Account devices are device-ID rows. They need both a relay and an
        // account-enabled master; otherwise they cannot be reached.
        if (scope.Length > 0 && scope == AccountDeviceScope && Main.Preferences.ShowAccountDevices)
        {
            foreach (var account in AccountDevices)
            {
                if (account.DeviceId.Length == 0 || !seen.Add(account.DeviceId))
                    continue;
                AddEntry(account.DeviceId, DisplayTitle(account.Name, account.DeviceId, ""),
                    account.DeviceId, account.Owner ? Strings.AccountDevice : Strings.SharedWithYou,
                    account.DeviceId, account: account);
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
                LastSeenText = DescribeLastSeen(seenAt),
                HasSavedPassword = Main.Settings.PasswordBlobs.ContainsKey(PasswordKey(key)),
                DeviceId = deviceId, Host = host, PortText = port.ToString(CultureInfo.InvariantCulture),
                Saved = saved, Account = account, ServerMode = Main.Preferences.ConnectionMode,
                DeploymentScope = deviceId.Length == 0 ? "" : scope,
                Recent = recent,
            }));
        }

        var filter = DeviceFilter.Trim();
        _deviceCount = ordered.Count;
        DeviceEntries.Clear();
        foreach (var (_, entry) in ordered
                     .OrderByDescending(item => item.Seen == default ? DateTime.MinValue : item.Seen))
        {
            if (filter.Length > 0 &&
                !entry.Title.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !entry.Subtitle.Contains(filter, StringComparison.OrdinalIgnoreCase) &&
                !entry.Source.Contains(filter, StringComparison.OrdinalIgnoreCase))
                continue;
            DeviceEntries.Add(entry);
        }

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
            if (existing is null)
                Devices.Add(new ManagedDevice { Id = targetText, DeploymentScope = scope, Name = name, Group = group });
            else
            {
                existing.Name = name;
                existing.Group = group;
                RefreshDeviceEntries();
            }
            Notice = Strings.Format(Strings.AddedDevice, targetText);
            FinishAddingDevice();
            return;
        }

        if (!TryParseLanTarget(targetText, out var host, out var explicitPort))
        {
            DeviceError = Strings.SpacesInHostAddress;
            return;
        }
        var portText = explicitPort > 0 ? explicitPort.ToString(CultureInfo.InvariantCulture) : NewDevicePort;
        if (!int.TryParse(portText, out var port) || port is < 1 or > 65535)
        {
            DeviceError = Strings.InvalidPort;
            return;
        }
        var device = Devices.FirstOrDefault(d => d.Id.Length == 0 &&
                                                 string.Equals(d.Host, host, StringComparison.OrdinalIgnoreCase) &&
                                                 d.Port == port);
        if (device is null)
            Devices.Add(new ManagedDevice { Host = host, Port = port, Name = name, Group = group });
        else
        {
            device.Name = name;
            device.Group = group;
            RefreshDeviceEntries();
        }
        Notice = Strings.Format(Strings.AddedDeviceWithPort, host, port);
        FinishAddingDevice();
    }

    // Accepts "192.168.1.20" or "192.168.1.20:47800"; a bare IPv6 literal keeps
    // its colons and takes the port from the dedicated field.
    private static bool TryParseLanTarget(string text, out string host, out int port)
    {
        host = text;
        port = 0;
        if (text.Any(char.IsWhiteSpace))
            return false;
        var colon = text.LastIndexOf(':');
        if (colon > 0 && text.IndexOf(':') == colon)
        {
            if (!int.TryParse(text[(colon + 1)..], out var parsed))
                return false;
            host = text[..colon];
            port = parsed;
        }
        return host.Length > 0;
    }

    private void FinishAddingDevice()
    {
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
