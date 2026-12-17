
namespace RemoteFlash.App.ViewModels;

internal struct InitialConnectionProbe
{
    private static readonly TimeSpan ProbeWindow = TimeSpan.FromSeconds(8);
    private DateTime? _startedUtc;
    private bool _hostAnswered;
    private bool _hostProbeStarted;

    internal void NoteHostAnswer() => _hostAnswered = true;

    internal ConnectStage? Poll(ConnectStage stage, DateTime now)
    {
        if (stage is ConnectStage.Handshaking or ConnectStage.Activating)
            NoteHostAnswer();
        if (_hostAnswered)
            return null;
        if (stage == ConnectStage.HostUnavailable)
            return stage;
        if (stage is not (ConnectStage.Rendezvous or ConnectStage.Probing or ConnectStage.NoForwarder))
            return null;

        if (stage == ConnectStage.Probing && !_hostProbeStarted)
        {
            _hostProbeStarted = true;
            _startedUtc = now;
        }
        else
        {
            _startedUtc ??= now;
        }
        return now - _startedUtc.Value >= ProbeWindow ? stage : null;
    }
}
