using System.Collections.ObjectModel;
using System.Diagnostics;
using Avalonia.Threading;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlash.App.Services;
using RemoteFlash.Native;

namespace RemoteFlash.App.ViewModels;

// One row of the remote directory listing: the native entry plus the text
// the file list shows.
public sealed partial class FileTransferEntry : ObservableObject
{
    public const int TypeFile = 1;
    public const int TypeDirectory = 2;
    public const int TypeSymlink = 3;

    [ObservableProperty] private bool _isSelected;

    public FileTransferEntry(RemoteFileEntry entry, string fullPath)
    {
        Entry = entry;
        FullPath = fullPath;
        TypeText = entry.Type switch
        {
            TypeDirectory => Strings.FileTransferTypeDirectory,
            TypeSymlink => Strings.FileTransferTypeSymlink,
            TypeFile => Strings.FileTransferTypeFile,
            _ => Strings.FileTransferTypeOther,
        };
        SizeText = entry.Type == TypeDirectory ? "" : FileTransferFormat.Size(entry.Size);
        ModifiedText = FileTransferFormat.Time(entry.MtimeSeconds);
    }

    public RemoteFileEntry Entry { get; }
    public string FullPath { get; }
    public string Name => Entry.Name;
    public string TypeText { get; }
    public string SizeText { get; }
    public string ModifiedText { get; }
    public bool IsDirectory => Entry.Type == TypeDirectory;
}

// One row of the transfer queue. The row is kept while its transfer lives so
// the progress bar advances in place instead of flickering.
public sealed partial class FileTransferRow : ObservableObject
{
    [ObservableProperty] private uint _id;
    [ObservableProperty] private bool _isDownload;
    [ObservableProperty] private string _name = "";
    [ObservableProperty] private string _stateText = "";
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _canPause;
    [ObservableProperty] private bool _canResume;
    [ObservableProperty] private bool _canCancel;

    public FileTransferRow(TransferSnapshot snapshot) => Apply(snapshot);

    public string DirectionText => IsDownload ? Strings.FileTransferDownload : Strings.FileTransferUpload;

    public void Apply(TransferSnapshot snapshot)
    {
        Id = snapshot.Id;
        IsDownload = snapshot.Download;
        Name = snapshot.Name;
        StateText = Describe(snapshot.State);
        var percent = snapshot.Size > 0 ? snapshot.Done * 100.0 / snapshot.Size : 0;
        Progress = Math.Clamp(percent / 100.0, 0, 1);
        ProgressText = Strings.Format(Strings.FileTransferProgress,
            FileTransferFormat.Size(snapshot.Done), FileTransferFormat.Size(snapshot.Size),
            percent.ToString("0", System.Globalization.CultureInfo.InvariantCulture));
        CanPause = snapshot.State is TransferState.Queued or TransferState.Active;
        CanResume = snapshot.State == TransferState.Paused;
        CanCancel = snapshot.State is TransferState.Queued or TransferState.Active or TransferState.Paused;
        OnPropertyChanged(nameof(DirectionText));
    }

    private static string Describe(TransferState state) => state switch
    {
        TransferState.Queued => Strings.FileTransferQueued,
        TransferState.Active => Strings.FileTransferActive,
        TransferState.Paused => Strings.FileTransferPaused,
        TransferState.Done => Strings.FileTransferDone,
        TransferState.Failed => Strings.FileTransferFailed,
        TransferState.Cancelled => Strings.FileTransferCancelled,
        _ => Strings.FileTransferQueued,
    };
}

// The file transfer page of one session: an FTP style directory browser plus
// the transfer queue of the host. The platform file pickers stay in the view,
// so the same page works inside the session window and inside its own window.
public sealed partial class FileTransferViewModel : ObservableObject, IDisposable
{
    private enum PromptKind
    {
        None,
        Delete,
        Rename,
        Mkdir,
    }

    // The file list is not virtualized; a huge directory shows its first
    // entries and says how many it left out.
    private const int MaxListedEntries = 2000;

    private readonly IFileTransferSession _session;
    private readonly Func<bool>? _sessionAlive;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<uint, FileTransferRow> _rows = new();
    private readonly HashSet<uint> _operations = new();
    // The staging paths of the downloads this page started, so a finished
    // download can be moved to a place the user can see afterwards.
    private readonly Dictionary<uint, string> _downloadPaths = new();
    private uint _lastListingRequest;
    private bool _disposed;

    public FileTransferViewModel(SessionViewModel owner)
        : this(new NativeFileTransferSession(owner.Session), () => owner.InSession)
    {
    }

