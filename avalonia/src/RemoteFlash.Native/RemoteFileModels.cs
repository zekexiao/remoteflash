namespace RemoteFlash.Native;

// One entry of a remote directory listing. Type mirrors DirEntryType:
// 1 file, 2 directory, 3 symlink, 4 other.
public sealed record RemoteFileEntry(string Name, int Type, ulong Size, ulong MtimeSeconds);

// A finished directory listing. Status mirrors DirStatus:
// 0 ok, 1 denied, 2 not found, 3 not a directory, 4 failed.
public sealed record RemoteDirectoryListing(uint RequestId, int Status, string Path, IReadOnlyList<RemoteFileEntry> Entries);

// Transfer lifecycle: 0 queued, 1 active, 2 paused, 3 done, 4 failed, 5 cancelled.
public enum TransferState { Queued = 0, Active = 1, Paused = 2, Done = 3, Failed = 4, Cancelled = 5 }

// One row of the transfer table. Fail is 0 when nothing went wrong,
// otherwise the FileFail reason of the transfer.
public sealed record TransferSnapshot(uint Id, bool Download, TransferState State, int Fail, string Name, string LocalPath, string RemotePath, ulong Size, ulong Done);
