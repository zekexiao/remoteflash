using RemoteFlash.App;
using RemoteFlash.App.ViewModels;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class SharingRestartEventTests
{
    // The restart notice is only shown for the event that names the retry. A
    // bare "exited <code>" comes from a service that cannot confirm one, and
    // "stopped" means the host is not relaunched at all.
    [Theory]
    [InlineData("exited 1 retrying", true)]
    [InlineData("exited ? retrying", true)]
    [InlineData("exited 1", false)]
    [InlineData("exited 3221225477", false)]
    [InlineData("stopped", false)]
    [InlineData("retrying", false)]
    [InlineData("failed CreateProcessAsUser failed (5)", false)]
    public void OnlyAnExplicitRetryEventPromisesARestart(string value, bool retrying) =>
        Assert.Equal(retrying, SharingViewModel.IsRetryEvent(value));

    [Fact]
    public void ABareExitedFromAnOlderServiceIsANeutralExit()
    {
        using var sharing = new SharingViewModel(null!);
        Assert.True(sharing.TryApplyHostEvent("service", "exited 1", sharing.Hosting.ShareEpoch));
        Assert.False(sharing.ShareRunning);
        Assert.Equal(Strings.BackgroundHostIsNotRunning, sharing.HostStatus);
    }

    [Fact]
    public void LostPipeClearsTheRestartNoticeEvenWhenTheRunningFlagNeverChangesAgain()
    {
        // The service state machine lives in the view model and never starts a
        // host here; Main is only used by commands.
        using var sharing = new SharingViewModel(null!);
        var epoch = sharing.Hosting.ShareEpoch;

        Assert.True(sharing.TryApplyHostEvent("service", "exited 1 retrying", epoch));
        Assert.True(sharing.ShareRunning);
        Assert.Equal(Strings.BackgroundHostRestarting, sharing.HostStatus);

        // The broker reported the exit once, so its later SetRunning(false) is
        // deduplicated. "disconnected" is the only signal left; it must clear
        // the promise and the sharing state that belonged to the dead host,
        // while a real error stays visible.
        sharing.ShareError = "capture failed";
        Assert.True(sharing.TryApplyHostEvent("service", "disconnected", epoch));
        Assert.False(sharing.ShareRunning);
        Assert.Equal(Strings.BackgroundHostIsNotRunning, sharing.HostStatus);
        Assert.Equal("", sharing.SharePassword);
        Assert.Equal(0, sharing.ConnectedClients);
        Assert.False(sharing.ClientConnected);
        Assert.Equal("capture failed", sharing.ShareError);
    }

    [Fact]
    public void AFailedRestartReplacesTheNoticeWithTheRealError()
    {
        using var sharing = new SharingViewModel(null!);
        var epoch = sharing.Hosting.ShareEpoch;
        Assert.True(sharing.TryApplyHostEvent("service", "exited 1 retrying", epoch));
        Assert.Equal(Strings.BackgroundHostRestarting, sharing.HostStatus);

        // A retry that cannot launch reports the failure through the same
        // "service failed <error>" line the first start uses. It must end the
        // notice and keep the executable/config error visible.
        const string error = "host executable not found";
        Assert.True(sharing.TryApplyHostEvent("service", "failed " + error, epoch));
        Assert.False(sharing.ShareRunning);
        Assert.Equal(Strings.BackgroundHostFailedToStart, sharing.HostStatus);
        Assert.Equal(error, sharing.ShareError);
    }

    [Fact]
    public void AnEventQueuedForAReplacedShareCannotReArmTheNotice()
    {
        using var sharing = new SharingViewModel(null!);
        var epoch = sharing.Hosting.ShareEpoch;
        Assert.True(sharing.TryApplyHostEvent("service", "exited 1 retrying", epoch));
        Assert.Equal(Strings.BackgroundHostRestarting, sharing.HostStatus);

        // Starting or stopping a share advances the epoch while the dispatcher
        // still holds the callback captured above. The current attempt has
        // already moved on to "not running".
        sharing.Hosting.Stop();
        var current = sharing.Hosting.ShareEpoch;
        Assert.NotEqual(epoch, current);
        Assert.True(sharing.TryApplyHostEvent("service", "disconnected", current));
        Assert.False(sharing.ShareRunning);

        Assert.False(sharing.TryApplyHostEvent("service", "exited 1 retrying", epoch));
        Assert.False(sharing.ShareRunning);
        Assert.Equal(Strings.BackgroundHostIsNotRunning, sharing.HostStatus);
    }
}
