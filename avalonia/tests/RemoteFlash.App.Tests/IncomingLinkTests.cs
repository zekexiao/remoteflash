using QRCoder;
using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;
using RemoteFlash.Native;
using Xunit;

namespace RemoteFlash.App.Tests;

// These tests override process-wide state environment variables.
[CollectionDefinition(nameof(IncomingLinkTests), DisableParallelization = true)]
[Collection(nameof(IncomingLinkTests))]
public sealed class IncomingLinkTests
{
    private const string Token = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFG";

    [Fact]
    public void QrCodeScannerDecodesGeneratedPng()
    {
        const string link = "remoteflash://connect?mode=forward&relay=relay.example.com%3A47811&device_id=123456789&port=47811";
        using var generator = new QRCodeGenerator();
        using var data = generator.CreateQrCode(link, QRCodeGenerator.ECCLevel.M);
        byte[] png = new PngByteQRCode(data).GetGraphic(8);
        Assert.Equal(link, QrCodeScanner.Decode(png));
        Assert.Null(QrCodeScanner.Decode([1, 2, 3, 4]));
    }

    [Fact]
    public void UriSchemeContentFormatsDesktopRegistrationAndMimeOverride()
    {
        string command = UriSchemeContent.WindowsCommand(@"C:\Program Files\remoteflash\remoteflash.exe");
        Assert.Equal("\"C:\\Program Files\\remoteflash\\remoteflash.exe\" \"%1\"", command);
        string desktop = UriSchemeContent.LinuxDesktopEntry("/opt/remoteflash/remoteflash");
        Assert.Contains("Exec=\"/opt/remoteflash/remoteflash\" %u", desktop);
        Assert.Contains("MimeType=x-scheme-handler/remoteflash;", desktop);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            string mimeapps = Path.Combine(directory.FullName, "mimeapps.list");
            File.WriteAllText(mimeapps, "[Default Applications]\nx-scheme-handler/other=other.desktop;\n[Added Associations]\nimage/png=viewer.desktop;\n");
            UriSchemeContent.EnsureMimeDefault(mimeapps);
            UriSchemeContent.EnsureMimeDefault(mimeapps);
            string[] lines = File.ReadAllLines(mimeapps);
            Assert.Single(lines, line => line == "x-scheme-handler/remoteflash=remoteflash.desktop;");
            Assert.Contains("x-scheme-handler/other=other.desktop;", lines);
            Assert.Contains("image/png=viewer.desktop;", lines);
            // A fresh file gets the Default Applications section.
            string fresh = Path.Combine(directory.FullName, "fresh.list");
            UriSchemeContent.EnsureMimeDefault(fresh);
            Assert.Contains("x-scheme-handler/remoteflash=remoteflash.desktop;", File.ReadAllLines(fresh));
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public void ShareLinksNeverCarryTheAccessPasswordAndRejectPasswordFields()
    {
        var link = new ShareLink(ServerMode.Forward, "", 47811, "123456789", "relay.example.com:47811").Format();
        Assert.DoesNotContain("password", link, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain("key=", link, StringComparison.OrdinalIgnoreCase);
        var current = new ServerProfile(ServerMode.Forward, "relay.example.com:47811");
        Assert.NotNull(ShareLink.Parse(link, current));
        foreach (string forbidden in new[] { "password", "key", "access_key", "relay_key", "pass", "pwd", "token" })
        {
            string tampered = link + "&" + forbidden + "=secret-value";
            Assert.Null(ShareLink.Parse(tampered, current));
        }
    }

    [Fact]
    public async Task IncomingLinkDistinguishesEnterpriseRegistrationAndOrdinaryShare()
    {
        var directory = Directory.CreateTempSubdirectory();
        var previousState = Environment.GetEnvironmentVariable("REMOTEFLASH_STATE_DIR");
        var previousHost = Environment.GetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA");
        try
        {
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", directory.FullName);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", directory.FullName);
            var settings = new ControlSettings
            {
                AutomaticUpdateChecks = false,
                ServerProfile = new ServerProfile(ServerMode.DirectIp, ""),
            };
            using var app = new MainViewModel(settings);
            string join = "https://relay.example.com/join#" + Token;
            Assert.Equal(IncomingLinkKind.EnterpriseJoin, IncomingLink.Classify(join));
            Assert.True(app.ApplyIncomingLink(join));
            Assert.Equal(ServerMode.Enterprise, app.Preferences.ConnectionMode);
            Assert.Equal(join, app.Preferences.JoinLinkInput);
            Assert.Equal(Strings.RegistrationLinkReady, app.Preferences.JoinStatus);
            Assert.Equal(2, app.SelectedTabIndex);
            Assert.Empty(app.Sessions);

            string share = new ShareLink(ServerMode.DirectIp, "192.0.2.10", 47800, "", "").Format();
            Assert.Equal(IncomingLinkKind.Share, IncomingLink.Classify(share));
            app.Preferences.ConnectionMode = ServerMode.DirectIp;
            Assert.True(app.ApplyIncomingLink(share));
            Assert.Equal("192.0.2.10:47800", app.QuickAddress);
            // Applying a link only prefills the sheet; it never starts a connection.
            Assert.Empty(app.Sessions);
            Assert.Equal(IncomingLinkKind.None, IncomingLink.Classify("https://example.com/not-a-join"));
            Assert.False(app.ApplyIncomingLink("not a link"));
        }
        finally
        {
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", previousState);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", previousHost);
            directory.Delete(recursive: true);
        }
    }
}