    internal FileTransferViewModel(IFileTransferSession session, Func<bool>? sessionAlive = null)
    {
        _session = session;
        _sessionAlive = sessionAlive;
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Poll();
    }

    public ObservableCollection<FileTransferEntry> Entries { get; } = [];
    public ObservableCollection<FileTransferRow> Transfers { get; } = [];

    [ObservableProperty, NotifyPropertyChangedFor(nameof(PathText), nameof(IsRootView), nameof(CanGoUp),
        nameof(CanUpload))]
    private string _currentPath = "";

    [ObservableProperty, NotifyPropertyChangedFor(nameof(CanDelete), nameof(CanRename), nameof(CanDownload))]
    private FileTransferEntry? _selectedEntry;

    [ObservableProperty] private string _statusText = "";
    [ObservableProperty] private string _errorText = "";
    [ObservableProperty] private bool _promptVisible;
    [ObservableProperty] private string _promptTitle = "";
    [ObservableProperty] private string _promptMessage = "";
    [ObservableProperty] private string _promptInput = "";
    [ObservableProperty] private bool _promptHasInput;
    [ObservableProperty] private bool _promptIsDanger;

    private PromptKind _promptKind;
    private FileTransferEntry? _promptEntry;

    partial void OnSelectedEntryChanged(FileTransferEntry? oldValue, FileTransferEntry? newValue)
    {
        if (oldValue is not null)
            oldValue.IsSelected = false;
        if (newValue is not null)
            newValue.IsSelected = true;
    }

    // Shows what went wrong; the page has no other place for it.
    public void ReportError(string message) => ErrorText = message;

    public bool IsRootView => FileTransferPaths.IsRootView(CurrentPath);
    public bool CanGoUp => FileTransferPaths.Parent(CurrentPath) is not null;
    public bool CanUpload => !IsRootView;
    public bool CanDelete => SelectedEntry is not null;
    public bool CanRename => SelectedEntry is not null;
    public bool CanDownload => SelectedEntry is { IsDirectory: false };
    public bool HasEntries => Entries.Count > 0;
    public string PathText => IsRootView ? Strings.FileTransferRootView : CurrentPath;

    // The platform file pickers belong to the view: the view model asks for
    // them and gets the chosen paths back.
    public event Action? UploadRequested;
    public event Action<FileTransferEntry>? DownloadRequested;

    public void Start()
    {
        // The page can be opened again after it was closed; a second start
        // must not ask the host for the same listing twice.
        if (_disposed || _timer.IsEnabled)
            return;
        _timer.Start();
        RequestListing(CurrentPath);
    }

