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

    private void Entry_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (sender is Control { DataContext: FileTransferEntry entry })
            Vm?.SelectedEntry = entry;
    }

    private void Entry_DoubleTapped(object? sender, TappedEventArgs e)
    {
        if (sender is Control { DataContext: FileTransferEntry entry })
            Vm?.OpenEntryCommand.Execute(entry);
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
            var files = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = Strings.FileTransferPickFilesToUpload,
                AllowMultiple = true,
            });
            foreach (var file in files)
            {
                var path = file.TryGetLocalPath();
                if (string.IsNullOrEmpty(path))
                    path = await UploadCache.CopyAsync(file);
                if (!string.IsNullOrEmpty(path))
                    vm.UploadFile(path);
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
