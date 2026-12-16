using System.Runtime.Versioning;
using Microsoft.Win32;
using RemoteFlash.App.Services;

namespace RemoteFlash.Desktop;

/// <summary>
/// Registers the remoteflash:// URI protocol for the current user.
///   Windows: HKCU\Software\Classes\remoteflash
///   Linux:   ~/.local/share/applications/remoteflash.desktop + mimeapps.list
///   macOS:   the app bundle Info.plist declares CFBundleURLTypes; a loose
///            executable outside a bundle has no LaunchServices registration.
/// Errors are best-effort: an unwritable registry/profile must not prevent
/// the client from starting.
/// </summary>
public static class UriSchemeRegistration
{
    public static void EnsureRegistered(string? executable = null)
    {
        executable ??= Environment.ProcessPath;
        if (string.IsNullOrEmpty(executable))
            return;
        try
        {
            if (OperatingSystem.IsWindows())
                RegisterWindows(executable);
            else if (OperatingSystem.IsLinux())
                RegisterLinux(executable);
        }
        catch (Exception error) when (error is UnauthorizedAccessException or IOException
                                          or System.Security.SecurityException or PlatformNotSupportedException)
        {
        }
    }

    [SupportedOSPlatform("windows")]
    private static void RegisterWindows(string executable)
    {
        using var key = Registry.CurrentUser.CreateSubKey(@"Software\Classes\remoteflash");
        if (key is null)
            return;
        string command = UriSchemeContent.WindowsCommand(executable);
        if (key.GetValue(null) as string != "URL:remoteflash Protocol")
            key.SetValue(null, "URL:remoteflash Protocol");
        if (key.GetValue("URL Protocol") as string != "")
            key.SetValue("URL Protocol", "");
        using var icon = key.CreateSubKey("DefaultIcon");
        icon?.SetValue(null, $"\"{executable}\",0");
        using var open = key.CreateSubKey(@"shell\open\command");
        open?.SetValue(null, command);
    }

    private static void RegisterLinux(string executable)
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string dataHome = Environment.GetEnvironmentVariable("XDG_DATA_HOME") is { Length: > 0 } custom
            ? custom
            : Path.Combine(home, ".local", "share");
        string applications = Path.Combine(dataHome, "applications");
        Directory.CreateDirectory(applications);
        string desktop = Path.Combine(applications, "remoteflash.desktop");
        string entry = UriSchemeContent.LinuxDesktopEntry(executable) + Environment.NewLine;
        if (!File.Exists(desktop) || File.ReadAllText(desktop) != entry)
            File.WriteAllText(desktop, entry);
        if (OperatingSystem.IsLinux())
        {
            try
            {
                File.SetUnixFileMode(desktop, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.GroupRead |
                                               UnixFileMode.OtherRead);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException)
            {
            }
        }
        UriSchemeContent.EnsureMimeDefault(Path.Combine(applications, "mimeapps.list"));
    }
}
