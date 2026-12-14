using RemoteFlash.Native;

namespace RemoteFlash.App.ViewModels;

internal static class SessionMessages
{
    // Short progress label shown while the session has not activated yet.
    internal static string DescribeStage(int stage) => (ConnectStage)stage switch
    {
        ConnectStage.Resolving => Strings.ResolvingAddress,
        ConnectStage.Rendezvous => Strings.QueryingRelay,
        ConnectStage.NoForwarder => Strings.EnterpriseWaitingForNode,
        ConnectStage.Probing => Strings.ConnectingToHost,
        ConnectStage.Handshaking => Strings.AuthenticatingHandshake,
        ConnectStage.Activating => Strings.ActivatingSession,
        ConnectStage.Active => Strings.Connected,
        _ => "",
    };

    // Name the leg that stalled: an unreachable relay must not be reported as
    // "the host did not answer".
    internal static string DescribeTimeout(int stage, bool enterprise = false) => (ConnectStage)stage switch
    {
        ConnectStage.Resolving => Strings.ResolveTimeout,
        ConnectStage.Rendezvous when enterprise => Strings.EnterpriseRendezvousUnavailable,
        ConnectStage.NoForwarder => Strings.EnterpriseNoNode,
        ConnectStage.Rendezvous => Strings.RelayTimeout,
        ConnectStage.Probing => Strings.HostProbeTimeout,
        ConnectStage.Handshaking => Strings.HandshakeTimeout,
        ConnectStage.Activating => Strings.ActivationTimeout,
        ConnectStage.HostUnavailable => Strings.HostUnavailable,
        _ => Strings.HostTimeout,
    };

    internal static string DescribeFailure(int reason) => (SessionFail)reason switch
    {
        SessionFail.HostKeyChanged => Strings.HostKeyChanged,
        SessionFail.VersionMismatch => Strings.ProtocolVersionMismatch,
        SessionFail.BadSignature => Strings.InvalidHostSignature,
        SessionFail.Socket => Strings.CouldNotOpenTheNetworkSocket,
        SessionFail.Auth => Strings.HandshakeTimeout,
        SessionFail.RelayAuth => Strings.AuthenticationFailed,
        SessionFail.HostKeyRejected => Strings.HostFingerprintRejected,
        SessionFail.ForwardAccessKeyRejected => Strings.ForwardAccessKeyRejected,
        SessionFail.DisconnectedByHost => Strings.DisconnectedByHost,
        _ => Strings.HostTimeout,
    };
}
