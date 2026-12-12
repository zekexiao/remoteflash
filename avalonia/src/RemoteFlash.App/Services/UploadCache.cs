using Avalonia.Platform.Storage;

namespace RemoteFlash.App.Services;

// Android pickers return content:// URIs, which the native sender cannot
// open. Such a file is copied into the app cache first, one directory per
// copy, so uploads of the same name to several sessions never overwrite each
// other's queued file.
public static class UploadCache
{
    public static async Task<string> CopyAsync(IStorageFile file)
    {
        var root = Path.Combine(Path.GetTempPath(), "remoteflash-upload");
        Prune(root);
        var cache = Path.Combine(root, Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(cache);
        var name = string.IsNullOrWhiteSpace(file.Name) ? $"upload-{Guid.NewGuid():N}" : file.Name;
        var path = Path.Combine(cache, name);
        await using (var source = await file.OpenReadAsync())
        await using (var target = File.Create(path))
            await source.CopyToAsync(target);
        return path;
    }

    // Copies older than a day are long sent or abandoned.
    private static void Prune(string root)
    {
        try
        {
            if (!Directory.Exists(root))
                return;
            var cutoff = DateTime.UtcNow.AddDays(-1);
            foreach (var entry in new DirectoryInfo(root).EnumerateFileSystemInfos())
            {
                if (entry.LastWriteTimeUtc >= cutoff)
                    continue;
                if (entry is DirectoryInfo directory)
                    directory.Delete(true);
                else
                    entry.Delete();
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }
}
