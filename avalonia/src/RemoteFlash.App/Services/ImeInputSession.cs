namespace RemoteFlash.App.Services;

// Shared lifecycle for one open IME session. The native Android bridge reports
// dismissal (hidden view focus loss or the system hiding the soft keyboard);
// this class makes that notification idempotent and pairs it with Stop() so a
// stale/dismissed bridge can never keep SessionView believing the IME is open.
public sealed class ImeInputSession
{
    private ImeInputBridge? _bridge;
    private Action? _onDismissed;
    private bool _open;

    public bool IsOpen => _open;
    public bool UsesNativeBridge => _open && _bridge is not null;

    public static bool CanSend(bool imeOn, bool watchMode, bool canUseIme) =>
        imeOn && !watchMode && canUseIme;

    public void Start(ImeInputBridge? bridge, Action<string> send, Action onDismissed)
    {
        if (_open)
            Stop();
        _open = true;
        _bridge = bridge;
        _onDismissed = onDismissed;
        bridge?.Start(send, HandleDismissed);
    }

    public void Stop()
    {
        if (!_open && _bridge is null)
            return;
        _open = false;
        var bridge = _bridge;
        _bridge = null;
        _onDismissed = null;
        bridge?.Stop();
    }

    private void HandleDismissed()
    {
        if (!_open)
            return;
        _open = false;
        var bridge = _bridge;
        _bridge = null;
        var onDismissed = _onDismissed;
        _onDismissed = null;
        // The bridge initiated the dismissal; Stop is idempotent and ensures
        // focus/keyboard cleanup even if the owner callback does not call Stop.
        bridge?.Stop();
        onDismissed?.Invoke();
    }
}
