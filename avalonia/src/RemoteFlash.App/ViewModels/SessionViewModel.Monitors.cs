using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using RemoteFlash.App.Services;
using RemoteFlash.Native;

namespace RemoteFlash.App.ViewModels;

// One selectable host display in the monitor panel.
public sealed partial class MonitorOption : ObservableObject
{
    public MonitorOption(int index, string name, int width, int height, bool primary, bool current)
    {
        Index = index;
        Name = name;
        Width = width;
        Height = height;
        Primary = primary;
        Current = current;
    }

    public int Index { get; }
    public string Name { get; }
    public int Width { get; }
    public int Height { get; }
    public bool Primary { get; }

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Label))]
    private bool _current;

    [ObservableProperty]
    private bool _selectable = true;

    public string Label
    {
        get
        {
            var parts = new List<string> { Name, $"{Width}×{Height}" };
            if (Primary)
                parts.Add(Strings.MonitorPrimary);
            if (Current)
                parts.Add(Strings.MonitorCurrent);
            return string.Join(" · ", parts);
        }
    }
}

public sealed partial class SessionViewModel
{
    private readonly MonitorPanelState _monitorState;
    private int _monitorSwitchIndex = -1;

    public ObservableCollection<MonitorOption> Monitors { get; } = new();

    [ObservableProperty]
    private string _monitorStatus = Strings.MonitorHint;

    public bool MonitorsVisible => _monitorState.Open;
    public bool CanRefreshMonitors => _monitorState.Allowed && _monitorState.Open &&
        !_monitorState.ListPending && !_monitorState.SwitchPending;

    internal bool CanManageMonitors => InSession && !_closing && SessionConnected && !WatchMode &&
        _session is { Connected: true, CanManageMonitors: true };

    internal void OpenMonitors()
    {
        if (!CanManageMonitors)
            return;
        _monitorState.SetAccess(true);
        if (!_monitorState.OpenPanel())
            return;
        VirtualDisplayVisible = false;
        Monitors.Clear();
        _monitorSwitchIndex = -1;
        RequestMonitorList(announce: true);
    }

    internal void RefreshMonitors()
    {
        if (!CanManageMonitors)
        {
            ResetMonitors();
            return;
        }
        _monitorState.SetAccess(true);
        if (!_monitorState.Open)
            return;
        RequestMonitorList(announce: true);
    }

    partial void OnVirtualDisplayVisibleChanged(bool value)
    {
        if (value)
            HideMonitors();
    }

    internal void HideMonitors()
    {
        _monitorState.ClosePanel();
        _monitorSwitchIndex = -1;
        Monitors.Clear();
        MonitorStatus = Strings.MonitorHint;
        NotifyMonitorUi();
    }

    private void RequestMonitorList(bool announce)
    {
        var id = _monitorState.BeginList(Environment.TickCount64);
        if (id == 0)
        {
            NotifyMonitorUi();
            return;
        }
        if (!Session.RequestMonitorList(id))
        {
            _monitorState.FailList(id);
            if (announce)
                MonitorStatus = Strings.MonitorSendFailed;
            UpdateMonitorOptions();
            NotifyMonitorUi();
            return;
        }
        if (announce)
            MonitorStatus = Strings.MonitorLoading;
        UpdateMonitorOptions();
        NotifyMonitorUi();
    }

    internal void SelectMonitor(MonitorOption? option)
    {
        if (option is null || !CanManageMonitors || !_monitorState.Open || option.Current || !option.Selectable)
            return;
        _monitorState.SetAccess(true);
        var id = _monitorState.BeginSwitch(Environment.TickCount64);
        if (id == 0)
            return;
        if (!Session.RequestMonitorSwitch(id, option.Index))
        {
            _monitorState.FailSwitch(id);
            MonitorStatus = Strings.MonitorSendFailed;
            UpdateMonitorOptions();
            NotifyMonitorUi();
            return;
        }
        _monitorSwitchIndex = option.Index;
        MonitorStatus = Strings.MonitorWaiting;
        UpdateMonitorOptions();
        NotifyMonitorUi();
    }

