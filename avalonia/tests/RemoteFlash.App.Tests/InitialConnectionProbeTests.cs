using RemoteFlash.App.ViewModels;
using RemoteFlash.Native;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class InitialConnectionProbeTests
{
    [Fact]
    public void ForwardAccessKeyRejectionDoesNotReportAHostPasswordFailure()
    {
        Assert.Equal(Strings.ForwardAccessKeyRejected, SessionMessages.DescribeFailure(7));
        Assert.NotEqual(SessionFail.Auth, SessionFail.RelayAuth);
        Assert.Equal(Strings.AuthenticationFailed, SessionMessages.DescribeFailure((int)SessionFail.RelayAuth));
    }

    [Fact]
    public void UnansweredEncryptedHandshakeReportsATimeoutNotAPasswordRejection()
    {
        Assert.Equal(Strings.HandshakeTimeout, SessionMessages.DescribeFailure((int)SessionFail.Auth));
    }

    [Theory]
    [InlineData(ConnectStage.Rendezvous)]
    [InlineData(ConnectStage.Probing)]
    public void NoResponseStopsInitialAttemptAfterEightSeconds(ConnectStage stage)
    {
        var probe = new InitialConnectionProbe();
        var start = DateTime.UnixEpoch.AddSeconds(10);
        Assert.Null(probe.Poll(ConnectStage.Resolving, DateTime.UnixEpoch));
        Assert.Null(probe.Poll(stage, start));
        Assert.Null(probe.Poll(stage, start.AddSeconds(7)));
        Assert.Equal(stage, probe.Poll(stage, start.AddSeconds(8)));
    }

    [Fact]
    public void SuccessfulRelayLookupAllowsTimeForTheSeparateForwarderDial()
    {
        var probe = new InitialConnectionProbe();
        var start = DateTime.UnixEpoch;
        Assert.Null(probe.Poll(ConnectStage.Rendezvous, start));
        Assert.Null(probe.Poll(ConnectStage.Probing, start.AddSeconds(4.5)));
        Assert.Null(probe.Poll(ConnectStage.Probing, start.AddSeconds(8.5)));
        Assert.Equal(ConnectStage.Probing, probe.Poll(ConnectStage.Probing, start.AddSeconds(12.5)));
    }

    [Fact]
    public void EnterpriseNoForwarderReplyAllowsOtherTransportsToAnswerBeforeReportingNoNode()
    {
        var probe = new InitialConnectionProbe();
        var start = DateTime.UnixEpoch;
        Assert.Null(probe.Poll(ConnectStage.Rendezvous, start));
        Assert.Null(probe.Poll(ConnectStage.NoForwarder, start.AddSeconds(1)));
        Assert.Equal(ConnectStage.NoForwarder, probe.Poll(ConnectStage.NoForwarder, start.AddSeconds(8)));
        Assert.Equal(Strings.EnterpriseNoNode, SessionMessages.DescribeTimeout((int)ConnectStage.NoForwarder, true));
        Assert.Equal(Strings.EnterpriseRendezvousUnavailable, SessionMessages.DescribeTimeout((int)ConnectStage.Rendezvous, true));
        Assert.Equal(Strings.RelayTimeout, SessionMessages.DescribeTimeout((int)ConnectStage.Rendezvous));
    }

    [Fact]
    public void RacingRelayCandidatesDoNotExtendTheHostProbeWindowAgain()
    {
        var probe = new InitialConnectionProbe();
        var start = DateTime.UnixEpoch;
        Assert.Null(probe.Poll(ConnectStage.Rendezvous, start));
        Assert.Null(probe.Poll(ConnectStage.Probing, start.AddSeconds(4)));
        Assert.Null(probe.Poll(ConnectStage.Rendezvous, start.AddSeconds(5)));
        Assert.Null(probe.Poll(ConnectStage.Probing, start.AddSeconds(6)));
        Assert.Equal(ConnectStage.Probing, probe.Poll(ConnectStage.Probing, start.AddSeconds(12)));
    }

    [Fact]
    public void MissingHostRegistrationFailsImmediately()
    {
        var probe = new InitialConnectionProbe();
        Assert.Equal(ConnectStage.HostUnavailable, probe.Poll(ConnectStage.HostUnavailable, DateTime.UnixEpoch));
        Assert.Equal(Strings.HostUnavailable, SessionMessages.DescribeTimeout((int)ConnectStage.HostUnavailable));
    }

    [Theory]
    [InlineData(ConnectStage.Handshaking)]
    [InlineData(ConnectStage.Activating)]
    public void HostResponseLeavesAuthenticationAndActivationOnTheExistingDeadline(ConnectStage stage)
    {
        var probe = new InitialConnectionProbe();
        var start = DateTime.UnixEpoch;
        Assert.Null(probe.Poll(ConnectStage.Probing, start));
        Assert.Null(probe.Poll(stage, start.AddSeconds(7)));
        Assert.Null(probe.Poll(ConnectStage.Probing, start.AddSeconds(9)));
    }

    [Fact]
    public void WaitingForFingerprintConfirmationDoesNotUseTheProbeDeadline()
    {
        var probe = new InitialConnectionProbe();
        var start = DateTime.UnixEpoch;
        Assert.Null(probe.Poll(ConnectStage.Probing, start));
        probe.NoteHostAnswer();
        Assert.Null(probe.Poll(ConnectStage.Probing, start.AddSeconds(30)));
    }

    [Fact]
    public void ReconnectBackoffIsOneTwoFourEightSeconds()
    {
        Assert.Equal(TimeSpan.FromSeconds(1), SessionViewModel.ReconnectDelay(0));
        Assert.Equal(TimeSpan.FromSeconds(2), SessionViewModel.ReconnectDelay(1));
        Assert.Equal(TimeSpan.FromSeconds(4), SessionViewModel.ReconnectDelay(2));
        Assert.Equal(TimeSpan.FromSeconds(8), SessionViewModel.ReconnectDelay(3));
        Assert.Equal(TimeSpan.FromSeconds(8), SessionViewModel.ReconnectDelay(9));
        Assert.Equal(TimeSpan.FromSeconds(15), SessionViewModel.NativeRecoveryWindowDuration);
    }

    [Fact]
    public void EveryConnectStageHasAProgressLabelAndTimeout()
    {
        foreach (var stage in new[]
                 {
                     ConnectStage.Resolving, ConnectStage.Rendezvous, ConnectStage.NoForwarder, ConnectStage.Probing,
                     ConnectStage.Handshaking, ConnectStage.Activating, ConnectStage.Active,
                 })
        {
            Assert.False(string.IsNullOrWhiteSpace(SessionMessages.DescribeStage((int)stage)), stage.ToString());
        }
        Assert.False(string.IsNullOrWhiteSpace(Strings.PasswordMayHaveChanged));
        Assert.NotEqual(Strings.HandshakeTimeout, Strings.PasswordMayHaveChanged);
        Assert.False(string.IsNullOrWhiteSpace(SessionMessages.DescribeTimeout((int)ConnectStage.Activating)));
    }

    [Theory]
    [InlineData((int)SessionFail.None, true)]
    [InlineData((int)SessionFail.Socket, true)]
    [InlineData((int)SessionFail.Auth, false)]
    [InlineData((int)SessionFail.HostKeyChanged, false)]
    [InlineData((int)SessionFail.HostKeyRejected, false)]
    [InlineData((int)SessionFail.VersionMismatch, false)]
    [InlineData((int)SessionFail.BadSignature, false)]
    [InlineData((int)SessionFail.RelayAuth, false)]
    [InlineData((int)SessionFail.ForwardAccessKeyRejected, false)]
    [InlineData((int)SessionFail.DisconnectedByHost, false)]
    public void PasswordFingerprintAndVersionFailuresDoNotAutoRetry(int reason, bool retryable)
    {
        Assert.Equal(retryable, SessionViewModel.IsRetryableFailure(reason));
    }
}
