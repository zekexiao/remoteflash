using System.Diagnostics;
using System.Runtime.InteropServices;
using Avalonia.Threading;

namespace RemoteFlash.Desktop;

internal static class SleepInhibitor
{
    private static Process? _helper;

    [DllImport("kernel32.dll")]
    private static extern uint SetThreadExecutionState(uint flags);

    private static bool IsGnomeSession()
    {
        var desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP");
        if (!string.IsNullOrWhiteSpace(desktop))
            return desktop.Split(':', StringSplitOptions.TrimEntries).Contains("GNOME", StringComparer.OrdinalIgnoreCase);

        var session = Environment.GetEnvironmentVariable("XDG_SESSION_DESKTOP");
        if (string.IsNullOrWhiteSpace(session))
            session = Environment.GetEnvironmentVariable("DESKTOP_SESSION");
        return session?.ToLowerInvariant() is "gnome" or "gnome-classic" or "gnome-xorg" or "ubuntu" or "ubuntu-xorg";
    }

    public static void Set(bool enabled, Action failed)
    {
        // Windows records the request on the calling thread, including its reset.
        Dispatcher.UIThread.VerifyAccess();
        if (OperatingSystem.IsWindows())
        {
            const uint continuous = 0x80000000, systemRequired = 1;
            if (SetThreadExecutionState(enabled ? continuous | systemRequired : continuous) == 0)
                failed();
            return;
        }

        if (!enabled)
        {
            if (_helper is not { } current)
                return;
            if (OperatingSystem.IsLinux())
                current.StandardInput.Close();
            else if (!current.HasExited)
                current.Kill();
            _helper = null;
            current.Dispose();
            return;
        }
        if (_helper != null)
            return;

        // A pipe EOF (Linux) or watched PID (macOS) also releases the request
        // if the app terminates without running its normal shutdown handlers.
        ProcessStartInfo start;
        // GNOME can bypass a logind sleep lock held by the same user.
        if (OperatingSystem.IsLinux() && IsGnomeSession())
            start = new ProcessStartInfo("/usr/bin/gnome-session-inhibit")
            {
                ArgumentList = { "--inhibit", "suspend", "--app-id", "remoteflash",
                    "--reason", "Keep this device available for remote connections", "/bin/cat" },
                RedirectStandardInput = true
            };
        else if (OperatingSystem.IsLinux())
            start = new ProcessStartInfo("/usr/bin/systemd-inhibit")
            {
                ArgumentList = { "--what=sleep", "--mode=block", "--who=remoteflash",
                    "--why=Keep this device available for remote connections", "/bin/cat" },
                RedirectStandardInput = true
            };
        else if (OperatingSystem.IsMacOS())
            start = new ProcessStartInfo("/usr/bin/caffeinate", $"-i -w {Environment.ProcessId}");
        else
            throw new PlatformNotSupportedException();

        var helper = new Process { StartInfo = start, EnableRaisingEvents = true };
        helper.Exited += (_, _) => Dispatcher.UIThread.Post(() =>
        {
            if (_helper != helper)
                return;
            _helper = null;
            helper.Dispose();
            failed();
        });
        try
        {
            if (!helper.Start())
                throw new InvalidOperationException();
            _helper = helper;
        }
        catch
        {
            helper.Dispose();
            throw;
        }
    }
}
