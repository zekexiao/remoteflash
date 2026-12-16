using System.Globalization;

namespace RemoteFlash.App.Services;

// Shared rules for host diagnostic logs. The Windows service keeps its state
// and logs in a machine-wide directory protected by a SYSTEM/Administrators
// DACL, so the elevated log viewer may only look at this fixed directory and
// files with the host's existing dated name.
public static class DiagnosticLogFiles
{
    public const string ServiceLogDirectory = @"C:\ProgramData\remoteflash\logs";

    public static bool IsHostLogName(string name)
    {
        const string prefix = "host_";
        const string suffix = ".log";
        if (name.Length != prefix.Length + "yyyy-MM-dd".Length + suffix.Length ||
            !name.StartsWith(prefix, StringComparison.Ordinal) ||
            !name.EndsWith(suffix, StringComparison.Ordinal))
            return false;
        return DateOnly.TryParseExact(name.AsSpan(prefix.Length, "yyyy-MM-dd".Length), "yyyy-MM-dd",
            CultureInfo.InvariantCulture, DateTimeStyles.None, out _);
    }

    // Enumerates valid host log files newest first. DirectoryNotFound returns
    // an empty list; UnauthorizedAccessException and other I/O failures are
    // left to the caller so it can tell access denial from a missing log.
    public static IReadOnlyList<FileInfo> ListHostLogs(string directory)
    {
        try
        {
            return new DirectoryInfo(directory).EnumerateFiles("host_*.log")
                .Where(file => IsHostLogName(file.Name))
                .OrderByDescending(file => file.Name, StringComparer.Ordinal)
                .ToList();
        }
        catch (DirectoryNotFoundException)
        {
            return [];
        }
    }

    public static FileInfo? FindLatestHostLog(string directory)
    {
        var logs = ListHostLogs(directory);
        return logs.Count == 0 ? null : logs[0];
    }
}
