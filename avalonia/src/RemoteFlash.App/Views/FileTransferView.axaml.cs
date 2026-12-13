using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Platform.Storage;
using Avalonia.VisualTree;
using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;

namespace RemoteFlash.App.Views;

// The file transfer page of one session. The platform file pickers live here:
// the view model asks for them and gets the chosen paths back, so the same
// page works in its own window and inside the session page.
public partial class FileTransferView : UserControl
{
    private FileTransferViewModel? _bound;

    public FileTransferView()
    {
        InitializeComponent();
        // The page can be hosted with a view model that only exists once the
        // page is opened, so the binding follows the data context and not
        // the attachment to the tree.
        DataContextChanged += (_, _) => Bind();
    }

    private FileTransferViewModel? Vm => DataContext as FileTransferViewModel;

    protected override void OnAttachedToVisualTree(VisualTreeAttachmentEventArgs e)
    {
        base.OnAttachedToVisualTree(e);
        Bind();
    }

    protected override void OnDetachedFromVisualTree(VisualTreeAttachmentEventArgs e)
    {
        Unbind();
        base.OnDetachedFromVisualTree(e);
    }

    // Takes over the view model: the page listens to its requests and polls
    // the host while it is the current one.
    private void Bind()
    {
        if (ReferenceEquals(_bound, Vm))
            return;
        Unbind();
        if (Vm is not { } vm)
            return;
        _bound = vm;
        vm.UploadRequested += OnUploadRequested;
        vm.DownloadRequested += OnDownloadRequested;
        vm.Start();
    }

    private void Unbind()
    {
        if (_bound is not { } vm)
            return;
        vm.UploadRequested -= OnUploadRequested;
        vm.DownloadRequested -= OnDownloadRequested;
        vm.StopPolling();
        _bound = null;
    }

    private void Entry_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is not Control { DataContext: FileTransferEntry entry } control)
            return;
        var pane = control.GetVisualAncestors().OfType<Control>()
            .Select(ancestor => ancestor.DataContext as FilePane ??
                (ancestor as ContentControl)?.Content as FilePane)
            .FirstOrDefault(candidate => candidate is not null);
        if (pane is null)
            return;
        if (entry.IsDirectory && sender is Button and not CheckBox)
            pane.Navigate(entry.FullPath);
        else
        {
            entry.IsSelected = !entry.IsSelected;
            pane.Changed();
        }
    }

    private void Switch_Click(object? sender, RoutedEventArgs e)
    {
        if (Vm is { } vm)
            vm.ShowLocal = sender == LocalTab;
    }

    private void PauseTransfer_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: FileTransferRow row })
            Vm?.PauseTransferCommand.Execute(row);
    }

    private void ResumeTransfer_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: FileTransferRow row })
            Vm?.ResumeTransferCommand.Execute(row);
    }

    private void CancelTransfer_Click(object? sender, RoutedEventArgs e)
    {
        if (sender is Control { DataContext: FileTransferRow row })
            Vm?.CancelTransferCommand.Execute(row);
    }

    private async void OnUploadRequested()
    {
        if (Vm is not { } vm)
            return;
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
            return;
        try
        {
            var destination = vm.CurrentPath;
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Strings.FileTransferPickFilesToUpload,
                AllowMultiple = true,
            });
            foreach (var file in files)
            {
                if (!FileTransferViewModel.SafeName(file.Name))
                {
                    vm.ReportError(Strings.FilePaneInvalid);
                    continue;
                }
                var path = vm.Mobile ? null : file.TryGetLocalPath();
                if (string.IsNullOrEmpty(path))
                    path = await UploadCache.CopyAsync(file);
                if (string.IsNullOrEmpty(path))
                    continue;
                if (vm.Mobile)
                {
                    var info = new FileInfo(path);
                    vm.Local.Items.Add(new FileTransferEntry(new(file.Name, FileTransferEntry.TypeFile, (ulong)info.Length, 0), path)
                        { IsSelected = true });
                    vm.Local.Changed();
                }
                else
                    vm.UploadFile(path, destination);
            }
        }
        catch (Exception)
        {
            vm.ReportError(Strings.CouldNotOpenTheFilePicker);
        }
    }

    private async void OnDownloadRequested(FileTransferEntry entry)
    {
        if (Vm is not { } vm)
            return;
        if (!FileTransferViewModel.SafeName(entry.Name))
        {
            vm.ReportError(Strings.FilePaneInvalid);
            return;
        }
        // The phone has no storage permission: it stages the download in the
        // app's own folder and moves it to a visible place once the transfer
        // is done. The desktop asks the user where to save the file.
        if (FileTransferPlatform.RequestDownloadPath is { } requestPath)
        {
            string? staged;
            try
            {
                staged = await requestPath(entry.Name);
            }
            catch (Exception)
            {
                vm.ReportError(Strings.FileTransferSavePathUnavailable);
                return;
            }
            // The phone has no picker here: no path means the app could not
            // make room for the file.
            if (string.IsNullOrEmpty(staged))
            {
                vm.ReportError(Strings.FileTransferSavePathUnavailable);
                return;
            }
            vm.DownloadFile(entry, staged);
            return;
        }
        var storage = TopLevel.GetTopLevel(this)?.StorageProvider;
        if (storage is null)
            return;
        try
        {
            var file = await storage.SaveFilePickerAsync(new FilePickerSaveOptions
            {
                Title = Strings.FileTransferChooseSaveLocation,
                SuggestedFileName = entry.Name,
            });
            // A cancelled picker starts nothing.
            if (file is null)
                return;
            var path = file.TryGetLocalPath();
            if (string.IsNullOrEmpty(path))
            {
                vm.ReportError(Strings.FileTransferSavePathUnavailable);
                return;
            }
            vm.DownloadFile(entry, path);
        }
        catch (Exception)
        {
            vm.ReportError(Strings.CouldNotOpenTheFilePicker);
        }
    }
}
