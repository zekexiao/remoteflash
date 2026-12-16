using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Microsoft.Win32.SafeHandles;
using RemoteFlash.App;
using RemoteFlash.App.Services;

namespace RemoteFlash.Desktop;

// Elevated one-shot viewer for the Windows service's protected diagnostic
// logs. The non-elevated control center only launches this executable through
// UAC; the helper accepts no paths, reads only C:\ProgramData\remoteflash\logs
// files named host_yyyy-MM-dd.log, and shows them in its own read-only window
// instead of launching an external application with administrator rights.
internal static class DiagnosticLogElevationHelper
{
    private const string Switch = "--service-diagnostic-log";
    private const int ExitCompleted = 0;
    private const int ExitNotFound = 2;
    private const int ExitCannotOpen = 3;
    private const int ExitInvalidArguments = 4;
    private const int MaxLogBytes = 2 * 1024 * 1024;

    public static bool TryRun(string[] args)
    {
        if (args.Length == 0 || args[0] != Switch)
            return false;

        Environment.ExitCode = RunViewer(args);
        return true;
    }

    public static async Task<ServiceDiagnosticLogOpenResult> OpenAsync()
    {
        if (!OperatingSystem.IsWindows())
            return ServiceDiagnosticLogOpenResult.Failed;
        try
        {
            using var process = Process.Start(BuildStartInfo());
            if (process is null)
                return ServiceDiagnosticLogOpenResult.Failed;
            await process.WaitForExitAsync().ConfigureAwait(false);
            return process.ExitCode switch
            {
                ExitCompleted => ServiceDiagnosticLogOpenResult.Completed,
                ExitNotFound => ServiceDiagnosticLogOpenResult.NotFound,
                ExitCannotOpen => ServiceDiagnosticLogOpenResult.CannotOpen,
                _ => ServiceDiagnosticLogOpenResult.Failed,
            };
        }
        catch (Win32Exception error) when (error.NativeErrorCode == 1223)
        {
            return ServiceDiagnosticLogOpenResult.Canceled;
        }
        catch (Exception)
        {
            return ServiceDiagnosticLogOpenResult.Failed;
        }
    }

    private static ProcessStartInfo BuildStartInfo()
    {
        var processPath = Environment.ProcessPath;
        var isDotnet = processPath is not null &&
                       string.Equals(Path.GetFileNameWithoutExtension(processPath), "dotnet",
                           StringComparison.OrdinalIgnoreCase);
        var language = AppLocalization.Culture.Name == "zh-Hans" ? "zh-Hans" : "en";
        var helperArguments = $"{Switch} {language}";
        var arguments = isDotnet
            ? $"{Quote(Path.GetFullPath(Environment.GetCommandLineArgs()[0]))} {helperArguments}"
            : helperArguments;

        var start = new ProcessStartInfo
        {
            FileName = processPath ?? throw new InvalidOperationException(Strings.CouldNotDetermineTheProgramPath),
            Arguments = arguments,
            UseShellExecute = true,
            Verb = "runas",
            WindowStyle = ProcessWindowStyle.Normal,
        };
        var systemDirectory = Environment.SystemDirectory;
        if (!string.IsNullOrEmpty(systemDirectory))
            start.WorkingDirectory = systemDirectory;
        return start;
    }

    private static int RunViewer(string[] args)
    {
        if (!TryParseLanguage(args, out var language))
            return ExitInvalidArguments;

        AppLocalization.Configure(language);
        IReadOnlyList<FileInfo> logs;
        try
        {
            ValidateServiceDirectory();
            logs = DiagnosticLogFiles.ListHostLogs(DiagnosticLogFiles.ServiceLogDirectory);
        }
        catch (DirectoryNotFoundException)
        {
            return ExitNotFound;
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException)
        {
            return ExitCannotOpen;
        }
        if (logs.Count == 0)
            return ExitNotFound;

        ServiceLogContent initial;
        try
        {
            initial = ReadServiceLog(logs[0]);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException or InvalidOperationException)
        {
            return ExitCannotOpen;
        }

        try
        {
            var exitCode = AppBuilder.Configure(() => new ServiceLogViewerApplication(logs, initial))
                .UsePlatformDetect()
                .WithInterFont()
                .With(new FontManagerOptions { DefaultFamilyName = "fonts:Inter#Inter" })
                .LogToTrace()
                .StartWithClassicDesktopLifetime([], ShutdownMode.OnMainWindowClose);
            return exitCode == 0 ? ExitCompleted : ExitCannotOpen;
        }
        catch (Exception)
        {
            return ExitCannotOpen;
        }
    }

