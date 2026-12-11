using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;
using RemoteFlash.Native;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class ForwardProfileTests
{
    [Theory]
    [InlineData(ServerMode.Enterprise, "", "deployment", false)]
    [InlineData(ServerMode.Enterprise, "", "", false)]
    [InlineData(ServerMode.Enterprise, "deployment", "deployment", true)]
    [InlineData(ServerMode.Enterprise, "deployment", "other", false)]
    [InlineData(ServerMode.Forward, "", "", false)]
    [InlineData(ServerMode.DirectIp, "", "", false)]
    public void RefreshRequiresTheEnrollmentToMatchTheSelectedServer(
        ServerMode mode, string enrolled, string current, bool matches)
    {
        Assert.Equal(matches, SettingsViewModel.EnrollmentMatchesServer(mode, enrolled, current));
    }

    [Fact]
    public void MigratedEnterpriseEnrollmentCanBeClearedLocallyButCannotSendARefreshToken()
    {
        const ServerMode mode = ServerMode.Enterprise;
        Assert.False(SettingsViewModel.EnrollmentMatchesServer(mode, "", "current"));
        Assert.Equal(SettingsViewModel.EnrollmentUnlink.MigratedLocalOnly,
            SettingsViewModel.GetEnrollmentUnlink(true, mode, "", "current"));
        Assert.Equal(SettingsViewModel.EnrollmentUnlink.Mismatch,
            SettingsViewModel.GetEnrollmentUnlink(true, mode, "old", "current"));
        Assert.Equal(SettingsViewModel.EnrollmentUnlink.ServerAndLocal,
            SettingsViewModel.GetEnrollmentUnlink(true, mode, "current", "current"));
    }

    [Fact]
    public void TheDefaultIsDirectAndARelayAddressIsTheRelayService()
    {
        Assert.Equal(ServerMode.DirectIp, new ControlSettings().EffectiveServer.Mode);
        Assert.Equal(ServerMode.Forward, new ControlSettings { RelayAddress = "example.com:47811" }.EffectiveServer.Mode);
        Assert.True(RelayLinkFormat.TryParse("example.com:47811#access-key", out var link, out _));
        Assert.Equal(ServerMode.Forward, link.Mode);
    }

    [Fact]
    public void TheMasterNoLongerAcceptsItsOwnRelayConnectionString()
    {
        // The master is enterprise-only now: its old access-key relay string
        // is not a way in any more.
        Assert.False(RelayLinkFormat.TryParse("remoteflash://master?host=example.com&key=imported",
            out _, out var error));
        Assert.NotEqual("", error);
        Assert.False(RelayLinkFormat.TryParse("remoteflash://enterprise?host=example.com", out _, out _));
    }

    [Fact]
    public void TypedLinksUseTheirOwnDefaultPortAndNeverExportSecrets()
    {
        Assert.True(RelayLinkFormat.TryParse("remoteflash://forward?host=EXAMPLE.com.&key=imported", out var link, out _));
        Assert.Equal("imported", link.Key);
        var server = new ServerProfile(link.Mode, link.Address);
        Assert.Equal(ServerMode.Forward, server.Mode);
        Assert.Equal("example.com:47811", server.Endpoint);
        Assert.Equal("", server.AccountServer);
        Assert.Equal("remoteflash://forward?host=example.com&port=47811", RelayLinkFormat.Format(server));
    }

    [Fact]
    public void ProfilesAreScopedByCanonicalForwardEndpointAndVerifiedEnterpriseId()
    {
        var forward = new ServerProfile(ServerMode.Forward, "EXAMPLE.com.:47811");
        var elsewhere = forward with { Address = "example.com:47812" };
        Assert.Equal("forward:example.com:47811#123456789", forward.PasswordScope("123456789", ""));
        Assert.NotEqual(forward.CredentialScope, elsewhere.CredentialScope);
        var enterprise = new ServerProfile(ServerMode.Enterprise, "example.com", "https://accounts.example.com:8443");
        Assert.Equal("https://accounts.example.com:8443", enterprise.AccountServer);
        Assert.Equal("", (enterprise with { AccountOrigin = "http://accounts.example.com" }).AccountServer);
        Assert.Equal("", enterprise.PasswordScope("123456789", ""));
        Assert.NotEqual(enterprise.PasswordScope("123456789", "deployment-a"),
                        enterprise.PasswordScope("123456789", "deployment-b"));
    }

    [Fact]
    public void OnlyAnEnterpriseDeploymentHasAnAccountServer()
    {
        Assert.Equal("", new ServerProfile(ServerMode.Forward, "example.com:47811").AccountServer);
        Assert.Equal("", new ServerProfile(ServerMode.DirectIp, "example.com").AccountServer);
    }

    [Theory]
    [InlineData(ServerMode.Enterprise, "relay.example:47810", "org-a", "relay.example:47810", "org-b", false)]
    [InlineData(ServerMode.Enterprise, "relay.example:47810", "org-a", "other.example:47810", "org-a", true)]
    [InlineData(ServerMode.Enterprise, "relay.example:47810", "", "relay.example:47810", "", false)]
    [InlineData(ServerMode.Forward, "EXAMPLE.com.:47811", "", "example.com:47811", "", true)]
    [InlineData(ServerMode.Forward, "example.com:47811", "", "example.com:47812", "", false)]
    public void SameDeviceIdOnlyMatchesInsideTheSameDeployment(ServerMode mode, string address, string deployment,
        string nextAddress, string nextDeployment, bool matches)
    {
        const string id = "123456789";
        var profile = new ConnectionProfile { DeviceId = id, ServerMode = mode, DeploymentId = deployment, Relay = address };
        var currentScope = new ServerProfile(mode, nextAddress).DeviceScope(nextDeployment);
        Assert.Equal(matches, DevicesViewModel.MatchesScopedDevice(id, DevicesViewModel.DeviceScope(profile), id, currentScope));
    }

    [Theory]
    [InlineData("forward", "example.com:49000", ServerMode.Forward)]
    [InlineData("enterprise", "example.com:47810", ServerMode.Enterprise)]
    public void NewShareLinksCarryTheModeEvenOnAnUnexpectedPort(string mode, string relay, ServerMode expected)
    {
        var share = new ShareLink(expected, "", 47800, "123456789", relay);
        var encoded = share.Format();
        Assert.Contains("mode=" + mode, encoded);
        // An enterprise link only resolves on a computer that already joined
        // that deployment.
        var current = expected == ServerMode.Enterprise
            ? new ServerProfile(ServerMode.Enterprise, relay)
            : new ServerProfile(ServerMode.DirectIp, "");
        Assert.Equal(share, ShareLink.Parse(encoded, current));
    }

    [Theory]
    [InlineData("relay.example:47811")]
    [InlineData("relay.example:47810")]
    [InlineData("relay.example:49000")]
    public void UntypedRelayShareLinksAreNotImportedAsDirectIp(string relay)
    {
        var share = ShareLink.Parse("remoteflash://connect?device_id=123456789&relay=" + relay,
            new(ServerMode.DirectIp, ""));
        Assert.NotNull(share);
        Assert.Equal(ServerMode.Forward, share.Mode);
        Assert.Equal("123456789", share.DeviceId);
    }

    [Fact]
    public void ALegacyShareLinkBecomesADirectConnection()
    {
        // The deployment a legacy link names is gone. A link that carries an
        // address still connects directly to it.
        var share = ShareLink.Parse("remoteflash://connect?mode=legacy&host=192.0.2.5&port=47900",
            new(ServerMode.DirectIp, ""));
        Assert.NotNull(share);
        Assert.Equal(ServerMode.DirectIp, share.Mode);
        Assert.Equal("192.0.2.5", share.Host);
        Assert.Equal(47900, share.Port);
    }

    [Fact]
    public void ALegacyShareLinkThatOnlyNamesARelayIsRejected()
    {
        Assert.Null(ShareLink.Parse("remoteflash://connect?mode=legacy&relay=relay.example:47810&device_id=123456789",
            new(ServerMode.DirectIp, "")));
    }

    [Theory]
    [InlineData("mode=forward&relay=relay.example:47810&device_id=123456789")]
    [InlineData("mode=direct-ip&relay=relay.example:47810&device_id=123456789")]
    [InlineData("relay=other.example:47810&device_id=123456789")]
    public void ShareLinksCannotDowngradeOrSilentlyReplaceAnEnterpriseProfile(string query)
    {
        var profile = new ServerProfile(ServerMode.Enterprise, "relay.example");
        Assert.Null(ShareLink.Parse("remoteflash://connect?" + query, profile));
        var own = ShareLink.Parse("remoteflash://connect?relay=relay.example:47810&device_id=123456789",
            profile);
        Assert.Equal(ServerMode.Enterprise, own!.Mode);
    }

    [Theory]
    [InlineData(ServerMode.DirectIp, "")]
    [InlineData(ServerMode.Forward, "mode=direct-ip&")]
    [InlineData(ServerMode.Enterprise, "")]
    [InlineData(ServerMode.Enterprise, "mode=direct-ip&")]
    public void DirectShareLinksPrefillTheirAddressWithOrWithoutAServer(ServerMode mode, string query)
    {
        var profile = new ServerProfile(mode, "relay.example");
        var share = ShareLink.Parse("remoteflash://connect?" + query + "host=192.0.2.5&port=47900", profile);
        Assert.Equal(new ShareLink(ServerMode.DirectIp, "192.0.2.5", 47900, "", ""), share);
    }

    [Fact]
    public void EnterpriseShareLinkRoundTripsASeparateAccountOrigin()
    {
        var share = new ShareLink(ServerMode.Enterprise, "", 47800, "123456789", "relay.example:47810",
            "https://accounts.example:8443");
        var encoded = share.Format();
        Assert.Contains("account_origin=https%3A%2F%2Faccounts.example%3A8443", encoded);
        var parsed = ShareLink.Parse(encoded,
            new(ServerMode.Enterprise, "relay.example:47810", "https://accounts.example:8443"));
        Assert.Equal(share, parsed);
        Assert.Equal(share.AccountOrigin, new ServerProfile(parsed!.Mode, parsed.Relay, parsed.AccountOrigin).AccountServer);
    }

    [Fact]
    public void EnterpriseShareLinksCannotMoveAComputerOntoAServerItHasNotJoined()
    {
        const string link = "remoteflash://connect?mode=enterprise&relay=relay.example&device_id=123456789";
        Assert.Null(ShareLink.Parse(link, new(ServerMode.DirectIp, "")));
        Assert.Null(ShareLink.Parse(link + "&account_origin=" + Uri.EscapeDataString("https://accounts.example:8443"),
            new(ServerMode.Forward, "relay.example")));
        Assert.NotNull(ShareLink.Parse(link, new(ServerMode.Enterprise, "relay.example")));
    }

    [Theory]
    [InlineData("enterprise", "http://accounts.example")]
    [InlineData("enterprise", "https://user@accounts.example")]
    [InlineData("enterprise", "https://accounts.example/login")]
    [InlineData("enterprise", "https://accounts.example/?next=login")]
    [InlineData("forward", "https://accounts.example")]
    public void ShareLinkAcceptsOnlyAnHttpsOriginForEnterprise(string mode, string origin)
    {
        var link = $"remoteflash://connect?mode={mode}&relay=relay.example&account_origin={Uri.EscapeDataString(origin)}";
        Assert.Null(ShareLink.Parse(link, new(ServerMode.DirectIp, "")));
    }

    [Fact]
    public void ShareLinkCannotReplaceAnAlreadyConfiguredEnterpriseAccountOrigin()
    {
        var current = new ServerProfile(ServerMode.Enterprise, "relay.example", "https://accounts.example");
        const string link = "remoteflash://connect?mode=enterprise&relay=relay.example";
        Assert.NotNull(ShareLink.Parse(link, current));
        Assert.NotNull(ShareLink.Parse(link + "&account_origin=https%3A%2F%2Faccounts.example%2F", current));
        Assert.Null(ShareLink.Parse(link + "&account_origin=https%3A%2F%2Fother.example", current));
    }
}
