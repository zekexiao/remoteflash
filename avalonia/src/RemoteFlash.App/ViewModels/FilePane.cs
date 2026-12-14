using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using RemoteFlash.App.Services;
using RemoteFlash.Native;

namespace RemoteFlash.App.ViewModels;

public sealed partial class FilePane(FileTransferViewModel owner, bool local) : ObservableObject
{
    public bool Local => local;
    public bool Mobile => OperatingSystem.IsAndroid();
    public bool PickerOnly => local && Mobile;
    public bool CanPick => local && Mobile;
    public bool ShowSaveAs => !local && !Mobile;
    public string Title => local ? Strings.FilePaneLocal : Strings.FilePaneRemote;
    public string ActionText => local ? Strings.FileTransferUpload : Strings.FileTransferDownload;
    public ObservableCollection<FileTransferEntry> Items { get; } = [];
    private string _path = "";
    public string PathText => PickerOnly ? Strings.FilePanePicked :
        _path.Length == 0 ? Strings.FileTransferRootView : _path;
    public bool InFolder => !PickerOnly && _path.Length > 0;
    public bool CanCreate => InFolder && (local || owner.ModifyAllowed);
    public bool CanEdit => CanCreate && Selected.Length == 1;
    public bool CanSave => owner.BrowseAllowed && Selected is [{ Entry.Type: FileTransferEntry.TypeFile }];
    public bool CanSend => Selected.Length > 0 && Selected.All(x => x.Entry.Type == FileTransferEntry.TypeFile)
        && (local ? owner.CanUpload : owner.BrowseAllowed && (Mobile || owner.Local.InFolder));
    public string CountText => Strings.Format(Strings.FilePaneCount, Items.Count, Selected.Length);
    public bool AllSelected => Items.Count > 0 && Items.All(x => x.IsSelected);
    public FileTransferEntry[] Selected => Items.Where(x => x.IsSelected).ToArray();
    internal string DirectoryPath => _path;
    private int _generation;

    internal void Replace(string path, IEnumerable<FileTransferEntry> entries)
    {
        var selected = Selected.Select(x => x.FullPath).ToHashSet();
        _path = path;
        Items.Clear();
        foreach (var entry in entries)
        {
            entry.IsSelected = selected.Contains(entry.FullPath);
            Items.Add(entry);
        }
        Changed();
        (local ? owner.Remote : owner.Local).Changed();
    }

    internal void Changed()
    {
        OnPropertyChanged(string.Empty);
    }

    [RelayCommand]
    private void ToggleAll()
    {
        var select = !AllSelected;
        foreach (var item in Items)
            item.IsSelected = select;
        Changed();
    }

    [RelayCommand] private void Root() => Navigate("");
    [RelayCommand] private void Refresh() => Navigate(_path);
    [RelayCommand] private void Up() => Navigate(local ? Directory.GetParent(_path)?.FullName ?? "" : FileTransferPaths.Parent(_path) ?? "");
    [RelayCommand] private void Pick() => owner.UploadCommand.Execute(null);
    [RelayCommand] private void Save() => owner.OpenEntryCommand.Execute(Selected.SingleOrDefault());
    [RelayCommand] private void Send() => owner.Send(this);
    [RelayCommand] private void NewFolder() => owner.BeginEdit(this, owner.NewFolderCommand);
    [RelayCommand] private void Delete() => owner.BeginEdit(this, owner.DeleteCommand);
    [RelayCommand] private void Rename() => owner.BeginEdit(this, owner.RenameCommand);

    internal void Navigate(string path)
    {
        if (!local)
            owner.RequestListing(path);
        else if (!Mobile)
            _ = LoadAsync(path);
    }

    private async Task LoadAsync(string path)
    {
        var generation = ++_generation;
        try
        {
            var entries = await Task.Run(() => ReadDirectory(path));
            if (generation != _generation)
                return;
            Replace(path, entries.Take(FileTransferViewModel.MaxListedEntries));
            if (entries.Length > FileTransferViewModel.MaxListedEntries)
                owner.StatusText = Strings.Format(Strings.FileTransferListingTruncated, FileTransferViewModel.MaxListedEntries);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        {
            if (generation == _generation)
                owner.ReportError(error.Message);
        }
    }

    private static FileTransferEntry[] ReadDirectory(string path)
    {
        if (path.Length == 0)
            return Directory.GetLogicalDrives().Select(d => new FileTransferEntry(new RemoteFileEntry(d, 2, 0, 0), d)).ToArray();
        return new DirectoryInfo(path).EnumerateFileSystemInfos().Take(FileTransferViewModel.MaxListedEntries + 1)
            .Select(info =>
            {
                var link = info.Attributes.HasFlag(FileAttributes.ReparsePoint);
                var type = link ? FileTransferEntry.TypeSymlink : info is DirectoryInfo ? FileTransferEntry.TypeDirectory : FileTransferEntry.TypeFile;
                var size = !link && info is FileInfo file ? (ulong)file.Length : 0;
                var time = (ulong)Math.Max(0, new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds());
                return new FileTransferEntry(new RemoteFileEntry(info.Name, type, size, time), info.FullName);
            }).OrderByDescending(x => x.IsDirectory).ThenBy(x => x.Name, StringComparer.CurrentCultureIgnoreCase).ToArray();
    }
}