    private static bool TryParseLanguage(string[] args, out AppLanguage language)
    {
        language = AppLanguage.System;
        if (args.Length == 1)
            return true;
        if (args.Length != 2)
            return false;
        switch (args[1])
        {
        case "en":
            language = AppLanguage.English;
            return true;
        case "zh-Hans":
            language = AppLanguage.SimplifiedChinese;
            return true;
        default:
            return false;
        }
    }

    internal static ServiceLogContent ReadServiceLog(FileInfo file)
    {
        var directory = Path.GetFullPath(DiagnosticLogFiles.ServiceLogDirectory);
        var fullPath = Path.GetFullPath(file.FullName);
        if (!DiagnosticLogFiles.IsHostLogName(file.Name) ||
            !string.Equals(Path.GetDirectoryName(fullPath), directory, StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(fullPath), file.Name, StringComparison.Ordinal))
            throw new UnauthorizedAccessException();

        ValidateServiceDirectory();
        var fileAttributes = File.GetAttributes(fullPath);
        if ((fileAttributes & (FileAttributes.Directory | FileAttributes.ReparsePoint)) != 0)
            throw new UnauthorizedAccessException();

        using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read,
            FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.SequentialScan);
        ValidateOpenedServiceLogPath(stream.SafeFileHandle, fullPath);

        // Bound the read by the length observed after opening: a concurrent
        // writer may keep appending, but the view still shows at most 2 MiB.
        var length = stream.Length;
        var truncated = length > MaxLogBytes;
        if (truncated)
            stream.Seek(length - MaxLogBytes, SeekOrigin.Begin);
        var toRead = (int)Math.Min(length, MaxLogBytes);
        var buffer = new byte[toRead];
        var total = 0;
        while (total < toRead)
        {
            var read = stream.Read(buffer, total, toRead - total);
            if (read == 0)
                break;
            total += read;
        }

        using var memory = new MemoryStream(buffer, 0, total, writable: false);
        using var reader = new StreamReader(memory,
            new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false),
            detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: false);
        return new ServiceLogContent(reader.ReadToEnd(), truncated);
    }

    private static void ValidateOpenedServiceLogPath(SafeFileHandle handle, string expectedPath)
    {
        var capacity = 512u;
        while (true)
        {
            var buffer = new StringBuilder((int)capacity);
            var length = GetFinalPathNameByHandleW(handle, buffer, capacity, 0);
            if (length == 0)
                throw new IOException("Could not resolve the service log path.",
                    new Win32Exception(Marshal.GetLastWin32Error()));
            if (length < capacity)
            {
                var path = buffer.ToString();
                if (path.StartsWith("\\\\?\\UNC\\", StringComparison.OrdinalIgnoreCase))
                    path = "\\\\" + path[8..];
                else if (path.StartsWith("\\\\?\\", StringComparison.Ordinal))
                    path = path[4..];
                if (!string.Equals(path, expectedPath, StringComparison.OrdinalIgnoreCase))
                    throw new UnauthorizedAccessException();
                return;
            }
            capacity = length + 1;
        }
    }

    private static void ValidateServiceDirectory()
    {
        var full = Path.GetFullPath(DiagnosticLogFiles.ServiceLogDirectory);
        if (!string.Equals(full, DiagnosticLogFiles.ServiceLogDirectory, StringComparison.OrdinalIgnoreCase))
            throw new UnauthorizedAccessException();
        var root = Path.GetPathRoot(full);
        if (string.IsNullOrEmpty(root))
            throw new UnauthorizedAccessException();

        // Reject a junction or symlink anywhere in the fixed path instead of
        // letting an elevated read follow it to an unrelated file.
        var current = root;
        foreach (var part in full[root.Length..].Split(
                     [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
                     StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            var attributes = File.GetAttributes(current);
            if ((attributes & FileAttributes.Directory) == 0 || (attributes & FileAttributes.ReparsePoint) != 0)
                throw new UnauthorizedAccessException();
        }
    }

    private static string Quote(string value) => "\"" + value.Replace("\"", "\\\"") + "\"";

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern uint GetFinalPathNameByHandleW(SafeFileHandle file, [Out] StringBuilder path, uint pathLength,
        uint flags);
}

internal sealed record ServiceLogContent(string Text, bool Truncated);
