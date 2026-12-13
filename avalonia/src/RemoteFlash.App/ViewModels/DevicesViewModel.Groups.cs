using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlash.App.Services;

namespace RemoteFlash.App.ViewModels;

public sealed partial class DevicesViewModel
{
    private List<DeviceEntry> _allEntries = [];
    private DeviceEntry? _editing;
    private bool _moving;
    private bool _loadingSettings;
    private string? _originalGroup;
    [ObservableProperty] private bool _onlyOnline;
    [ObservableProperty] private bool _cards;
    [ObservableProperty] private bool _groupEditorOpen;
    [ObservableProperty] private bool _deletingGroup;
    [ObservableProperty] private string _groupName = "";
    [ObservableProperty] private string _groupError = "";
    [ObservableProperty] private string _editorTitle = "";
    [ObservableProperty] private string _groupTitle = "";
    [ObservableProperty] private bool _targetEditable = true;
    [ObservableProperty] private IReadOnlyList<DeviceGroup> _groups = [];
    [ObservableProperty] private IReadOnlyList<string> _destinations = [];
    [ObservableProperty] private int _destinationIndex;

    partial void OnOnlyOnlineChanged(bool value) => RefreshDeviceEntries();
    partial void OnCardsChanged(bool value)
    {
        if (_loadingSettings) return;
        Main.Settings.DeviceCards = value;
        BuildGroups();
        Main.Preferences.SaveSettings();
    }

    private void RememberGroup(string name)
    {
        if (name.Length > 0 && !Main.Settings.DeviceGroups.Contains(name)) Main.Settings.DeviceGroups.Add(name);
    }

    private void BuildGroups()
    {
        var names = Main.Settings.DeviceGroups.Concat(_allEntries.Select(e => e.Group))
            .Where(n => !string.IsNullOrWhiteSpace(n)).Distinct().ToList();
        var options = new[] { Strings.DeviceUngrouped }.Concat(names).ToList();
        if (!Destinations.SequenceEqual(options))
        {
            Destinations = options;
            DestinationIndex = 0;
        }
        var searching = !string.IsNullOrWhiteSpace(DeviceFilter);
        var lookup = DeviceEntries.ToLookup(e => e.Group);
        Groups = names.Append("").Where(n => lookup.Contains(n) || n.Length > 0 && !searching && !OnlyOnline)
            .Select(n => new DeviceGroup(n, lookup[n].ToList(), searching || !Main.Settings.CollapsedDeviceGroups.Contains(n),
                Cards, Main.IsAndroid)).ToList();
    }

    internal void ToggleGroup(DeviceGroup group)
    {
        if (!string.IsNullOrWhiteSpace(DeviceFilter)) return;
        if (!Main.Settings.CollapsedDeviceGroups.Remove(group.Name)) Main.Settings.CollapsedDeviceGroups.Add(group.Name);
        BuildGroups();
        Main.Preferences.SaveSettings();
    }

    internal void EditGroup(DeviceGroup? group, bool delete = false)
    {
        AddPanelOpen = false;
        _originalGroup = group?.Name;
        GroupName = group?.Name ?? "";
        GroupTitle = delete ? Strings.DeviceRemoveGroup : group == null ? Strings.DeviceNewGroup : Strings.DeviceRenameGroup;
        DeletingGroup = delete;
        GroupError = "";
        GroupEditorOpen = true;
    }

    [RelayCommand]
    private void ApplyGroup()
    {
        var name = DeletingGroup ? "" : GroupName.Trim();
        if (!DeletingGroup && (name.Length == 0 || name == Strings.DeviceUngrouped ||
            name != _originalGroup && (Destinations.Contains(name) || Devices.Any(d => d.Group == name))))
        {
            GroupError = Strings.DeviceGroupInvalid;
            return;
        }
        if (_originalGroup is { } old)
        {
            var index = Main.Settings.DeviceGroups.IndexOf(old);
            if (index >= 0)
            {
                if (DeletingGroup) Main.Settings.DeviceGroups.RemoveAt(index);
                else Main.Settings.DeviceGroups[index] = name;
            }
            if (Main.Settings.CollapsedDeviceGroups.Remove(old) && !DeletingGroup)
                Main.Settings.CollapsedDeviceGroups.Add(name);
            foreach (var device in Devices.Where(d => d.Group == old)) device.Group = name;
        }
        RememberGroup(name);
        GroupEditorOpen = false;
        RefreshDeviceEntries();
        Main.Preferences.SaveSettings();
    }

    private IEnumerable<DeviceEntry> VisibleEntries => Groups.Where(g => g.Expanded).SelectMany(g => g.Entries);

    [RelayCommand]
    private void SelectVisible()
    {
        var mark = VisibleEntries.Any(e => !e.Marked);
        foreach (var entry in VisibleEntries) entry.Marked = mark;
    }

    [RelayCommand]
    private void MoveMarked()
    {
        var selected = VisibleEntries.Where(e => e.Marked && IsCurrent(e)).ToList();
        if (selected.Count == 0 || DestinationIndex < 0 || DestinationIndex >= Destinations.Count)
        {
            Notice = Strings.DeviceSelectFirst;
            return;
        }
        var name = DestinationIndex == 0 ? "" : Destinations[DestinationIndex];
        _moving = true;
        try
        {
            foreach (var entry in selected)
            {
                entry.Marked = false;
                if (entry.Saved is { } saved) saved.Group = name;
                else if (name.Length > 0)
                    Devices.Add(new ManagedDevice { Id = entry.DeviceId, DeploymentScope = entry.DeploymentScope,
                        Host = entry.Host, Port = int.Parse(entry.PortText, System.Globalization.CultureInfo.InvariantCulture), Group = name });
            }
        }
        finally { _moving = false; }
        Notice = "";
        RefreshDeviceEntries();
        Main.Preferences.SaveSettings();
    }

    internal void EditDevice(DeviceEntry? entry)
    {
        if (entry != null && !IsCurrent(entry)) return;
        _editing = entry;
        EditorTitle = entry == null ? Strings.AddDevice : Strings.DeviceEdit;
        TargetEditable = entry?.CanEditTarget ?? true;
        NewDeviceByDeviceId = entry?.IsDeviceId ?? Main.Preferences.RelayEnabled;
        NewDeviceId = entry?.Address ?? "";
        NewDeviceName = entry?.Saved?.Name ?? entry?.Account?.Name ?? "";
        NewDeviceGroup = entry?.Group ?? "";
        DeviceError = "";
        DeviceDetailOpen = GroupEditorOpen = false;
        AddPanelOpen = true;
    }
}
