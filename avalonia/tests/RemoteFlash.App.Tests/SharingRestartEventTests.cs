using RemoteFlash.App;
using RemoteFlash.App.Services;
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
    public void AStoppedEventClearsTheRestartNoticeAndRunningState()
    {
        using var sharing = new SharingViewModel(null!);
        var epoch = sharing.Hosting.ShareEpoch;
        Assert.True(sharing.TryApplyHostEvent("service", "exited 1 retrying", epoch));
        Assert.True(sharing.TryApplyHostEvent("password", "temp-password", epoch));
        Assert.True(sharing.ShareRunning);
        Assert.Equal(Strings.BackgroundHostRestarting, sharing.HostStatus);

        Assert.True(sharing.TryApplyHostEvent("service", "stopped", epoch));
        Assert.False(sharing.ShareRunning);
        Assert.Equal("", sharing.SharePassword);
        Assert.Equal(Strings.BackgroundHostIsNotRunning, sharing.HostStatus);
    }

    [Fact]
    public async Task ExplicitStopClearsTheRestartNotice()
    {
        using var sharing = new SharingViewModel(null!);
        var epoch = sharing.Hosting.ShareEpoch;
        Assert.True(sharing.TryApplyHostEvent("service", "exited 1 retrying", epoch));
        Assert.True(sharing.ShareRunning);

        await sharing.StopShareCommand.ExecuteAsync(null);

        Assert.False(sharing.ShareRunning);
        Assert.Equal("", sharing.SharePassword);
        Assert.Equal("", sharing.ShareError);
        Assert.Equal(Strings.BackgroundHostIsNotRunning, sharing.HostStatus);
        var stoppedEpoch = sharing.Hosting.ShareEpoch;
        Assert.NotEqual(epoch, stoppedEpoch);
        // A late retry line from the stopped attempt cannot re-arm the notice.
        Assert.False(sharing.TryApplyHostEvent("service", "exited 1 retrying", epoch));
        Assert.False(sharing.ShareRunning);
    }

    [Theory]
    [InlineData("invalid-start", false)]
    [InlineData("invalid-password", false)]
    [InlineData("elevation-required", true)]
    [InlineData("account-identity-missing", false)]
    public void ServiceCommandErrorsDoNotCancelAScheduledRestart(string error, bool elevationRequired)
    {
        using var sharing = new SharingViewModel(null!);
        var epoch = sharing.Hosting.ShareEpoch;
        Assert.True(sharing.TryApplyHostEvent("service", "exited 1 retrying", epoch));
        Assert.Equal(Strings.BackgroundHostRestarting, sharing.HostStatus);

        Assert.True(sharing.TryApplyHostEvent("service", "error " + error, epoch));

        var expectedError = error switch
        {
            "invalid-start" => Strings.InvalidSharingArguments,
            "invalid-password" => Strings.PermanentPasswordLength,
            "elevation-required" => Strings.ServiceElevationRequired,
            _ => error,
        };
        var expectedStatus = elevationRequired
            ? Strings.WaitingForAdministratorApproval
            : Strings.BackgroundHostRestarting;
        // The scheduled retry is still owned by the service, so the stop
        // control must stay available and only the error text updates.
        Assert.True(sharing.ShareRunning);
        Assert.Equal(expectedError, sharing.ShareError);
        Assert.Equal(expectedStatus, sharing.HostStatus);
    }

    [Fact]
    public void APortableRetryEventShowsTheNoticeAndKeepsStopAvailable()
    {
        var value = HostManager.PortableExitEvent(wanted: true, disposed: false, exitCode: -1073741819);
        Assert.Equal("exited -1073741819 retrying", value);

        using var sharing = new SharingViewModel(null!);
        var epoch = sharing.Hosting.ShareEpoch;
        Assert.True(sharing.TryApplyHostEvent("service", value!, epoch));
        Assert.True(sharing.ShareRunning);
        Assert.True(sharing.StopShareCommand.CanExecute(null));
        Assert.Equal(Strings.BackgroundHostRestarting, sharing.HostStatus);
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
