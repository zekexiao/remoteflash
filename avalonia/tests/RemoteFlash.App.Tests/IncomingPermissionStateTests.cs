using RemoteFlash.App.Services;
using Xunit;

namespace RemoteFlash.App.Tests;

public class IncomingPermissionStateTests
{
    private static IncomingSession Session(ulong id, IncomingPermission local, ulong revision = 0,
        bool supports = true) =>
        new(id, 1700000000, 0, "relay", local, revision, supports);

    [Fact]
    public void RapidReverseTogglesFlipTargetAndWaitForNewerHostRevision()
    {
        var state = new IncomingPermissionState();
        var initial = Session(7, IncomingPermission.All);
        state.Reconcile([initial]);

        Assert.False(state.ToggleTarget(initial, IncomingPermission.Control));
        Assert.False(state.Displayed(initial, IncomingPermission.Control));
        Assert.True(state.HasPending(7, IncomingPermission.Control));

        // A second click on the same control reverses the target instead of
        // repeating the first command.
        Assert.True(state.ToggleTarget(initial, IncomingPermission.Control));
        Assert.True(state.Displayed(initial, IncomingPermission.Control));

        // The intermediate snapshot at revision 1 (control off) must not
        // regress the pending target back to off.
        var off = Session(7, IncomingPermission.All & ~IncomingPermission.Control, 1);
        state.Reconcile([off]);
        Assert.True(state.HasPending(7, IncomingPermission.Control));
        Assert.True(state.Displayed(off, IncomingPermission.Control));

        // Revision 2 finally confirms control on and clears the pending target.
        var on = Session(7, IncomingPermission.All, 2);
        state.Reconcile([on]);
        Assert.False(state.HasPending(7, IncomingPermission.Control));
        Assert.True(state.Displayed(on, IncomingPermission.Control));
    }

    [Fact]
    public void HostEchoClearsPendingEvenWhenMergedCommandsReturnToTheOldState()
    {
        var state = new IncomingPermissionState();
        var initial = Session(7, IncomingPermission.All);
        state.Reconcile([initial]);

        Assert.False(state.ToggleTarget(initial, IncomingPermission.Control));
        Assert.True(state.ToggleTarget(initial, IncomingPermission.Control));
        Assert.True(state.HasPending(7, IncomingPermission.Control));

        // Host processed off then on in one tick: the final mask equals the
        // old mask, but the revision advanced and still confirms the target.
        var merged = Session(7, IncomingPermission.All, 2);
        state.Reconcile([merged]);
        Assert.False(state.HasPending(7, IncomingPermission.Control));
        Assert.True(state.Displayed(merged, IncomingPermission.Control));
    }

    [Fact]
    public void FailedCommandOrDisappearingSessionRevertsToAuthoritativeState()
    {
        var state = new IncomingPermissionState();
        var initial = Session(7, IncomingPermission.All);
        state.Reconcile([initial]);
        Assert.False(state.ToggleTarget(initial, IncomingPermission.Upload));
        state.CommandFailed(7, IncomingPermission.Upload);
        Assert.False(state.HasPending(7, IncomingPermission.Upload));
        Assert.True(state.Displayed(initial, IncomingPermission.Upload));

        Assert.False(state.ToggleTarget(initial, IncomingPermission.Upload));
        state.Reconcile([]);
        Assert.False(state.HasPending(7, IncomingPermission.Upload));
        Assert.True(state.Displayed(initial, IncomingPermission.Upload));
    }

    [Fact]
    public void AwaitingContainerRevisionDoesNotClearPendingAndLegacyHostHasNoSwitches()
    {
        var state = new IncomingPermissionState();
        var initial = Session(8, IncomingPermission.All);
        state.Reconcile([initial]);
        Assert.False(state.ToggleTarget(initial, IncomingPermission.Clipboard));

        // A client AllowUpdate changes the effective allow summary but not
        // the host's local switch revision: pending target stays displayed.
        var sameRevision = Session(8, IncomingPermission.All, 0);
        state.Reconcile([sameRevision]);
        Assert.True(state.HasPending(8, IncomingPermission.Clipboard));
        Assert.False(state.Displayed(sameRevision, IncomingPermission.Clipboard));

        // A fresh epoch for the same id drops the unconfirmed target.
        var resetEpoch = Session(8, IncomingPermission.All, 0);
        state.Reconcile([Session(8, IncomingPermission.All, 3)]);
        Assert.True(state.HasPending(8, IncomingPermission.Clipboard));
        state.Reconcile([Session(8, IncomingPermission.All, 1)]);
        Assert.False(state.HasPending(8, IncomingPermission.Clipboard));
        Assert.True(state.Displayed(resetEpoch, IncomingPermission.Clipboard));

        // Hosts that predate local switches (4-field snapshot) drop switches.
        var legacy = Session(8, IncomingPermission.All, supports: false);
        Assert.False(state.ToggleTarget(legacy, IncomingPermission.Control));
        state.Reconcile([legacy]);
        Assert.False(state.HasPending(8, IncomingPermission.Control));
    }
}
