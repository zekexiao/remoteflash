using System.Globalization;

namespace RemoteFlash.App.Services;

// Path arithmetic for the remote file system. The host speaks native paths
// (Windows drive letters or POSIX roots), so the helpers work on the text
// itself instead of System.IO, which only knows the local file system.
public static class FileTransferPaths
{
    private static readonly char[] Separators = ['\\', '/'];

    // The host root view: the drive list on Windows, the mount points on a
    // POSIX host. Its path is empty.
    public static bool IsRootView(string path) => path.Length == 0;

    // A drive root such as "C:\" is the top of its own tree.
    public static bool IsDriveRoot(string name) =>
        name.Length == 2 && name[1] == ':' && char.IsLetter(name[0]);

    public static string Combine(string parent, string name)
    {
        if (name.Length == 0)
            return parent;
        if (parent.Length == 0)
            return IsDriveRoot(name) ? name + "\\" : name;
        var separator = SeparatorFor(parent);
        return parent.EndsWith(separator) ? parent + name : parent + separator + name;
    }

    // The parent directory, or null when there is none: the root view has no
    // parent. A drive root and the POSIX root both go up to the root view.
    public static string? Parent(string path)
    {
        if (path.Length == 0)
            return null;
        var trimmed = path.TrimEnd(Separators);
        if (trimmed.Length == 0)
            return "";
        var index = trimmed.LastIndexOfAny(Separators);
        if (index < 0)
            return IsDriveRoot(trimmed) ? "" : null;
        var parent = trimmed[..index];
        if (parent.Length == 2 && parent[1] == ':')
            return parent + "\\";
        return parent.Length == 0 ? "/" : parent;
    }

    private static char SeparatorFor(string path) => path.StartsWith('/') ? '/' : '\\';
}

// Sizes and times as they are shown in the file list.
public static class FileTransferFormat
{
    public static string Size(ulong bytes)
    {
        if (bytes < 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes} B");
        if (bytes < 1024UL * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0:0.#} KB");
        if (bytes < 1024UL * 1024 * 1024)
            return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024.0:0.#} MB");
        return string.Create(CultureInfo.InvariantCulture, $"{bytes / 1024.0 / 1024.0 / 1024.0:0.#} GB");
    }

    public static string Time(ulong seconds)
    {
        if (seconds == 0)
            return "";
        return DateTimeOffset.FromUnixTimeSeconds((long)seconds).LocalDateTime
            .ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
    }
}
