using RemoteFlash.App;
using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;
using RemoteFlash.Native;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class FileTransferViewModelTests
{
    [Fact]
    public void ListingSortsDirectoriesFirstAndKeepsThePath()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        session.PendingListing = new RemoteDirectoryListing(1, 0, "C:\\Users", [
            new RemoteFileEntry("notes.txt", 1, 12, 0),
            new RemoteFileEntry("Documents", 2, 0, 0),
        ]);

        vm.Poll();

        Assert.Equal("C:\\Users", vm.CurrentPath);
        Assert.Equal(2, vm.Entries.Count);
        Assert.Equal("Documents", vm.Entries[0].Name);
        Assert.Equal("notes.txt", vm.Entries[1].Name);
        Assert.True(vm.Entries[0].IsDirectory);
        Assert.Equal("C:\\Users\\Documents", vm.Entries[0].FullPath);
        Assert.True(vm.CanGoUp);
    }

    [Fact]
    public void TheHostRootIsShownAsTheRootView()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        session.PendingListing = new RemoteDirectoryListing(1, 0, "", [
            new RemoteFileEntry("C:", 2, 0, 0),
            new RemoteFileEntry("D:", 2, 0, 0),
        ]);

        vm.Poll();

        Assert.True(vm.IsRootView);
        Assert.Equal(Strings.FileTransferRootView, vm.PathText);
        Assert.False(vm.CanGoUp);
        // The root view is the drive list, not a directory to upload into.
        Assert.False(vm.CanUpload);
        Assert.Equal("C:\\", vm.Entries[0].FullPath);
    }

    [Fact]
    public void OpeningAFolderAsksTheHostForItsListing()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        var folder = new FileTransferEntry(new RemoteFileEntry("Documents", 2, 0, 0), "C:\\Users\\Documents");

        vm.OpenEntryCommand.Execute(folder);

        Assert.Equal(["C:\\Users\\Documents"], session.Listings);
    }

    [Fact]
    public void DeleteAsksFirstAndOnlyThenReachesTheHost()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        vm.SelectedEntry = new FileTransferEntry(new RemoteFileEntry("notes.txt", 1, 12, 0), "C:\\Users\\notes.txt");

        vm.DeleteCommand.Execute(null);

        Assert.True(vm.PromptVisible);
        Assert.True(vm.PromptIsDanger);
        Assert.Empty(session.Deletes);

        vm.ConfirmPromptCommand.Execute(null);

        Assert.False(vm.PromptVisible);
        Assert.Equal(["C:\\Users\\notes.txt"], session.Deletes);
    }

    [Fact]
    public void DeleteActsOnTheEntryThePromptWasOpenedFor()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        session.PendingListing = new RemoteDirectoryListing(1, 0, "C:\\Users",
        [
            new RemoteFileEntry("first.txt", 1, 12, 0),
            new RemoteFileEntry("second.txt", 1, 12, 0),
        ]);
        vm.Poll();
        vm.SelectedEntry = vm.Entries[0];

        vm.DeleteCommand.Execute(null);
        vm.SelectedEntry = vm.Entries[1];
        vm.ConfirmPromptCommand.Execute(null);

        Assert.Equal(["C:\\Users\\first.txt"], session.Deletes);
    }

    [Fact]
    public void RenameSendsTheNewNameOfTheSelectedEntry()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        vm.SelectedEntry = new FileTransferEntry(new RemoteFileEntry("notes.txt", 1, 12, 0), "C:\\Users\\notes.txt");

        vm.RenameCommand.Execute(null);
        Assert.True(vm.PromptVisible);
        vm.PromptInput = "todo.txt";
        vm.ConfirmPromptCommand.Execute(null);

        Assert.Equal([("C:\\Users\\notes.txt", "todo.txt")], session.Renames);
    }

    [Fact]
    public void RenameActsOnTheEntryThePromptWasOpenedFor()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        session.PendingListing = new RemoteDirectoryListing(1, 0, "C:\\Users",
        [
            new RemoteFileEntry("first.txt", 1, 12, 0),
            new RemoteFileEntry("second.txt", 1, 12, 0),
        ]);
        vm.Poll();
        vm.SelectedEntry = vm.Entries[0];

        vm.RenameCommand.Execute(null);
        vm.PromptInput = "renamed.txt";
        vm.SelectedEntry = vm.Entries[1];
        vm.ConfirmPromptCommand.Execute(null);

        Assert.Equal([("C:\\Users\\first.txt", "renamed.txt")], session.Renames);
    }

    [Fact]
    public void NewFolderLandsInTheDirectoryThePageShows()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        session.PendingListing = new RemoteDirectoryListing(1, 0, "C:\\Users", []);
        vm.Poll();

        vm.NewFolderCommand.Execute(null);
        vm.PromptInput = "Archive";
        vm.ConfirmPromptCommand.Execute(null);

        Assert.Equal(["C:\\Users\\Archive"], session.Mkdirs);
    }

    [Fact]
    public void UploadsGoIntoTheDirectoryThePageShows()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        session.PendingListing = new RemoteDirectoryListing(1, 0, "C:\\Users", []);
        vm.Poll();

        vm.UploadFile("C:\\local\\report.pdf");

        Assert.Equal([("C:\\local\\report.pdf", "C:\\Users")], session.Uploads);
    }

    [Fact]
    public void TheQueueShowsTheProgressAndTheStateOfEveryTransfer()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        session.Transfers = [
            new TransferSnapshot(7, true, TransferState.Active, 0, "movie.mp4", @"C:\local\movie.mp4",
                "C:\\Users\\movie.mp4", 100, 25),
        ];

        vm.Poll();

        var row = Assert.Single(vm.Transfers);
        Assert.Equal(7u, row.Id);
        Assert.Equal(Strings.FileTransferDownload, row.DirectionText);
        Assert.Equal(Strings.FileTransferActive, row.StateText);
        Assert.Equal(0.25, row.Progress, 3);
        Assert.True(row.CanPause);
        Assert.False(row.CanResume);
    }

    [Fact]
    public void ActiveTransferShowsItsOwnRateAndClearsWhenNotActive()
    {
        var session = new FakeFileTransferSession();
        long now = 0;
        var vm = new FileTransferViewModel(session, () => true, () => now);
        static TransferSnapshot Snapshot(TransferState state, ulong done) =>
            new(9, true, state, 0, "movie.mp4", @"C:\local\movie.mp4", "C:\\Users\\movie.mp4", 10000, done);
        session.Transfers = [Snapshot(TransferState.Active, 0)];

        vm.Poll();
        var row = Assert.Single(vm.Transfers);
        Assert.Equal("", row.RateText);

        now = 1000;
        session.Transfers = [Snapshot(TransferState.Active, 1024)];
        vm.Poll();
        Assert.Equal("1 KB/s", row.RateText);

        now = 2000;
        session.Transfers = [Snapshot(TransferState.Active, 3072)];
        vm.Poll();
        Assert.Contains("/s", row.RateText);

        now = 3000;
        session.Transfers = [Snapshot(TransferState.Paused, 3072)];
        vm.Poll();
        Assert.Equal("", row.RateText);
    }

    [Fact]
    public void AFinishedTransferStaysUntilItIsCleared()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        session.Transfers = [new TransferSnapshot(1, false, TransferState.Done, 0, "a.txt", "a.txt", "C:\\a.txt", 4, 4)];
        vm.Poll();
        Assert.Single(vm.Transfers);

        vm.ClearFinishedCommand.Execute(null);
        Assert.Equal(1, session.ClearFinishedCalls);

        // The host drops the finished transfer; the queue follows.
        session.Transfers = [];
        vm.Poll();
        Assert.Empty(vm.Transfers);
    }

    [Fact]
    public void ARefusedOperationShowsWhatTheHostAnswered()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        session.PendingResults.Add((3, 1));

        vm.Poll();

        Assert.Equal(Strings.FileTransferAccessDenied, vm.ErrorText);
    }

    [Fact]
    public void ASuccessfulOperationRefreshesTheDirectory()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        session.PendingResults.Add((3, 0));

        vm.Poll();

        Assert.Equal("", vm.ErrorText);
        Assert.Equal(Strings.FileTransferOperationDone, vm.StatusText);
        Assert.Equal([""], session.Listings);
    }

    [Theory]
    [InlineData("C:\\Users\\bob", "C:\\Users")]
    [InlineData("C:\\Users", "C:\\")]
    [InlineData("C:\\", "")]
    [InlineData("/usr/local", "/usr")]
    [InlineData("/usr", "/")]
    [InlineData("/", "")]
    public void TheParentOfAPathWalksUpTheTree(string path, string expected) =>
        Assert.Equal(expected, FileTransferPaths.Parent(path));

    [Fact]
    public void TheRootViewHasNoParent() => Assert.Null(FileTransferPaths.Parent(""));

    [Fact]
    public void AHugeDirectoryShowsItsFirstEntriesAndSaysSo()
    {
        var session = new FakeFileTransferSession();
        var vm = new FileTransferViewModel(session);
        var entries = Enumerable.Range(0, 2500)
            .Select(index => new RemoteFileEntry($"file{index}.txt", 1, 1, 0))
            .ToArray();
        session.PendingListing = new RemoteDirectoryListing(1, 0, "C:\\Many", entries);

        vm.Poll();

        Assert.Equal(2000, vm.Entries.Count);
        Assert.Equal(Strings.Format(Strings.FileTransferListingTruncated, 2000), vm.StatusText);
    }

    [Fact]
    public void ThePageStopsPollingWhenTheSessionEnds()
    {
        var session = new FakeFileTransferSession();
        var alive = false;
        var vm = new FileTransferViewModel(session, () => alive);
        session.PendingListing = new RemoteDirectoryListing(1, 0, "C:\\Users", [
            new RemoteFileEntry("notes.txt", 1, 12, 0),
        ]);

        vm.Poll();

        Assert.Empty(vm.Entries);
    }

    private sealed class FakeFileTransferSession : IFileTransferSession
    {
        private uint _nextId = 1;

        public List<string> Listings { get; } = [];
        public RemoteDirectoryListing? PendingListing { get; set; }
        public List<(uint Id, int Status)> PendingResults { get; } = [];
        public List<TransferSnapshot> Transfers { get; set; } = [];
        public List<(string LocalPath, string RemoteDir)> Uploads { get; } = [];
        public List<(string RemotePath, string LocalPath)> Downloads { get; } = [];
        public List<string> Deletes { get; } = [];
        public List<(string Path, string NewName)> Renames { get; } = [];
        public List<string> Mkdirs { get; } = [];
        public List<uint> Paused { get; } = [];
        public List<uint> Resumed { get; } = [];
        public List<uint> Cancelled { get; } = [];
        public int ClearFinishedCalls { get; private set; }

        public uint RequestDirectoryListing(string path)
        {
            Listings.Add(path);
            return _nextId++;
        }

        public RemoteDirectoryListing? TryTakeDirectoryListing()
        {
            var listing = PendingListing;
            PendingListing = null;
            return listing;
        }

        public IReadOnlyList<TransferSnapshot> GetTransfers() => Transfers;

        public uint StartUpload(string localPath, string remoteDir)
        {
            Uploads.Add((localPath, remoteDir));
            return _nextId++;
        }

        public uint StartDownload(string remotePath, string localPath)
        {
            Downloads.Add((remotePath, localPath));
            return _nextId++;
        }

        public bool PauseTransfer(uint id)
        {
            Paused.Add(id);
            return true;
        }

        public bool ResumeTransfer(uint id)
        {
            Resumed.Add(id);
            return true;
        }

        public bool CancelTransfer(uint id)
        {
            Cancelled.Add(id);
            return true;
        }

        public void ClearFinishedTransfers() => ClearFinishedCalls++;

        public uint RequestDelete(string path)
        {
            Deletes.Add(path);
            return _nextId++;
        }

        public uint RequestRename(string path, string newName)
        {
            Renames.Add((path, newName));
            return _nextId++;
        }

        public uint RequestMkdir(string path)
        {
            Mkdirs.Add(path);
            return _nextId++;
        }

        public bool TryTakeFileOpResult(out uint requestId, out int status)
        {
            requestId = 0;
            status = 0;
            if (PendingResults.Count == 0)
                return false;
            (requestId, status) = PendingResults[0];
            PendingResults.RemoveAt(0);
            return true;
        }
    }
}
