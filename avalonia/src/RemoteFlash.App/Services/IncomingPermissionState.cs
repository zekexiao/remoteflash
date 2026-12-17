
namespace RemoteFlash.App.Services;

// Tracks unconfirmed host-local switch targets for the incoming-connections
// panel. The host echoes an incoming snapshot with a monotonic local
// permission revision after every accepted switch command, so a pending
// target survives stale snapshots and clears only when a newer snapshot
// carries that target (or the session disappears / the write failed).
internal sealed class IncomingPermissionState
{
    private readonly Dictionary<(ulong SessionId, IncomingPermission Permission), bool> _pending = [];
    private readonly Dictionary<ulong, ulong> _observedRevisions = [];

    internal bool Displayed(IncomingSession session, IncomingPermission permission) =>
        _pending.TryGetValue((session.Id, permission), out var pending) ? pending : session.IsEnabled(permission);

    internal bool HasPending(ulong sessionId, IncomingPermission permission) =>
        _pending.ContainsKey((sessionId, permission));

    internal bool ToggleTarget(IncomingSession session, IncomingPermission permission)
    {
        var target = !Displayed(session, permission);
        _pending[(session.Id, permission)] = target;
        return target;
    }

    internal void CommandFailed(ulong sessionId, IncomingPermission permission) =>
        _pending.Remove((sessionId, permission));

    internal void Clear()
    {
        _pending.Clear();
        _observedRevisions.Clear();
    }

    internal void Reconcile(IReadOnlyList<IncomingSession> sessions)
    {
        var activeIds = new HashSet<ulong>();
        foreach (var session in sessions)
        {
            activeIds.Add(session.Id);
            if (!session.SupportsLocalSwitches)
            {
                ClearPending(session.Id);
                _observedRevisions.Remove(session.Id);
                continue;
            }
            if (!_observedRevisions.TryGetValue(session.Id, out var observed))
            {
                _observedRevisions[session.Id] = session.LocalRevision;
                continue;
            }
            if (session.LocalRevision == observed)
                continue;
            if (session.LocalRevision < observed)
            {
                // A fresh host epoch for the same id: unconfirmed targets are stale.
                ClearPending(session.Id);
            }
            else
            {
                foreach (var key in _pending.Keys.Where(k => k.SessionId == session.Id).ToList())
                {
                    if (session.IsEnabled(key.Permission) == _pending[key])
                        _pending.Remove(key);
                }
            }
            _observedRevisions[session.Id] = session.LocalRevision;
        }
        foreach (var key in _pending.Keys.Where(k => !activeIds.Contains(k.SessionId)).ToList())
            _pending.Remove(key);
        foreach (var id in _observedRevisions.Keys.Where(id => !activeIds.Contains(id)).ToList())
            _observedRevisions.Remove(id);
    }

    private void ClearPending(ulong sessionId)
    {
        foreach (var key in _pending.Keys.Where(k => k.SessionId == sessionId).ToList())
            _pending.Remove(key);
    }
}
