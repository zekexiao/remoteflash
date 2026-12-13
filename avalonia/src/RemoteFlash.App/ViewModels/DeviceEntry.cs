using RemoteFlash.App.Services;

namespace RemoteFlash.App.ViewModels;

// How the user picked this device on the detail sheet. Watch and Files both
// establish a normal session first; they only change what the client does
// with it (suppress input, or open the file picker once connected).
public enum DeviceConnectMode
{
    Control,
    Watch,
    Files,
}

// One row of the unified device list. Account devices, saved devices and
// recent connections are three storage shapes for the same user intent
// ("connect to a computer I know"), so the list shows them side by side and
// keeps the underlying record for the row actions.
public sealed partial class DeviceEntry : CommunityToolkit.Mvvm.ComponentModel.ObservableObject
{
    [CommunityToolkit.Mvvm.ComponentModel.ObservableProperty] private bool _marked;
    public bool IsOnline { get; init; }
    public string StatusText => IsOnline ? Strings.DeviceOnline : Strings.DeviceUnknownStatus;
    public string Group => Saved?.Group ?? "";
    public string GroupText => Group.Length == 0 ? Strings.DeviceUngrouped : Group;
    public string Address => IsDeviceId ? DeviceId : Host.Contains(':') ? $"[{Host}]:{PortText}" : $"{Host}:{PortText}";
    public bool CanEditTarget => Account is null;
    public string Key { get; init; } = "";
    public string Title { get; init; } = "";
    public string Subtitle { get; init; } = "";
    public string Source { get; init; } = "";
    public string LastSeenText { get; init; } = "";
    public bool HasSavedPassword { get; init; }
    public string DeviceId { get; init; } = "";
    public string Host { get; init; } = "";
    public string PortText { get; init; } = "47800";

    public ManagedDevice? Saved { get; init; }
    public AccountDevice? Account { get; init; }
    public RecentConnection? Recent { get; init; }

    internal string DeploymentScope { get; init; } = "";

    public ConnectionTargetKind TargetKind =>
        DeviceId.Length > 0 ? ConnectionTargetKind.DeviceId : ConnectionTargetKind.Direct;
    public bool IsDeviceId => TargetKind == ConnectionTargetKind.DeviceId;
    public string TargetLabel => IsDeviceId ? Strings.DeviceID : Strings.DirectIP;

    public bool CanDelete => Saved is not null || Recent is not null;
    public bool ShowLastSeen => LastSeenText.Length > 0;
    public bool HasActions => CanDelete || HasSavedPassword;

    public bool Compact => OperatingSystem.IsAndroid();
}

public sealed record DeviceGroup(string Name, IReadOnlyList<DeviceEntry> Entries, bool Expanded, bool Cards, bool Phone)
{
    public bool Named => Name.Length > 0;
    public string Caption => Named ? Name : Strings.DeviceUngrouped;
    public string Header => $"{(Expanded ? "⌄" : "›")}   {Caption}   {Entries.Count}";
    public bool RowsVisible => Expanded && !Cards;
    public bool CardsVisible => Expanded && Cards;
    public int Columns => Phone ? 1 : 3;
}
