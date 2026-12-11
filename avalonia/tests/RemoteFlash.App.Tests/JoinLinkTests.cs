using RemoteFlash.App.Services;
using RemoteFlash.Native;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class JoinLinkTests
{
    private const string Token = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFG"; // 43 chars, base64url alphabet

    [Theory]
    [InlineData("https://relay.example.com/join#" + Token, "https://relay.example.com")]
    [InlineData("  https://relay.example.com:8443/join#" + Token + "  ", "https://relay.example.com:8443")]
    [InlineData("https://relay.example.com/join/#" + Token, "https://relay.example.com")]
    [InlineData("http://127.0.0.1:8080/join#" + Token, "http://127.0.0.1:8080")]
    public void RegistrationLinksKeepTheirOriginAndToken(string text, string origin)
    {
        Assert.True(JoinLinkFormat.TryParse(text, out var link, out var error));
        Assert.Equal("", error);
        Assert.Equal(origin, link.Origin);
        Assert.Equal(Token, link.Token);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("https://relay.example.com/join")]
    [InlineData("https://relay.example.com/join#short")]
    [InlineData("https://relay.example.com/connect#" + Token)]
    [InlineData("https://relay.example.com/join?token=" + Token)]
    [InlineData("http://relay.example.com/join#" + Token)]
    [InlineData("https://user@relay.example.com/join#" + Token)]
    [InlineData("relay.example.com/join#" + Token)]
    [InlineData("https://relay.example.com/join#" + Token + "=")]
    public void AnythingElseIsNotARegistrationLink(string text)
    {
        Assert.False(JoinLinkFormat.TryParse(text, out var link, out var error));
        Assert.Equal("", link.Origin);
        Assert.NotEqual("", error);
    }

    [Fact]
    public void EnterpriseServersAreJoinedWithALinkNotWithARelayString()
    {
        Assert.False(RelayLinkFormat.TryParse("remoteflash://enterprise?host=relay.example.com", out _, out var error));
        Assert.Equal(Strings.EnterpriseRequiresRegistrationLink, error);
        Assert.Equal("", RelayLinkFormat.Format(new ServerProfile(ServerMode.Enterprise, "relay.example.com:47810")));
        // Relay and legacy deployments keep their pasteable strings.
        Assert.Equal("remoteflash://forward?host=relay.example.com&port=47810",
            RelayLinkFormat.Format(new ServerProfile(ServerMode.Forward, "relay.example.com:47810")));
    }

    [Fact]
    public void TheControlPolicyDefaultsToAllowedForComputersThatNeverJoined()
    {
        // Devices enrolled before registration links existed keep working; the
        // server reports the same default for them.
        Assert.True(new ControlSettings().ServerAllowControl);
        var context = ControlSettingsJsonContext.Default.ControlSettings;
        Assert.True(System.Text.Json.JsonSerializer.Deserialize("{}", context)!.ServerAllowControl);
    }
}
