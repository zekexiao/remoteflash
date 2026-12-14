using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.RegularExpressions;

namespace RemoteFlash.App.Services;

internal sealed record AvailableRelease(Version Version, Uri Page, Uri? Installer, Uri? Checksum);

internal static class ReleaseUpdates
{
    private const string Repository = "https://github.com/zekexiao/remoteflash/releases";
    private const string TagPrefix = Repository + "/tag/";
    private static readonly Uri Latest = new(Repository + "/latest");

    private static HttpClient CreateClient(HttpProxyOptions proxy, bool allowAutoRedirect = true)
    {
        var handler = proxy.CreateHandler();
        handler.AllowAutoRedirect = allowAutoRedirect;
        var http = new HttpClient(handler) { MaxResponseContentBufferSize = 1024 * 1024 };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("remoteflash");
        return http;
    }

    private static AvailableRelease? Select(Uri? location, string currentVersion, bool windowsX64)
    {
        if (location is null || !Uri.TryCreate(Latest, location, out var page) ||
            !page.AbsoluteUri.StartsWith(TagPrefix + "v", StringComparison.Ordinal))
            return null;

        var tag = page.AbsoluteUri[TagPrefix.Length..];
        if (!TryParseVersion(tag[1..], out var version) ||
            !TryParseVersion(currentVersion, out var current) || version <= current)
            return null;

        if (windowsX64)
        {
            var name = $"remoteflash-{version}-setup.exe";
            return new AvailableRelease(version, page, new Uri($"{Repository}/download/{tag}/{name}"),
                new Uri($"{Repository}/download/{tag}/{name}.sha256"));
        }
        return new AvailableRelease(version, page, null, null);
    }

    private static bool TryParseVersion(string text, out Version version)
    {
        if (Regex.IsMatch(text, @"\A(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\.(?:0|[1-9][0-9]*)\z") &&
            Version.TryParse(text, out var parsed))
        {
            version = parsed;
            return true;
        }
        version = new Version(0, 0, 0);
        return false;
    }

    internal static async Task<AvailableRelease?> CheckAsync(string currentVersion, bool windowsX64, HttpProxyOptions proxy,
        CancellationToken cancellation)
    {
        using var http = CreateClient(proxy, allowAutoRedirect: false);
        return await CheckAsync(currentVersion, windowsX64, http, cancellation).ConfigureAwait(false);
    }

    internal static async Task<AvailableRelease?> CheckAsync(string currentVersion, bool windowsX64, HttpClient http,
        CancellationToken cancellation)
    {
        using var response = await http.GetAsync(Latest, HttpCompletionOption.ResponseHeadersRead, cancellation)
            .ConfigureAwait(false);
        if (response.StatusCode == HttpStatusCode.NotFound)
            return null;
        if (response.StatusCode != HttpStatusCode.Found)
            throw new HttpRequestException("Expected a redirect from the latest release URL.", null, response.StatusCode);

        return Select(response.Headers.Location, currentVersion, windowsX64);
    }

    internal static async Task LaunchInstallerAsync(AvailableRelease update, HttpProxyOptions proxy)
    {
        using var http = CreateClient(proxy);
        await LaunchInstallerAsync(update, http, startInfo =>
        {
            using var setup = Process.Start(startInfo) ?? throw new InvalidOperationException();
        }).ConfigureAwait(false);
    }

    internal static async Task LaunchInstallerAsync(AvailableRelease update, HttpClient http,
        Action<ProcessStartInfo> launch)
    {
        if (update.Installer is null || update.Checksum is null)
            throw new InvalidOperationException();

        using var timeout = new CancellationTokenSource(TimeSpan.FromMinutes(10));
        var cancellation = timeout.Token;
        var checksum = await http.GetStringAsync(update.Checksum, cancellation).ConfigureAwait(false);
        var filename = Path.GetFileName(update.Installer.AbsolutePath);
        var checksumPattern = $@"\A([0-9a-fA-F]{{64}})  {Regex.Escape(filename)}\s*\z";
        var match = Regex.Match(checksum, checksumPattern, RegexOptions.CultureInvariant);
        if (!match.Success)
            throw new InvalidDataException();

        var directory = Directory.CreateTempSubdirectory("remoteflash-update-");
        var path = Path.Combine(directory.FullName, filename);
        try
        {
            using var response = await http.GetAsync(update.Installer, HttpCompletionOption.ResponseHeadersRead,
                cancellation).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            await using (var output = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None,
                             bufferSize: 81920, useAsync: true))
                await response.Content.CopyToAsync(output, cancellation).ConfigureAwait(false);

            byte[] actual;
            await using (var installer = File.OpenRead(path))
                actual = await SHA256.HashDataAsync(installer, cancellation).ConfigureAwait(false);
            if (!actual.AsSpan().SequenceEqual(Convert.FromHexString(match.Groups[1].Value)))
                throw new InvalidDataException();

            launch(new ProcessStartInfo(path)
            {
                UseShellExecute = true,
                WorkingDirectory = directory.FullName
            });
        }
        catch
        {
            try { directory.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }
}
