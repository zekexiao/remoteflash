namespace RemoteFlash.App.Services;

/// <summary>
/// Platform registration payloads for the remoteflash:// URI scheme. Pure
/// formatting/file helpers are shared with tests; the desktop head writes the
/// Windows registry key and the Linux desktop/mimeapps files.
/// </summary>
public static class UriSchemeContent
{
    public const string Scheme = "remoteflash";
    public const string Mime = "x-scheme-handler/remoteflash";

    public static string WindowsCommand(string executable) =>
        $"\"{executable}\" \"%1\"";

    public static string LinuxDesktopEntry(string executable) =>
        $"""
        [Desktop Entry]
        Type=Application
        Name=remoteflash
        Comment=Remote desktop client
        Exec="{EscapeExec(executable)}" %u
        Terminal=false
        Categories=Network;
        MimeType=x-scheme-handler/remoteflash;
        """;

    private static string EscapeExec(string executable) =>
        executable.Replace("\\", "\\\\").Replace("\"", "\\\"");

    public static void EnsureMimeDefault(string path, string desktop = "remoteflash.desktop")
    {
        var lines = File.Exists(path) ? File.ReadAllLines(path).ToList() : [];
        string wanted = $"{Mime}={desktop};";
        int defaultStart = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            string line = lines[i].Trim();
            if (line == "[Default Applications]")
            {
                defaultStart = i;
                break;
            }
        }
        if (defaultStart >= 0)
        {
            for (int i = defaultStart + 1; i < lines.Count && !lines[i].TrimStart().StartsWith('['); i++)
            {
                if (lines[i].StartsWith(Mime + "=", StringComparison.Ordinal))
                {
                    if (lines[i] == wanted) return;
                    lines[i] = wanted;
                    File.WriteAllLines(path, lines);
                    return;
                }
            }
            lines.Insert(defaultStart + 1, wanted);
        }
        else
        {
            if (lines.Count > 0 && lines[^1].Trim().Length > 0)
                lines.Add("");
            lines.Add("[Default Applications]");
            lines.Add(wanted);
        }
        File.WriteAllLines(path, lines);
    }
}
