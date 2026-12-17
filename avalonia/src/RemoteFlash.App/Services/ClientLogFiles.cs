using System.Text;

namespace RemoteFlash.App.Services;

// Naming, retention and single-line formatting rules for the desktop client
// log. Kept separate from the writer so calendar boundaries, prefix/date
// filtering and injection flattening can be tested without touching the real
// user log directory.
internal static class ClientLogFiles
{
    internal const string Prefix = "client_";
    internal const int RetentionDays = 31;

    // Uses the ordinary per-user location; no ACL/permission policy changes are
    // applied here (unlike the separate machine-protected service directory).
    internal static string ResolveClientLogDirectory()
    {
        var home = Environment.GetEnvironmentVariable("HOME");
        if (string.IsNullOrWhiteSpace(home))
            home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        var localAppData = Environment.GetEnvironmentVariable("LOCALAPPDATA");
        if (string.IsNullOrWhiteSpace(localAppData))
            localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        return ResolveClientLogDirectory(OperatingSystem.IsWindows(), OperatingSystem.IsMacOS(),
            Environment.GetEnvironmentVariable("REMOTEFLASH_CLIENT_LOG_DIR"), localAppData, home,
            Environment.GetEnvironmentVariable("XDG_STATE_HOME"));
    }

    internal static string ResolveClientLogDirectory(bool windows, bool macos, string? overrideDirectory,
        string? localAppData, string? home, string? xdgStateHome)
    {
        if (!string.IsNullOrWhiteSpace(overrideDirectory))
            return overrideDirectory.Trim();
        if (windows)
        {
            var root = string.IsNullOrWhiteSpace(localAppData) ? Path.GetTempPath() : localAppData;
            return Path.Combine(root, "remoteflash", "logs");
        }
        if (macos)
        {
            var root = string.IsNullOrWhiteSpace(home) ? Path.GetTempPath() : home;
            return Path.Combine(root, "Library", "Logs", "remoteflash");
        }
        var stateRoot = !string.IsNullOrWhiteSpace(xdgStateHome)
            ? xdgStateHome
            : !string.IsNullOrWhiteSpace(home) ? Path.Combine(home, ".local", "state") : Path.GetTempPath();
        return Path.Combine(stateRoot, "remoteflash", "logs");
    }

    internal static string LogFileName(DateTime now) =>
        $"{Prefix}{now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)}.log";

    internal static bool IsClientLogName(string name) => TryParseClientLogDate(name, out _);

    internal static bool TryParseClientLogDate(string name, out DateOnly date) =>
        TryParseLogDate(name, Prefix, out date);

    internal static bool TryParseLogDate(string name, string prefix, out DateOnly date)
    {
        date = default;
        const string suffix = ".log";
        const int dateLength = 10;
        if (string.IsNullOrEmpty(prefix) || name.Length != prefix.Length + dateLength + suffix.Length ||
            !name.StartsWith(prefix, StringComparison.Ordinal) ||
            !name.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        var slice = name.AsSpan(prefix.Length, dateLength);
        for (var i = 0; i < slice.Length; i++)
        {
            if (i == 4 || i == 7)
            {
                if (slice[i] != '-')
                    return false;
            }
            else if (!char.IsAsciiDigit(slice[i]))
            {
                return false;
            }
        }
        return DateOnly.TryParseExact(slice, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None,
            out date);
    }

    // Deletes only client_yyyy-MM-dd.log ordinary files older than the 31-day
    // window (today and the previous 30 local dates). Other components' logs,
    // unrelated files, directories and links are never touched.
    internal static int PruneClientLogs(string directory, DateTime today)
    {
        var removed = 0;
        var todayDate = DateOnly.FromDateTime(today);
        var cutoff = todayDate.AddDays(-(RetentionDays - 1));
        IEnumerable<string> entries;
        try
        {
            if (!Directory.Exists(directory))
                return 0;
            entries = Directory.EnumerateFileSystemEntries(directory).ToList();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return 0;
        }

        foreach (var path in entries)
        {
            try
            {
                var name = Path.GetFileName(path);
                if (!TryParseClientLogDate(name, out var date) || date >= cutoff)
                    continue;
                var attributes = File.GetAttributes(path);
                if ((attributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
                    continue;
                if (new FileInfo(path).LinkTarget is not null)
                    continue;
                File.Delete(path);
                removed++;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or
                                               NotSupportedException or ArgumentException)
            {
                // Best effort, same as the native logger: a locked or vanished
                // entry must not block startup or a later write.
            }
        }
        return removed;
    }

    internal static string FormatLine(DateTime now, string level, string source, string message) =>
        $"[{now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture)}] [{level}] [{source}] " +
        SanitizeLine(message);

    internal static string FormatEventMessage(string eventName, params (string Key, string Value)[] fields)
    {
        var builder = new StringBuilder();
        builder.Append("event=").Append(SanitizeToken(eventName));
        foreach (var (key, value) in fields)
        {
            builder.Append(' ').Append(SanitizeToken(key)).Append('=').Append(EscapeField(value));
        }
        return builder.ToString();
    }

    internal static string SanitizeLine(string text)
    {
        if (string.IsNullOrEmpty(text))
            return "";
        var builder = new StringBuilder(text.Length);
        foreach (var ch in text)
            builder.Append(ch is '\r' or '\n' || char.IsControl(ch) ? ' ' : ch);
        return builder.ToString().TrimEnd();
    }

    private static string SanitizeToken(string? value)
    {
        if (string.IsNullOrEmpty(value))
            return "";
        var builder = new StringBuilder(value.Length);
        foreach (var ch in value)
            builder.Append(char.IsLetterOrDigit(ch) || ch is '_' or '-' or '.' ? ch : '_');
        return builder.ToString();
    }

    private static string EscapeField(string? value)
    {
        value ??= "";
        if (value.Length == 0)
            return "\"\"";
        var builder = new StringBuilder(value.Length + 2);
        var quote = false;
        foreach (var ch in value)
        {
            switch (ch)
            {
            case '\\':
                builder.Append("\\\\");
                quote = true;
                break;
            case '"':
                builder.Append("\\\"");
                quote = true;
                break;
            case '\r':
                builder.Append("\\r");
                break;
            case '\n':
                builder.Append("\\n");
                break;
            case '\t':
                builder.Append("\\t");
                break;
            default:
                if (char.IsControl(ch))
                    builder.Append("\\x").Append(((int)ch).ToString("x2", CultureInfo.InvariantCulture));
                else
                {
                    if (char.IsWhiteSpace(ch))
                        quote = true;
                    builder.Append(ch);
                }
                break;
            }
        }
        return quote ? "\"" + builder + "\"" : builder.ToString();
    }
}
