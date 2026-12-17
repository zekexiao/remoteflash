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
    [ObservableProperty] private string _rateText = "";
    [ObservableProperty] private string _progressText = "";
    [ObservableProperty] private double _progress;
    [ObservableProperty] private bool _canPause;
    [ObservableProperty] private bool _canResume;
    [ObservableProperty] private bool _canCancel;

    public FileTransferRow(TransferSnapshot snapshot, string rateText = "") => Apply(snapshot, rateText);

    public string DirectionText => IsDownload ? Strings.FileTransferDownload : Strings.FileTransferUpload;

    public void Apply(TransferSnapshot snapshot, string rateText = "")
    {
        Id = snapshot.Id;
        IsDownload = snapshot.Download;
        Name = snapshot.Name;
        StateText = Describe(snapshot.State);
        RateText = rateText;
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
    internal const int MaxListedEntries = 2000;

    private readonly IFileTransferSession _session;
    private readonly SessionViewModel? _owner;
    private uint? _lastPermissions;
    internal bool BrowseAllowed => _owner?.CanBrowseFiles != false;
    internal bool ModifyAllowed => _owner?.CanModifyFiles != false;
    private readonly Func<bool>? _sessionAlive;
    private readonly Func<long> _clockMs;
    private readonly DispatcherTimer _timer;
    private readonly Dictionary<uint, FileTransferRow> _rows = new();
    private readonly Dictionary<uint, (ulong Done, long Ms, double BytesPerSecond)> _rateSamples = new();
    private readonly HashSet<uint> _operations = new();
    // The staging paths of the downloads this page started, so a finished
    // download can be moved to a place the user can see afterwards.
    private readonly Dictionary<uint, string> _downloadPaths = new();
    private readonly Dictionary<uint, string> _destinations = new();
    private readonly Dictionary<uint, string> _downloadNames = new();
    private readonly Dictionary<uint, Task> _finishing = new();
    private bool _hidden;
    private uint _lastListingRequest;
    private bool _disposed;

    public FileTransferViewModel(SessionViewModel owner)
        : this(new NativeFileTransferSession(owner.Session), () => owner.InSession)
    {
        _owner = owner;
        _lastPermissions = owner.EffectivePermissions;
    }

    internal FileTransferViewModel(IFileTransferSession session, Func<bool>? sessionAlive = null,
        Func<long>? clockMs = null)
    {
        _session = session;
        Local = new(this, true);
        Remote = new(this, false);
        _sessionAlive = sessionAlive;
        _clockMs = clockMs ?? (() => Environment.TickCount64);
        _timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _timer.Tick += (_, _) => Poll();
    }

    public FilePane Local { get; }
    public FilePane Remote { get; }
    public bool Mobile => OperatingSystem.IsAndroid();
    [ObservableProperty, NotifyPropertyChangedFor(nameof(LocalVisible), nameof(RemoteVisible))] private bool _showLocal;
    public bool LocalVisible => !Mobile || ShowLocal;
    public bool RemoteVisible => !Mobile || !ShowLocal;
    public int RemoteColumn => Mobile ? 0 : 1;
    public int PaneSpan => Mobile ? 2 : 1;
    public ObservableCollection<FileTransferEntry> Entries => Remote.Items;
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
    public bool CanUpload => !IsRootView && _owner?.CanSendFiles != false;
    public bool CanDelete => ModifyAllowed && SelectedEntry is not null;
    public bool CanRename => ModifyAllowed && SelectedEntry is not null;
    public bool CanDownload => BrowseAllowed && SelectedEntry is { IsDirectory: false };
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
        if (_disposed || (_timer.IsEnabled && !_hidden))
            return;
        _hidden = false;
        if (!Mobile)
            Local.Navigate(_localStarted ? Local.DirectoryPath : Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
        _localStarted = true;
        _timer.Start();
        RequestListing(CurrentPath);
    }

    private bool _localStarted;

    public void StopPolling()
    {
        _hidden = true;
        if (_downloadPaths.Count == 0)
            _timer.Stop();
    }

    public void Dispose()
    {
        if (_disposed)
            return;
        // InSession becomes false only after the native worker has stopped.
        // A staged final file exists only after FileResult completed the download.
        // Reconcile that file as well, covering completion during StopAsync.
        if (_sessionAlive?.Invoke() == false)
            CompleteAfterNativeStop();
        _disposed = true;
        _timer.Stop();
        UploadRequested = null;
        DownloadRequested = null;
    }

    // Native stop has joined the writer. A final staged file is a completed
    // download, while an unfinished download has only its .part file.
    internal void CompleteAfterNativeStop()
    {
        _hidden = true;
        _timer.Stop();
        foreach (var (id, staged) in _downloadPaths.ToArray())
        {
            if (_finishing.ContainsKey(id))
                continue;
            if (!File.Exists(staged))
            {
                CleanupDownload(staged);
                ForgetDownload(id);
            }
            else if (_destinations.TryGetValue(id, out var destination))
            {
                // Synchronous filesystem work here survives application exit and
                // never waits for a UI continuation. Never overwrite a target.
                try { File.Move(staged, destination, overwrite: false); }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    try { File.WriteAllText(staged + ".destination.txt", destination); }
                    catch (Exception recoveryError) when (recoveryError is IOException or UnauthorizedAccessException)
                    {
                        Trace.TraceWarning($"remoteflash: download {staged} belongs at {destination}: {recoveryError.Message}");
                    }
                    ErrorText = $"{error.Message} · {destination} · {staged}";
                }
                ForgetDownload(id);
            }
            else if (_downloadNames.TryGetValue(id, out var name))
                FinishDownload(id, () => PublishDownloadAsync(staged, name));
            // Keep an unrecognized final file intact for recovery.
        }
    }

    private void ForgetDownload(uint id)
    {
        _downloadPaths.Remove(id);
        _destinations.Remove(id);
        _downloadNames.Remove(id);
    }

    // The session owner calls this while native snapshots are still available.
    // Completed downloads retain their destination reservation until publication ends.
    internal async Task PrepareSessionCloseAsync()
    {
        _hidden = true;
        _timer.Stop();
        RefreshTransfers();
        foreach (var id in _downloadPaths.Keys.Where(id => !_finishing.ContainsKey(id)).ToArray())
            _session.CancelTransfer(id);
        await Task.WhenAll(_finishing.Values.ToArray());
        RefreshTransfers();
        await Task.WhenAll(_finishing.Values.ToArray());
    }

    private void FinishDownload(uint id, Func<Task> finish)
    {
        if (_finishing.ContainsKey(id))
            return;
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _finishing[id] = completion.Task;
        async Task RunAsync()
        {
            try
            {
                await finish();
                completion.TrySetResult();
            }
            catch (Exception error)
            {
                completion.TrySetException(error);
                Trace.TraceWarning($"remoteflash: download finalization failed: {error.Message}");
            }
            finally
            {
                ForgetDownload(id);
                _finishing.Remove(id);
            }
        }
        _ = RunAsync();
    }

    internal void Poll()
    {
        if (_disposed)
            return;
        // The session owns the native handle: when it ends, the page stops
        // asking for listings it will never get.
        if (_sessionAlive?.Invoke() == false)
        {
            _timer.Stop();
            return;
        }
        if (_lastPermissions != _owner?.EffectivePermissions)
        {
            _lastPermissions = _owner?.EffectivePermissions;
            if (!BrowseAllowed)
            {
                Remote.Replace("", []);
                CurrentPath = "";
                ErrorText = Strings.FileTransferAccessDenied;
            }
            else if (!_hidden) RequestListing(CurrentPath);
            Local.Changed();
            Remote.Changed();
            OnPropertyChanged(string.Empty);
        }
        if (_session.TryTakeDirectoryListing() is { } listing && BrowseAllowed)
            ApplyListing(listing);
        while (_session.TryTakeFileOpResult(out var requestId, out var status))
            ApplyOperationResult(requestId, status);
        RefreshTransfers();
        if (_hidden && _downloadPaths.Count == 0)
            _timer.Stop();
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
    public void UploadFile(string localPath) => UploadFile(localPath, CurrentPath);

    internal void UploadFile(string localPath, string destination)
    {
        if (_disposed || localPath.Length == 0 || _sessionAlive?.Invoke() == false)
            return;
        if (destination.Length == 0)
        {
            ErrorText = Strings.FileTransferChooseFolderFirst;
            return;
        }
        if (_session.StartUpload(localPath, destination) == 0)
        {
            ErrorText = Strings.FileTransferOperationFailed;
            return;
        }
        ErrorText = "";
    }

    // Starts one download into the path the user picked.
    public void DownloadFile(FileTransferEntry entry, string localPath)
    {
        if (_disposed || localPath.Length == 0 || _sessionAlive?.Invoke() == false)
            return;
        if (!Mobile && (Path.Exists(localPath) || _destinations.Values.Contains(localPath, StringComparer.OrdinalIgnoreCase)))
        {
            ErrorText = Strings.FileTransferAlreadyExists;
            return;
        }
        var staged = Mobile ? localPath : Path.Combine(Path.GetDirectoryName(localPath)!, $".rf-{Guid.NewGuid():N}");
        var transfer = _session.StartDownload(entry.FullPath, staged);
        if (transfer == 0)
        {
            ErrorText = Strings.FileTransferOperationFailed;
            return;
        }
        // The path is kept so the finished file can be moved out of the
        // staging area of the platform afterwards.
        _downloadPaths[transfer] = staged;
        _downloadNames[transfer] = entry.Name;
        if (!Mobile)
            _destinations[transfer] = localPath;
        _timer.Start();
        ErrorText = "";
    }

    internal static bool SafeName(string name) => !string.IsNullOrWhiteSpace(name) && name is not ("." or "..")
        && name.IndexOfAny(['/', '\\', ':', '\0']) < 0 && name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;

    internal void Send(FilePane pane)
    {
        if (!pane.CanSend)
            return;
        var destination = pane.Local ? CurrentPath : Local.DirectoryPath;
        var failed = 0;
        foreach (var entry in pane.Selected)
        {
            if (pane.Local)
                UploadFile(entry.FullPath, destination);
            else if (!SafeName(entry.Name))
                ErrorText = Strings.FilePaneInvalid;
            else if (Mobile)
                DownloadRequested?.Invoke(entry);
            else
                DownloadFile(entry, Path.Combine(destination, entry.Name));
            if (ErrorText.Length > 0)
                failed++;
        }
        if (failed > 0)
            ErrorText = Strings.Format(Strings.FilePaneFailed, failed);
    }

    private FilePane? _editing;
    private string _editDirectory = "";

    internal void BeginEdit(FilePane pane, IRelayCommand command)
    {
        if (!pane.InFolder || PromptVisible)
            return;
        _editing = pane;
        _editDirectory = pane.DirectoryPath;
        var selected = pane.Selected;
        var previous = SelectedEntry;
        SelectedEntry = selected.Length == 1 ? selected[0] : null;
        command.Execute(null);
        if (pane.Local && PromptIsDanger && SelectedEntry is { } target)
            PromptMessage = Strings.Format(Strings.FilePaneDelete, target.FullPath);
        SelectedEntry = previous;
        foreach (var entry in selected)
            entry.IsSelected = true;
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
        var pane = _editing;
        _editing = null;
        _promptKind = PromptKind.None;
        _promptEntry = null;
        PromptVisible = false;
        if (kind is PromptKind.Rename or PromptKind.Mkdir && !SafeName(PromptInput.Trim()))
        {
            ErrorText = Strings.FilePaneInvalid;
            return;
        }
        if (pane is { Local: true })
        {
            _ = EditLocalAsync(kind, promptEntry, _editDirectory, PromptInput.Trim());
            return;
        }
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
                    Track(_session.RequestMkdir(FileTransferPaths.Combine(pane is null ? CurrentPath : _editDirectory, name)));
                break;
        }
    }

    private async Task EditLocalAsync(PromptKind kind, FileTransferEntry? entry, string directory, string name)
    {
        if (Mobile || directory.Length == 0)
            return;
        try
        {
            await Task.Run(() =>
            {
                var target = Path.Combine(directory, name);
                if (kind == PromptKind.Mkdir)
                {
                    if (Path.Exists(target))
                        throw new IOException(Strings.FileTransferAlreadyExists);
                    Directory.CreateDirectory(target);
                }
                else if (entry is not null && !File.GetAttributes(entry.FullPath).HasFlag(FileAttributes.ReparsePoint))
                {
                    if (kind == PromptKind.Delete)
                    {
                        if (entry.IsDirectory) Directory.Delete(entry.FullPath, recursive: false);
                        else File.Delete(entry.FullPath);
                    }
                    else if (kind == PromptKind.Rename)
                    {
                        if (entry.IsDirectory) Directory.Move(entry.FullPath, target);
                        else File.Move(entry.FullPath, target, overwrite: false);
                    }
                }
                else throw new IOException(Strings.FileTransferAccessDenied);
            });
            ErrorText = "";
            if (Local.DirectoryPath == directory)
                Local.Navigate(directory);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            ErrorText = error.Message;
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
        _editing = null;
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
    private void ClearFinished()
    {
        RefreshTransfers();
        if (_downloadPaths.Count == 0)
            _session.ClearFinishedTransfers();
    }

    internal void RequestListing(string path)
    {
        if (!BrowseAllowed)
        {
            ErrorText = Strings.FileTransferAccessDenied;
            return;
        }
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
        var ordered = listing.Entries
            .OrderBy(entry => entry.Type == FileTransferEntry.TypeDirectory ? 0 : 1)
            .ThenBy(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        // The list is not virtualized, so a huge directory would create a row
        // per entry; the page shows the first ones and says so.
        Remote.Replace(listing.Path, ordered.Take(MaxListedEntries).Select(entry =>
            new FileTransferEntry(entry, FileTransferPaths.Combine(listing.Path, entry.Name))));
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
            var rate = UpdateRate(snapshot);
            if (_rows.TryGetValue(snapshot.Id, out var row))
            {
                row.Apply(snapshot, rate);
            }
            else
            {
                row = new FileTransferRow(snapshot, rate);
                _rows[snapshot.Id] = row;
                Transfers.Add(row);
            }
            // A finished download still sits in the staging area of the
            // platform; the platform moves it to a place the user can see.
            if ((snapshot.State is TransferState.Done or TransferState.Failed or TransferState.Cancelled) &&
                _downloadPaths.TryGetValue(snapshot.Id, out var staged) && !_finishing.ContainsKey(snapshot.Id))
            {
                var desktop = _destinations.TryGetValue(snapshot.Id, out var destination);
                if (snapshot.State != TransferState.Done)
                {
                    FinishDownload(snapshot.Id, () => Task.Run(() => CleanupDownload(staged)));
                    continue;
                }
                if (desktop)
                    FinishDownload(snapshot.Id, () => FinishDesktopAsync(staged, destination!));
                else
                    FinishDownload(snapshot.Id, () => PublishDownloadAsync(staged, snapshot.Name));
            }
        }
        foreach (var id in _rows.Keys.Where(id => !seen.Contains(id)).ToList())
        {
            Transfers.Remove(_rows[id]);
            _rows.Remove(id);
            _rateSamples.Remove(id);
        }
    }

    // Per-transfer smoothed speed from consecutive polls. Only active
    // transfers show one; paused/queued/finished rows clear it and restart
    // their sample when they become active again.
    private string UpdateRate(TransferSnapshot snapshot)
    {
        if (snapshot.State != TransferState.Active)
        {
            _rateSamples.Remove(snapshot.Id);
            return "";
        }
        var now = _clockMs();
        if (!_rateSamples.TryGetValue(snapshot.Id, out var sample))
        {
            _rateSamples[snapshot.Id] = (snapshot.Done, now, 0);
            return "";
        }
        var elapsedMs = now - sample.Ms;
        if (elapsedMs < 50)
            return sample.BytesPerSecond > 0 ? FormatRate(sample.BytesPerSecond) : "";
        var delta = snapshot.Done >= sample.Done ? snapshot.Done - sample.Done : 0;
        var instant = delta * 1000.0 / elapsedMs;
        var smoothed = sample.BytesPerSecond > 0 ? sample.BytesPerSecond * 0.5 + instant * 0.5 : instant;
        _rateSamples[snapshot.Id] = (snapshot.Done, now, smoothed);
        return FormatRate(smoothed);
    }

    private static string FormatRate(double bytesPerSecond) =>
        bytesPerSecond <= 0 ? "" : $"{FileTransferFormat.Size((ulong)Math.Round(bytesPerSecond))}/s";

    private static void CleanupDownload(string staged)
    {
        foreach (var path in new[] { staged, staged + ".part" })
        {
            try { File.Delete(path); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"remoteflash: could not remove download staging file {path}: {error.Message}");
            }
        }
    }

    private Task FinishDesktopAsync(string staged, string destination)
    {
        try
        {
            // This short, non-overwriting rename also completes during synchronous
            // application disposal, without a dependency on the UI message loop.
            File.Move(staged, destination, overwrite: false);
            if (!_hidden && Path.GetDirectoryName(destination) == Local.DirectoryPath)
                Local.Navigate(Local.DirectoryPath);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            // Keep a durable target name beside the recovered file if the UI is gone.
            var recovery = staged + ".destination.txt";
            try
            {
                File.WriteAllText(recovery, destination);
            }
            catch (Exception recoveryError) when (recoveryError is IOException or UnauthorizedAccessException)
            {
                Trace.TraceWarning($"remoteflash: download recovery target {destination}, staging {staged}: {recoveryError.Message}");
            }
            ErrorText = $"{error.Message} · {destination} · {staged}";
        }
        return Task.CompletedTask;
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
