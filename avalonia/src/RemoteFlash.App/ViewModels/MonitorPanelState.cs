namespace RemoteFlash.App.ViewModels;

// Pure request/result/timeout state for the host monitor panel. Kept free of
// native calls so watch-mode gating, late replies and cleanup are unit-tested
// without starting a session.
internal sealed class MonitorPanelState
{
    public const long ListTimeoutMs = 10_000;
    public const long SwitchTimeoutMs = 15_000;

    private readonly Action<uint>? _cancel;
    private uint _nextListId = 1;
    private uint _nextSwitchId = 1;

    public MonitorPanelState(Action<uint>? cancel = null)
    {
        _cancel = cancel;
    }

    public bool Allowed { get; private set; }
    public bool Open { get; private set; }
    public uint ListRequestId { get; private set; }
    public long ListDeadlineMs { get; private set; }
    public uint SwitchRequestId { get; private set; }
    public long SwitchDeadlineMs { get; private set; }

    public bool ListPending => ListRequestId != 0;
    public bool SwitchPending => SwitchRequestId != 0;

    public void SetAccess(bool allowed)
    {
        if (!allowed)
            Reset();
        Allowed = allowed;
    }

    public void Reset()
    {
        Open = false;
        ClearRequests();
    }

    public bool OpenPanel()
    {
        if (!Allowed)
            return false;
        Open = true;
        return true;
    }

    public void ClosePanel()
    {
        Open = false;
        ClearRequests();
    }

    public uint BeginList(long nowMs)
    {
        if (!Allowed || !Open)
            return 0;
        if (ListPending)
            ClearListRequest(true);
        ListRequestId = NextId(ref _nextListId);
        ListDeadlineMs = nowMs + ListTimeoutMs;
        return ListRequestId;
    }

    public void FailList(uint requestId)
    {
        if (ListRequestId == requestId)
            ClearListRequest(false);
    }

    public bool CompleteList(uint requestId)
    {
        if (requestId == 0 || requestId != ListRequestId)
            return false;
        ClearListRequest(false);
        return true;
    }

    public uint BeginSwitch(long nowMs)
    {
        if (!Allowed || !Open || SwitchPending)
            return 0;
        SwitchRequestId = NextId(ref _nextSwitchId);
        SwitchDeadlineMs = nowMs + SwitchTimeoutMs;
        return SwitchRequestId;
    }

    public void FailSwitch(uint requestId)
    {
        if (SwitchRequestId == requestId)
            ClearSwitchRequest(false);
    }

    public bool CompleteSwitch(uint requestId)
    {
        if (requestId == 0 || requestId != SwitchRequestId)
            return false;
        ClearSwitchRequest(false);
        return true;
    }

    public (bool ListTimedOut, bool SwitchTimedOut) Expire(long nowMs)
    {
        var list = ListPending && nowMs >= ListDeadlineMs;
        if (list)
            ClearListRequest(true);
        var monitorSwitch = SwitchPending && nowMs >= SwitchDeadlineMs;
        if (monitorSwitch)
            ClearSwitchRequest(true);
        return (list, monitorSwitch);
    }

    private void ClearRequests()
    {
        ClearListRequest(true);
        ClearSwitchRequest(true);
    }

    private void ClearListRequest(bool cancel)
    {
        var id = ListRequestId;
        ListRequestId = 0;
        ListDeadlineMs = 0;
        if (cancel && id != 0)
            _cancel?.Invoke(id);
    }

    private void ClearSwitchRequest(bool cancel)
    {
        var id = SwitchRequestId;
        SwitchRequestId = 0;
        SwitchDeadlineMs = 0;
        if (cancel && id != 0)
            _cancel?.Invoke(id);
    }

    private static uint NextId(ref uint next)
    {
        var id = next++;
        if (id == 0)
            id = next++;
        return id;
    }
}
