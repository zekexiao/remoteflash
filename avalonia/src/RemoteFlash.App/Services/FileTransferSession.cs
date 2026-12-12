using RemoteFlash.Native;

namespace RemoteFlash.App.Services;

// The file transfer surface of one live session. The native controller owns
// the directory listing, the transfer queue and the file operations; this
// interface is the narrow seam the view model uses, so the page can be tested
// without the native library.
public interface IFileTransferSession
{
    uint RequestDirectoryListing(string path);
    RemoteDirectoryListing? TryTakeDirectoryListing();
    IReadOnlyList<TransferSnapshot> GetTransfers();
    uint StartUpload(string localPath, string remoteDir);
    uint StartDownload(string remotePath, string localPath);
    bool PauseTransfer(uint id);
    bool ResumeTransfer(uint id);
    bool CancelTransfer(uint id);
    void ClearFinishedTransfers();
    uint RequestDelete(string path);
    uint RequestRename(string path, string newName);
    uint RequestMkdir(string path);
    bool TryTakeFileOpResult(out uint requestId, out int status);
}

// The native bridge of one session. Every call returns at once: the host
// answers with the listing, the queue snapshot and the operation results on a
// later poll, so the UI thread is never blocked.
public sealed class NativeFileTransferSession(SessionController session) : IFileTransferSession
{
    public uint RequestDirectoryListing(string path) => session.RequestDirectoryListing(path);

    public RemoteDirectoryListing? TryTakeDirectoryListing() => session.TryTakeDirectoryListing();

    public IReadOnlyList<TransferSnapshot> GetTransfers() => session.GetTransfers();

    public uint StartUpload(string localPath, string remoteDir) => session.StartUpload(localPath, remoteDir);

    public uint StartDownload(string remotePath, string localPath) => session.StartDownload(remotePath, localPath);

    public bool PauseTransfer(uint id) => session.PauseTransfer(id);

    public bool ResumeTransfer(uint id) => session.ResumeTransfer(id);

    public bool CancelTransfer(uint id) => session.CancelTransfer(id);

    public void ClearFinishedTransfers() => session.ClearFinishedTransfers();

    public uint RequestDelete(string path) => session.RequestDelete(path);

    public uint RequestRename(string path, string newName) => session.RequestRename(path, newName);

    public uint RequestMkdir(string path) => session.RequestMkdir(path);

    public bool TryTakeFileOpResult(out uint requestId, out int status) =>
        session.TryTakeFileOpResult(out requestId, out status);
}