    private void PollMonitors()
    {
        if (!CanManageMonitors)
        {
            if (_monitorState.Allowed || _monitorState.Open || _monitorState.ListPending || _monitorState.SwitchPending ||
                Monitors.Count > 0)
                ResetMonitors();
            return;
        }
        _monitorState.SetAccess(true);
        if (!_monitorState.Open)
            return;

        while (Session.TryTakeMonitorList() is { } listing)
        {
            if (!_monitorState.CompleteList(listing.RequestId))
                continue;
            if (listing.Status == 0)
            {
                ApplyMonitorListing(listing.Monitors);
                MonitorStatus = Monitors.Count > 0 ? Strings.MonitorSelect : Strings.MonitorNone;
                if (_monitorState.SwitchPending)
                    MonitorStatus = Strings.MonitorWaiting;
            }
            else
            {
                MonitorStatus = listing.Status switch
                {
                    1 => Strings.MonitorDenied,
                    2 => Strings.MonitorBusy,
                    _ => Strings.MonitorListFailed,
                };
            }
        }

        while (Session.TryTakeMonitorSwitchResult(out var requestId, out var status))
        {
            if (!_monitorState.CompleteSwitch(requestId))
                continue;
            HandleMonitorSwitchResult(status);
        }

        var (listTimedOut, switchTimedOut) = _monitorState.Expire(Environment.TickCount64);
        if (listTimedOut)
        {
            MonitorStatus = Strings.MonitorTimeout;
            UpdateMonitorOptions();
        }
        if (switchTimedOut)
        {
            _monitorSwitchIndex = -1;
            MonitorStatus = Strings.MonitorSwitchTimeout;
        }
        UpdateMonitorOptions();
        NotifyMonitorUi();
    }

    private void ApplyMonitorListing(IReadOnlyList<RemoteMonitorEntry> entries)
    {
        Monitors.Clear();
        foreach (var entry in entries)
            Monitors.Add(new MonitorOption(entry.Index, entry.Name, entry.Width, entry.Height, entry.Primary, entry.Current));
        UpdateMonitorOptions();
    }

    private void HandleMonitorSwitchResult(int status)
    {
        switch (status)
        {
            case 0:
                ApplyMonitorSelection(_monitorSwitchIndex);
                _monitorSwitchIndex = -1;
                RequestMonitorList(announce: false);
                MonitorStatus = Strings.MonitorSwitched;
                break;
            case 1:
                _monitorSwitchIndex = -1;
                MonitorStatus = Strings.MonitorDenied;
                break;
            case 2:
                _monitorSwitchIndex = -1;
                MonitorStatus = Strings.MonitorBusy;
                break;
            case 4:
                _monitorSwitchIndex = -1;
                MonitorStatus = Strings.MonitorNotFound;
                break;
            case 5:
                _monitorSwitchIndex = -1;
                MonitorStatus = Strings.MonitorConflict;
                break;
            default:
                _monitorSwitchIndex = -1;
                MonitorStatus = Strings.MonitorFailed;
                break;
        }
        UpdateMonitorOptions();
        NotifyMonitorUi();
    }

    private void ApplyMonitorSelection(int index)
    {
        if (index < 0)
            return;
        foreach (var option in Monitors)
            option.Current = option.Index == index;
    }

    private void UpdateMonitorOptions()
    {
        var busy = _monitorState.ListPending || _monitorState.SwitchPending;
        foreach (var option in Monitors)
            option.Selectable = !busy && !option.Current;
    }

    internal void ResetMonitors()
    {
        _monitorState.SetAccess(false);
        _monitorSwitchIndex = -1;
        if (Monitors.Count > 0)
            Monitors.Clear();
        MonitorStatus = Strings.MonitorHint;
        NotifyMonitorUi();
    }

    private void NotifyMonitorUi()
    {
        OnPropertyChanged(nameof(MonitorsVisible));
        OnPropertyChanged(nameof(CanRefreshMonitors));
    }
}
