using RemoteFlash.App.ViewModels;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class MonitorPanelStateTests
{
    [Fact]
    public void ListRequestReplacementCancelsOldIdAndIgnoresLateReplies()
    {
        var canceled = new List<uint>();
        var state = new MonitorPanelState(canceled.Add);
        state.SetAccess(true);
        Assert.True(state.OpenPanel());

        var first = state.BeginList(1000);
        Assert.NotEqual(0u, first);
        Assert.True(state.ListPending);

        var replacement = state.BeginList(1001);
        Assert.NotEqual(0u, replacement);
        Assert.NotEqual(first, replacement);
        Assert.Equal(new[] { first }, canceled); // old pending request was released
        Assert.False(state.CompleteList(first)); // late reply for old id ignored
        Assert.True(state.ListPending);           // did not release the new request
        Assert.False(state.CompleteList(replacement + 1));
        Assert.True(state.CompleteList(replacement));
        Assert.False(state.CompleteList(replacement)); // duplicate reply ignored
        Assert.Equal(new[] { first }, canceled);        // completing does not cancel
        Assert.False(state.ListPending);

        var failed = state.BeginList(2000);
        state.FailList(failed);
        Assert.False(state.ListPending);
        var retry = state.BeginList(2001);
        Assert.NotEqual(0u, retry);
        Assert.NotEqual(failed, retry);
        Assert.True(state.CompleteList(retry));
    }

    [Fact]
    public void ListAndSwitchTimeoutsCancelIdsClearPendingAndAllowRetry()
    {
        var canceled = new List<uint>();
        var state = new MonitorPanelState(canceled.Add);
        state.SetAccess(true);
        state.OpenPanel();
        var list = state.BeginList(1000);
        Assert.NotEqual(0u, list);
        Assert.Equal((false, false), state.Expire(1000 + MonitorPanelState.ListTimeoutMs - 1));
        Assert.Empty(canceled);
        var listExpired = state.Expire(1000 + MonitorPanelState.ListTimeoutMs);
        Assert.True(listExpired.ListTimedOut);
        Assert.False(listExpired.SwitchTimedOut);
        Assert.False(state.ListPending);
        Assert.Equal(new[] { list }, canceled);
        Assert.False(state.CompleteList(list)); // late reply after timeout ignored

        var switchRequest = state.BeginSwitch(3000);
        Assert.NotEqual(0u, switchRequest);
        Assert.True(state.SwitchPending);
        Assert.Equal(0u, state.BeginSwitch(3001)); // duplicate switch blocked
        Assert.False(state.CompleteSwitch(switchRequest + 1));
        Assert.True(state.SwitchPending);
        var switchExpired = state.Expire(3000 + MonitorPanelState.SwitchTimeoutMs);
        Assert.False(switchExpired.ListTimedOut);
        Assert.True(switchExpired.SwitchTimedOut);
        Assert.False(state.SwitchPending);
        Assert.Equal(new[] { list, switchRequest }, canceled);
        Assert.False(state.CompleteSwitch(switchRequest));

        var retried = state.BeginSwitch(100_000);
        Assert.NotEqual(0u, retried);
        Assert.NotEqual(switchRequest, retried);
        Assert.True(state.CompleteSwitch(retried));
        Assert.Equal(new[] { list, switchRequest }, canceled);
    }

    [Fact]
    public void ClosingPanelAndWatchModeCancelPendingAndBlockRequests()
    {
        var canceled = new List<uint>();
        var state = new MonitorPanelState(canceled.Add);
        state.SetAccess(true);
        state.OpenPanel();
        var list = state.BeginList(100);
        Assert.NotEqual(0u, list);
        var switchRequest = state.BeginSwitch(101);
        Assert.NotEqual(0u, switchRequest);
        state.ClosePanel();
        Assert.False(state.Open);
        Assert.False(state.ListPending);
        Assert.False(state.SwitchPending);
        Assert.Equal(new[] { list, switchRequest }, canceled);
        Assert.False(state.CompleteList(list)); // late reply after close ignored
        Assert.False(state.CompleteSwitch(switchRequest));
        Assert.Equal(0u, state.BeginSwitch(200)); // closed panels do not send
        Assert.Equal(0u, state.BeginList(201));

        state.OpenPanel();
        var reopenedList = state.BeginList(300);
        Assert.NotEqual(0u, reopenedList);
        var reopenedSwitch = state.BeginSwitch(301);
        Assert.NotEqual(0u, reopenedSwitch);

        // Watch mode / permission loss revokes access and cancels everything.
        state.SetAccess(false);
        Assert.False(state.Allowed);
        Assert.False(state.Open);
        Assert.False(state.ListPending);
        Assert.False(state.SwitchPending);
        Assert.Equal(new[] { list, switchRequest, reopenedList, reopenedSwitch }, canceled);
        Assert.False(state.CompleteList(reopenedList));
        Assert.False(state.CompleteSwitch(reopenedSwitch));
        Assert.Equal(0u, state.BeginList(400));
        Assert.Equal(0u, state.BeginSwitch(401));

        state.SetAccess(true);
        Assert.Equal(0u, state.BeginList(500)); // still closed until reopened
        Assert.True(state.OpenPanel());
        Assert.NotEqual(0u, state.BeginList(501));
    }

    [Fact]
    public void SwitchFailureKeepsSwitchAvailableForRetry()
    {
        var canceled = new List<uint>();
        var state = new MonitorPanelState(canceled.Add);
        state.SetAccess(true);
        state.OpenPanel();
        var id = state.BeginSwitch(10);
        Assert.NotEqual(0u, id);
        state.FailSwitch(id);
        Assert.Empty(canceled); // the request never left; no extra cancel needed
        Assert.False(state.SwitchPending);
        var retry = state.BeginSwitch(11);
        Assert.NotEqual(0u, retry);
        Assert.NotEqual(id, retry);
    }

    [Fact]
    public void MonitorOptionLabelReflectsPrimaryCurrentAndResolution()
    {
        var option = new MonitorOption(2, "Right display", 2560, 1440, primary: true, current: false);
        Assert.Contains("Right display", option.Label);
        Assert.Contains("2560×1440", option.Label);
        Assert.Contains(Strings.MonitorPrimary, option.Label);
        Assert.DoesNotContain(Strings.MonitorCurrent, option.Label);
        Assert.True(option.Selectable);

        option.Current = true;
        Assert.Contains(Strings.MonitorCurrent, option.Label);
        option.Selectable = false;
        Assert.False(option.Selectable);
    }
}
