using System.Net;
using System.Security.Cryptography;
using RemoteFlash.App.Services;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class ReleaseUpdatesTests
{
    private const string Releases = "https://github.com/zekexiao/remoteflash/releases";

    [Theory]
    [InlineData("v0.3.10", "0.3.9", true)]
    [InlineData("v0.10.0", "0.9.99", true)]
    [InlineData("v1.0.0", "0.99.99", true)]
    [InlineData("v0.3.0", "0.3.0", false)]
    [InlineData("v0.3.9", "0.3.10", false)]
    [InlineData("v0.4.0-rc.1", "0.3.0", false)]
    [InlineData("v0.04.0", "0.3.0", false)]
    [InlineData("v0.4", "0.3.0", false)]
    [InlineData("0.4.0", "0.3.0", false)]
    public async Task SelectsOnlyNewerStableVersions(string tag, string current, bool expected)
    {
        using var http = new HttpClient(new LatestReleaseHandler(HttpStatusCode.Found, $"{Releases}/tag/{tag}"));
        Assert.Equal(expected, await ReleaseUpdates.CheckAsync(current, windowsX64: false, http, default) is not null);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://example.invalid/zekexiao/remoteflash/releases/tag/v0.4.0")]
    [InlineData("https://github.com/other/remoteflash/releases/tag/v0.4.0")]
    [InlineData(Releases + "/tag/v0.4.0/extra")]
    public async Task IgnoresMissingOrUnrelatedRedirectLocations(string? location)
    {
        using var http = new HttpClient(new LatestReleaseHandler(HttpStatusCode.Found, location));
        Assert.Null(await ReleaseUpdates.CheckAsync("0.3.0", windowsX64: true, http, default));
    }

    [Theory]
    [InlineData(Releases + "/tag/v0.4.0")]
    [InlineData("/zekexiao/remoteflash/releases/tag/v0.4.0")]
    public async Task DerivesExactWindowsInstallerAndChecksumFromTrustedRepository(string location)
    {
        using var http = new HttpClient(new LatestReleaseHandler(HttpStatusCode.Found, location));
        var update = Assert.IsType<AvailableRelease>(
            await ReleaseUpdates.CheckAsync("0.3.0", windowsX64: true, http, default));

        Assert.Equal("https://github.com/zekexiao/remoteflash/releases/download/v0.4.0/remoteflash-0.4.0-setup.exe",
            update.Installer?.AbsoluteUri);
        Assert.Equal(update.Installer?.AbsoluteUri + ".sha256", update.Checksum?.AbsoluteUri);
    }

    [Fact]
    public async Task OffersReleasePageForOtherPlatforms()
    {
        using var http = new HttpClient(new LatestReleaseHandler(HttpStatusCode.Found, $"{Releases}/tag/v0.4.0"));
        var update = Assert.IsType<AvailableRelease>(
            await ReleaseUpdates.CheckAsync("0.3.0", windowsX64: false, http, default));

        Assert.Null(update.Installer);
        Assert.Null(update.Checksum);
        Assert.Equal("https://github.com/zekexiao/remoteflash/releases/tag/v0.4.0", update.Page.AbsoluteUri);
    }

    [Fact]
    public async Task NotFoundMeansNoPublishedRelease()
    {
        using var http = new HttpClient(new LatestReleaseHandler(HttpStatusCode.NotFound, null));
        Assert.Null(await ReleaseUpdates.CheckAsync("0.3.0", windowsX64: false, http, default));
    }

    [Theory]
    [InlineData(HttpStatusCode.OK)]
    [InlineData(HttpStatusCode.ServiceUnavailable)]
    public async Task UnexpectedStatusFailsTheCheck(HttpStatusCode status)
    {
        using var http = new HttpClient(new LatestReleaseHandler(status, $"{Releases}/tag/v0.4.0"));
        var error = await Assert.ThrowsAsync<HttpRequestException>(
            () => ReleaseUpdates.CheckAsync("0.3.0", windowsX64: false, http, default));
        Assert.Equal(status, error.StatusCode);
    }

    [Fact]
    public async Task LaunchLeavesVerifiedInstallerAvailableForSetupToRunIndependently()
    {
        const string filename = "remoteflash-0.4.0-setup.exe";
        var installer = new Uri($"https://example.invalid/{filename}");
        var checksum = new Uri(installer.AbsoluteUri + ".sha256");
        var release = new AvailableRelease(new Version(0, 4, 0), installer, installer, checksum);
        var bytes = new byte[] { 1, 2, 3 };
        using var http = new HttpClient(new DownloadHandler(bytes, checksum, filename));
        string? path = null;
        try
        {
            await ReleaseUpdates.LaunchInstallerAsync(release, http, startInfo => path = startInfo.FileName);
            Assert.NotNull(path);
            Assert.Equal(bytes, File.ReadAllBytes(path));
        }
        finally
        {
            if (path is not null)
                Directory.Delete(Path.GetDirectoryName(path)!, recursive: true);
        }
    }

    private sealed class DownloadHandler(byte[] installer, Uri checksum, string filename) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var digest = Convert.ToHexString(SHA256.HashData(installer));
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = request.RequestUri == checksum
                    ? new StringContent($"{digest}  {filename}")
                    : new ByteArrayContent(installer)
            });
        }
    }

    private sealed class LatestReleaseHandler(HttpStatusCode status, string? location) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            Assert.Equal($"{Releases}/latest", request.RequestUri?.AbsoluteUri);
            var response = new HttpResponseMessage(status);
            if (location is not null)
                response.Headers.Location = new Uri(location, UriKind.RelativeOrAbsolute);
            return Task.FromResult(response);
        }
    }
}
