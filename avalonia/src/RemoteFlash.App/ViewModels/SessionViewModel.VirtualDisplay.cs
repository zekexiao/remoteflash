using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace RemoteFlash.App.ViewModels;

public sealed partial class SessionViewModel
{
    private uint _displaySequence;
    private uint _displayRequest;
    private long _displayDeadline;
    private bool _displayActive;
    private bool _displayPending;
    private bool _displayUnknown;

    [ObservableProperty] private bool _virtualDisplayVisible;
    [ObservableProperty] private string _virtualDisplayStatus = Strings.DisplayOriginal;

    internal bool CanManageVirtualDisplay => InSession && !_closing && SessionConnected && !WatchMode &&
        _session is { Connected: true, CanManageVirtualDisplay: true };

    public string AddDisplayLabel => _displayPending || _displayUnknown ? Strings.DisplayRetry : Strings.AddDisplay;
    private bool CanAddDisplay() => _displayDeadline == 0 && (!_displayActive || _displayPending || _displayUnknown);
    private bool CanRestoreDisplay() => _displayDeadline == 0 && (_displayActive || _displayUnknown);

    [RelayCommand(CanExecute = nameof(CanAddDisplay))]
    private void AddDisplay() => SendDisplayRequest(true);

    [RelayCommand(CanExecute = nameof(CanRestoreDisplay))]
    private void RestoreDisplay() => SendDisplayRequest(false);

    [RelayCommand]
    private void HideDisplay() => VirtualDisplayVisible = false;

    private void SendDisplayRequest(bool add)
    {
        if (!CanManageVirtualDisplay || !(add ? CanAddDisplay() : CanRestoreDisplay()))
            return;
        if (++_displaySequence == 0)
            _displaySequence++;
        if (!Session.RequestVirtualDisplay(_displaySequence, add))
        {
            VirtualDisplayStatus = Strings.DisplaySendFailed;
            return;
        }
        _displayRequest = _displaySequence;
        _displayDeadline = Environment.TickCount64 + 15000;
        UpdateDisplayActions(Strings.DisplayWaiting);
    }

    private void PollVirtualDisplay()
    {
        if (!CanManageVirtualDisplay)
        {
            VirtualDisplayVisible = false;
            return;
        }
        while (Session.TryFetchVirtualDisplayResult(out var id, out var status, out var active))
        {
            if (id == 0 || id != _displayRequest)
                continue;
            _displayRequest = 0;
            _displayDeadline = 0;
            _displayUnknown = false;
            _displayActive = active;
            _displayPending = status == 5;
            UpdateDisplayActions(status switch
            {
                0 => active ? Strings.DisplayActive : Strings.DisplayOriginal,
                1 => Strings.DisplayDenied,
                2 => Strings.DisplayBusy,
                3 => Strings.DisplayDriver,
                5 => Strings.DisplayPending,
                6 => Strings.DisplayConflict,
                _ => Strings.DisplayFailed,
            });
        }
        if (_displayDeadline != 0 && Environment.TickCount64 >= _displayDeadline)
        {
            // Keep accepting a late reply until a newer request is sent.
            _displayDeadline = 0;
            _displayUnknown = true;
            UpdateDisplayActions(Strings.DisplayTimeout);
        }
    }

    private void ResetVirtualDisplay()
    {
        VirtualDisplayVisible = false;
        _displayRequest = 0;
        _displayDeadline = 0;
        _displayActive = _displayPending = _displayUnknown = false;
        UpdateDisplayActions(Strings.DisplayOriginal);
    }

    private void UpdateDisplayActions(string status)
    {
        VirtualDisplayStatus = status;
        OnPropertyChanged(nameof(AddDisplayLabel));
        AddDisplayCommand.NotifyCanExecuteChanged();
        RestoreDisplayCommand.NotifyCanExecuteChanged();
    }
}
