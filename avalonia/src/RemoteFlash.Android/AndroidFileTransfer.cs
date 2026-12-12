using Android.Content;
using Android.Provider;
using RemoteFlash.App.Services;

namespace RemoteFlash.Android;

// The phone has no storage permission, so a download is staged in the app's
// private directory and moved to a place the user can see once the transfer
// is done: the Downloads collection of MediaStore on API 29 and newer, the
// document picker on API 28.
public static class AndroidFileTransfer
{
    private const string StagingFolder = "remoteflash-downloads";

    // Installs the platform seams of the file transfer page.
    public static void Install(Context context)
    {
        FileTransferPlatform.RequestDownloadPath = name => Task.FromResult(StagePath(context, name));
        FileTransferPlatform.PublishDownload = (staged, name) => PublishAsync(context, staged, name);
    }

    // The native sender needs a real path to write to. The app's own folder
    // needs no permission; the file is moved out of it afterwards.
    private static string? StagePath(Context context, string name)
    {
        try
        {
            var root = context.GetExternalFilesDir(null)?.AbsolutePath ?? context.FilesDir?.AbsolutePath;
            if (root is null)
                return null;
            var folder = Path.Combine(root, StagingFolder, Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(folder);
            return Path.Combine(folder, SafeName(name));
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
    }

    // The name comes from the host's file listing, so it may carry path
    // separators or characters the file system does not take.
    private static string SafeName(string name)
    {
        var fileName = Path.GetFileName(name);
        var cleaned = new string(fileName.Select(character =>
            character is '/' or '\\' or ':' or '\0' ? '_' : character).ToArray()).Trim();
        if (cleaned.Length == 0)
            return "download";
        return cleaned.Length > 120 ? cleaned[..120] : cleaned;
    }

    private static async Task<string?> PublishAsync(Context context, string stagedPath, string name)
    {
        if (!File.Exists(stagedPath))
            return null;
        if (OperatingSystem.IsAndroidVersionAtLeast(29))
            return await PublishToMediaStoreAsync(context, stagedPath, name);
        return await PublishWithPickerAsync(stagedPath, name);
    }

    // API 29 and newer: the Downloads collection of MediaStore takes the file
    // without any permission.
    private static async Task<string?> PublishToMediaStoreAsync(Context context, string stagedPath, string name)
    {
        // The Downloads collection only exists from API 29 on.
        if (!OperatingSystem.IsAndroidVersionAtLeast(29))
            return null;
        var resolver = context.ContentResolver;
        if (resolver is null)
            return null;
        var values = new ContentValues();
        values.Put(MediaStore.IMediaColumns.DisplayName, name);
        values.Put(MediaStore.IMediaColumns.MimeType, MimeTypeOf(name));
        values.Put(MediaStore.IMediaColumns.RelativePath, "Download");
        values.Put(MediaStore.IMediaColumns.IsPending, 1);
        global::Android.Net.Uri? uri = null;
        var published = false;
        try
        {
            uri = resolver.Insert(MediaStore.Downloads.ExternalContentUri, values);
            if (uri is null)
                return null;
            using (var output = resolver.OpenOutputStream(uri))
            {
                if (output is null)
                    return null;
                await using var input = File.OpenRead(stagedPath);
                await input.CopyToAsync(output);
            }
            values.Clear();
            values.Put(MediaStore.IMediaColumns.IsPending, 0);
            resolver.Update(uri, values, null, null);
            published = true;
            return $"Download/{name}";
        }
        catch (IOException)
        {
            return null;
        }
        catch (UnauthorizedAccessException)
        {
            return null;
        }
        finally
        {
            // A half written entry is not shown to the user.
            if (!published && uri is not null)
            {
                try
                {
                    resolver.Delete(uri, null, null);
                }
                catch (Exception)
                {
                }
            }
        }
    }

    // API 28 has no scoped storage yet: the document picker asks the user
    // where the file goes.
    private static async Task<string?> PublishWithPickerAsync(string stagedPath, string name)
    {
        var activity = MainActivity.Current;
        if (activity is null)
            return null;
        var uri = await activity.PickSaveLocationAsync(name);
        if (uri is null)
            return null;
        var resolver = activity.ContentResolver;
        if (resolver is null)
            return null;
        using (var output = resolver.OpenOutputStream(uri))
        {
            if (output is null)
                return null;
            await using var input = File.OpenRead(stagedPath);
            await input.CopyToAsync(output);
        }
        // The name of the document the user picked is what they see in the
        // file manager.
        var target = global::Android.Net.Uri.Decode(uri.LastPathSegment ?? "");
        return string.IsNullOrWhiteSpace(target) ? name : target;
    }

    // The few types the file list shows; everything else is a plain file.
    private static string MimeTypeOf(string name)
    {
        var extension = Path.GetExtension(name).TrimStart('.').ToLowerInvariant();
        return extension switch
        {
            "txt" => "text/plain",
            "md" => "text/markdown",
            "csv" => "text/csv",
            "html" or "htm" => "text/html",
            "json" => "application/json",
            "xml" => "text/xml",
            "pdf" => "application/pdf",
            "png" => "image/png",
            "jpg" or "jpeg" => "image/jpeg",
            "gif" => "image/gif",
            "webp" => "image/webp",
            "svg" => "image/svg+xml",
            "mp3" => "audio/mpeg",
            "wav" => "audio/wav",
            "mp4" => "video/mp4",
            "mkv" => "video/x-matroska",
            "zip" => "application/zip",
            "gz" => "application/gzip",
            "7z" => "application/x-7z-compressed",
            _ => "application/octet-stream",
        };
    }
}
