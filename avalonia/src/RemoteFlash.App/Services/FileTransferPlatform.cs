namespace RemoteFlash.App.Services;

// The platform seams of the file transfer page. The desktop writes the
// download where the user picked it; the phone has no storage permission,
// so it stages the download in the app's private directory and moves it to
// a place the user can see once the transfer is done.
public static class FileTransferPlatform
{
    // Asks the platform where a download may be written. Answers a local
    // path, or null when the user cancelled. It is installed only where the
    // desktop save picker does not fit.
    public static Func<string, Task<string?>>? RequestDownloadPath { get; set; }

    // Moves a finished download out of the staging area into a place the
    // user can see. Answers the visible path, or null when the platform
    // could not do it and the file has to stay where it is.
    public static Func<string, string, Task<string?>>? PublishDownload { get; set; }
}