    public void StopPolling() => _timer.Stop();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _timer.Stop();
        UploadRequested = null;
        DownloadRequested = null;
    }

    internal void Poll()
    {
        if (_disposed)
            return;
        // The session owns the native handle: when it ends, the page stops
        // asking for listings it will never get.
        if (_sessionAlive?.Invoke() == false)
        {
            StopPolling();
            return;
        }
        if (_session.TryTakeDirectoryListing() is { } listing)
            ApplyListing(listing);
        while (_session.TryTakeFileOpResult(out var requestId, out var status))
            ApplyOperationResult(requestId, status);
        RefreshTransfers();
    }

    [RelayCommand]
    private void Refresh() => RequestListing(CurrentPath);

    [RelayCommand]
    private void GoUp()
    {
        if (FileTransferPaths.Parent(CurrentPath) is { } parent)
            RequestListing(parent);
    }

    [RelayCommand]
    private void GoToRoot() => RequestListing("");

    // A double click enters a folder and downloads a file.
    [RelayCommand]
    private void OpenEntry(FileTransferEntry? entry)
    {
        if (entry is null)
            return;
        if (entry.IsDirectory)
        {
            RequestListing(entry.FullPath);
            return;
        }
        DownloadSelected(entry);
    }

    [RelayCommand]
    private void Upload() => UploadRequested?.Invoke();

    [RelayCommand]
    private void DownloadSelected() => DownloadSelected(SelectedEntry);

    private void DownloadSelected(FileTransferEntry? entry)
    {
        if (entry is null || entry.IsDirectory)
        {
            ErrorText = Strings.FileTransferSelectAFileFirst;
            return;
        }
        DownloadRequested?.Invoke(entry);
    }

    // Queues one local file into the directory the page is showing.
    public void UploadFile(string localPath)
    {
        if (localPath.Length == 0)
            return;
        if (IsRootView)
        {
            ErrorText = Strings.FileTransferChooseFolderFirst;
            return;
        }
        if (_session.StartUpload(localPath, CurrentPath) == 0)
        {
            ErrorText = Strings.FileTransferOperationFailed;
            return;
        }
        ErrorText = "";
    }

    // Starts one download into the path the user picked.
    public void DownloadFile(FileTransferEntry entry, string localPath)
    {
        if (localPath.Length == 0)
            return;
        var transfer = _session.StartDownload(entry.FullPath, localPath);
        if (transfer == 0)
        {
            ErrorText = Strings.FileTransferOperationFailed;
            return;
        }
        // The path is kept so the finished file can be moved out of the
        // staging area of the platform afterwards.
        _downloadPaths[transfer] = localPath;
        ErrorText = "";
    }

    [RelayCommand]
    private void NewFolder()
    {
        _promptKind = PromptKind.Mkdir;
        _promptEntry = null;
        PromptTitle = Strings.FileTransferNewFolder;
        PromptMessage = Strings.FileTransferFolderName;
        PromptInput = "";
        PromptHasInput = true;
        PromptIsDanger = false;
        PromptVisible = true;
    }

    [RelayCommand]
    private void Rename()
    {
        if (SelectedEntry is not { } entry)
        {
            ErrorText = Strings.FileTransferSelectAFileFirst;
            return;
        }
        _promptKind = PromptKind.Rename;
        _promptEntry = entry;
        PromptTitle = Strings.FileTransferRename;
        PromptMessage = Strings.Format(Strings.FileTransferRenamePrompt, entry.Name);
        PromptInput = entry.Name;
        PromptHasInput = true;
        PromptIsDanger = false;
        PromptVisible = true;
    }

    [RelayCommand]
    private void Delete()
    {
        if (SelectedEntry is not { } entry)
        {
            ErrorText = Strings.FileTransferSelectAFileFirst;
            return;
        }
        _promptKind = PromptKind.Delete;
        _promptEntry = entry;
        PromptTitle = Strings.FileTransferDelete;
        PromptMessage = Strings.Format(Strings.FileTransferConfirmDelete, entry.Name);
        PromptInput = "";
        PromptHasInput = false;
        PromptIsDanger = true;
        PromptVisible = true;
    }

    [RelayCommand]
    private void ConfirmPrompt()
    {
        var kind = _promptKind;
        var promptEntry = _promptEntry;
        _promptKind = PromptKind.None;
        _promptEntry = null;
        PromptVisible = false;
        switch (kind)
        {
            case PromptKind.Delete:
                if (promptEntry is { } entry)
                    Track(_session.RequestDelete(entry.FullPath));
                break;
            case PromptKind.Rename:
                if (promptEntry is { } target && PromptInput.Trim().Length > 0)
                    Track(_session.RequestRename(target.FullPath, PromptInput.Trim()));
                break;
            case PromptKind.Mkdir:
                var name = PromptInput.Trim();
                if (name.Length > 0)
                    Track(_session.RequestMkdir(FileTransferPaths.Combine(CurrentPath, name)));
                break;
        }
    }

    // The host answers 0 when it could not queue the operation.
    private void Track(uint requestId)
    {
        if (requestId == 0)
        {
            ErrorText = Strings.FileTransferOperationFailed;
            return;
        }
        _operations.Add(requestId);
    }

    [RelayCommand]
    private void CancelPrompt()
    {
        _promptKind = PromptKind.None;
        _promptEntry = null;
        PromptVisible = false;
    }

    [RelayCommand]
    private void PauseTransfer(FileTransferRow? row)
    {
        if (row is not null)
            _session.PauseTransfer(row.Id);
    }

    [RelayCommand]
    private void ResumeTransfer(FileTransferRow? row)
    {
        if (row is not null)
            _session.ResumeTransfer(row.Id);
    }

    [RelayCommand]
    private void CancelTransfer(FileTransferRow? row)
    {
        if (row is not null)
            _session.CancelTransfer(row.Id);
    }

    [RelayCommand]
    private void ClearFinished() => _session.ClearFinishedTransfers();

    private void RequestListing(string path)
    {
        _lastListingRequest = _session.RequestDirectoryListing(path);
        // The host answers 0 when it could not queue the request at all.
        if (_lastListingRequest == 0)
        {
            ErrorText = Strings.FileTransferListingFailed;
            return;
        }
        ErrorText = "";
    }

    private void ApplyListing(RemoteDirectoryListing listing)
    {
        // A listing of a request the user has already replaced is stale.
        if (listing.RequestId != 0 && _lastListingRequest != 0 && listing.RequestId != _lastListingRequest)
            return;
        if (listing.Status != 0)
        {
            ErrorText = listing.Status switch
            {
                1 => Strings.FileTransferAccessDenied,
                2 => Strings.FileTransferNotFound,
                3 => Strings.FileTransferNotADirectory,
                _ => Strings.FileTransferListingFailed,
            };
            return;
        }
        ErrorText = "";
        CurrentPath = listing.Path;
        Entries.Clear();
        var ordered = listing.Entries
            .OrderBy(entry => entry.Type == FileTransferEntry.TypeDirectory ? 0 : 1)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        // The list is not virtualized, so a huge directory would create a row
        // per entry; the page shows the first ones and says so.
        foreach (var entry in ordered.Take(MaxListedEntries))
            Entries.Add(new FileTransferEntry(entry, FileTransferPaths.Combine(listing.Path, entry.Name)));
        if (SelectedEntry is { } selected)
            SelectedEntry = Entries.FirstOrDefault(entry => entry.FullPath == selected.FullPath);
        OnPropertyChanged(nameof(HasEntries));
        StatusText = ordered.Count > MaxListedEntries
            ? Strings.Format(Strings.FileTransferListingTruncated, MaxListedEntries)
            : Entries.Count == 0 ? Strings.FileTransferEmptyFolder : "";
    }

    private void ApplyOperationResult(uint requestId, int status)
    {
        _operations.Remove(requestId);
        if (status == 0)
        {
            ErrorText = "";
            StatusText = Strings.FileTransferOperationDone;
            RequestListing(CurrentPath);
            return;
        }
        ErrorText = status switch
        {
            1 => Strings.FileTransferAccessDenied,
            2 => Strings.FileTransferNotFound,
            3 => Strings.FileTransferNotEmpty,
            4 => Strings.FileTransferAlreadyExists,
            _ => Strings.FileTransferOperationFailed,
        };
    }

    private void RefreshTransfers()
    {
        var snapshots = _session.GetTransfers();
        var seen = new HashSet<uint>();
        foreach (var snapshot in snapshots)
        {
            seen.Add(snapshot.Id);
            if (_rows.TryGetValue(snapshot.Id, out var row))
            {
                row.Apply(snapshot);
            }
            else
            {
                row = new FileTransferRow(snapshot);
                _rows[snapshot.Id] = row;
                Transfers.Add(row);
            }
            // A finished download still sits in the staging area of the
            // platform; the platform moves it to a place the user can see.
            if (snapshot.State == TransferState.Done && _downloadPaths.Remove(snapshot.Id, out var staged))
                _ = PublishDownloadAsync(staged, snapshot.Name);
        }
        foreach (var id in _rows.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            Transfers.Remove(_rows[id]);
            _rows.Remove(id);
        }
    }

    // The download is done in the staging area: move it to a place the user
    // can see and drop the staging file. A platform that cannot do it keeps
    // the file where it is, and the page says where that is.
    private async Task PublishDownloadAsync(string stagedPath, string name)
    {
        if (FileTransferPlatform.PublishDownload is not { } publish)
            return;
        string? visible = null;
        var failed = false;
        try
        {
            // The copy is file system work; it must not run on the UI thread.
            visible = await Task.Run(() => publish(stagedPath, name));
        }
        catch (Exception exception)
        {
            failed = true;
            Trace.TraceWarning($"remoteflash: could not publish the download {stagedPath}: {exception.Message}");
        }
        if (visible is not null)
        {
            DeleteStaged(stagedPath);
            Report(() =>
            {
                ErrorText = "";
                StatusText = Strings.Format(Strings.FileTransferDownloadSaved, visible);
            });
            return;
        }
        Report(() =>
        {
            if (failed)
            {
                ErrorText = Strings.Format(Strings.FileTransferDownloadPublishFailed, stagedPath);
                return;
            }
            ErrorText = "";
            StatusText = Strings.Format(Strings.FileTransferDownloadKeptPrivate, stagedPath);
        });
    }

    // The staging file goes away with the copy; its empty folder with it.
    private static void DeleteStaged(string path)
    {
        try
        {
            if (File.Exists(path))
                File.Delete(path);
            var folder = Path.GetDirectoryName(path);
            if (folder is not null && Directory.Exists(folder) &&
                !Directory.EnumerateFileSystemEntries(folder).Any())
                Directory.Delete(folder);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // The page belongs to the UI thread; a platform call can finish on any.
    private static void Report(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess())
            action();
        else
            Dispatcher.UIThread.Post(action);
    }
}
