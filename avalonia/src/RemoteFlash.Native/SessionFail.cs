namespace RemoteFlash.Native;

// Mirrors remoteflash::SessionFail in session/stream_client.h.
public enum SessionFail
{
    None = 0,
    HostKeyChanged = 1,
    VersionMismatch = 2,
    BadSignature = 3,
    Socket = 4,
    Auth = 5,
    HostKeyRejected = 6,
    ForwardAccessKeyRejected = 7,
    RelayAuth = 8,
    DisconnectedByHost = 9,
}
