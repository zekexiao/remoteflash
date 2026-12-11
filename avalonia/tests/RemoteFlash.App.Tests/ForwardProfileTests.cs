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
    [InlineData(ServerMode.Legacy, "", "", true)]
    [InlineData(ServerMode.Legacy, "deployment", "", false)]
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

    [Theory]
    [InlineData(ServerMode.Legacy, true)]
    [InlineData(ServerMode.Enterprise, false)]
    public void AccountDeviceEmailShareIsLegacyOnly(ServerMode mode, bool canShare)
    {
        var device = new DeviceEntry
        {
            Account = new AccountDevice("123456789", "Host", true, "control", null),
            ServerMode = mode,
        };
        Assert.Equal(canShare, device.CanShare);
    }

    [Fact]
    public void DefaultIsDirectAndConfiguredLegacyDoesNotBecomeForwardByPort()
    {
        Assert.Equal(ServerMode.DirectIp, new ControlSettings().EffectiveServer.Mode);
        Assert.Equal(ServerMode.Legacy, new ControlSettings { RelayAddress = "example.com:47811" }.EffectiveServer.Mode);
        Assert.True(RelayLinkFormat.TryParse("example.com:47811#legacy-key", out var link, out _));
        Assert.Equal(ServerMode.Legacy, link.Mode);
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
        Assert.False(RelayLinkFormat.TryParse("remoteflash://enterprise?host=example.com&key=invalid", out _, out _));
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

    [Theory]
    [InlineData(ServerMode.Enterprise, "relay.example:47810", "org-a", "relay.example:47810", "org-b", false)]
    [InlineData(ServerMode.Enterprise, "relay.example:47810", "org-a", "other.example:47810", "org-a", true)]
    [InlineData(ServerMode.Enterprise, "relay.example:47810", "", "relay.example:47810", "", false)]
    [InlineData(ServerMode.Forward, "EXAMPLE.com.:47811", "", "example.com:47811", "", true)]
    [InlineData(ServerMode.Forward, "example.com:47811", "", "example.com:47812", "", false)]
    [InlineData(ServerMode.Legacy, "example.com:47810", "", "example.net:47810", "", false)]
    public void SameDeviceIdOnlyMatchesInsideTheSameDeployment(ServerMode mode, string address, string deployment,
        string nextAddress, string nextDeployment, bool matches)
    {
        const string id = "123456789";
        var profile = new ConnectionProfile { DeviceId = id, ServerMode = mode, DeploymentId = deployment, Relay = address };
        var currentScope = new ServerProfile(mode, nextAddress).DeviceScope(nextDeployment);
        Assert.Equal(matches, DevicesViewModel.MatchesScopedDevice(id, DevicesViewModel.DeviceScope(profile), id, currentScope));
    }

    [Fact]
    public void OnlyLegacyProfilesAdoptUnscopedSavedRecords()
    {
        Assert.Equal("legacy:example.com:47810", DevicesViewModel.LegacyDeviceScope(new(ServerMode.Legacy, "example.com")));
        Assert.Empty(DevicesViewModel.LegacyDeviceScope(new(ServerMode.Forward, "example.com")));
        Assert.Empty(DevicesViewModel.LegacyDeviceScope(new(ServerMode.Enterprise, "example.com")));
    }

    [Theory]
    [InlineData("forward", "example.com:49000", ServerMode.Forward)]
    [InlineData("legacy", "example.com:47811", ServerMode.Legacy)]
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
        Assert.Equal(share, ShareLink.Parse(encoded, current, _ => false));
    }

    [Theory]
    [InlineData("relay.example:47811", false, ServerMode.Forward)]
    [InlineData("relay.example:47810", false, ServerMode.Legacy)]
    [InlineData("relay.example:49000", true, ServerMode.Forward)]
    public void UntypedRelayShareLinksAreNotImportedAsDirectIp(string relay, bool knownForward, ServerMode expected)
    {
        var share = ShareLink.Parse("remoteflash://connect?device_id=123456789&relay=" + relay,
            new(ServerMode.DirectIp, ""), scope => knownForward && scope == "forward:" + relay);
        Assert.NotNull(share);
        Assert.Equal(expected, share.Mode);
        Assert.Equal("123456789", share.DeviceId);
    }

    [Theory]
    [InlineData("mode=forward&relay=relay.example:47810&device_id=123456789")]
    [InlineData("mode=legacy&relay=relay.example:47810&device_id=123456789")]
    [InlineData("relay=other.example:47810&device_id=123456789")]
    public void ShareLinksCannotDowngradeOrSilentlyReplaceAnEnterpriseProfile(string query)
    {
        var profile = new ServerProfile(ServerMode.Enterprise, "relay.example");
        Assert.Null(ShareLink.Parse("remoteflash://connect?" + query, profile, _ => false));
        var own = ShareLink.Parse("remoteflash://connect?relay=relay.example:47810&device_id=123456789",
            profile, _ => false);
        Assert.Equal(ServerMode.Enterprise, own!.Mode);
    }

    [Theory]
    [InlineData(ServerMode.DirectIp, "")]
    [InlineData(ServerMode.Forward, "mode=direct-ip&")]
    [InlineData(ServerMode.Enterprise, "")]
    [InlineData(ServerMode.Enterprise, "mode=direct-ip&")]
    [InlineData(ServerMode.Legacy, "")]
    public void DirectShareLinksPrefillTheirAddressWithOrWithoutAServer(ServerMode mode, string query)
    {
        var profile = new ServerProfile(mode, "relay.example");
        var share = ShareLink.Parse("remoteflash://connect?" + query + "host=192.0.2.5&port=47900", profile, _ => false);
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
            new(ServerMode.Enterprise, "relay.example:47810", "https://accounts.example:8443"), _ => false);
        Assert.Equal(share, parsed);
        Assert.Equal(share.AccountOrigin, new ServerProfile(parsed!.Mode, parsed.Relay, parsed.AccountOrigin).AccountServer);
    }

    [Fact]
    public void EnterpriseShareLinksCannotMoveAComputerOntoAServerItHasNotJoined()
    {
        const string link = "remoteflash://connect?mode=enterprise&relay=relay.example&device_id=123456789";
        Assert.Null(ShareLink.Parse(link, new(ServerMode.DirectIp, ""), _ => false));
        Assert.Null(ShareLink.Parse(link + "&account_origin=" + Uri.EscapeDataString("https://accounts.example:8443"),
            new(ServerMode.Legacy, "relay.example"), _ => false));
        Assert.NotNull(ShareLink.Parse(link, new(ServerMode.Enterprise, "relay.example"), _ => false));
    }

    [Theory]
    [InlineData("enterprise", "http://accounts.example")]
    [InlineData("enterprise", "https://user@accounts.example")]
    [InlineData("enterprise", "https://accounts.example/login")]
    [InlineData("enterprise", "https://accounts.example/?next=login")]
    [InlineData("forward", "https://accounts.example")]
    [InlineData("legacy", "https://accounts.example")]
    public void ShareLinkAcceptsOnlyAnHttpsOriginForEnterprise(string mode, string origin)
    {
        var link = $"remoteflash://connect?mode={mode}&relay=relay.example&account_origin={Uri.EscapeDataString(origin)}";
        Assert.Null(ShareLink.Parse(link, new(ServerMode.DirectIp, ""), _ => false));
    }

    [Fact]
    public void ShareLinkCannotReplaceAnAlreadyConfiguredEnterpriseAccountOrigin()
    {
        var current = new ServerProfile(ServerMode.Enterprise, "relay.example", "https://accounts.example");
        const string link = "remoteflash://connect?mode=enterprise&relay=relay.example";
        Assert.NotNull(ShareLink.Parse(link, current, _ => false));
        Assert.NotNull(ShareLink.Parse(link + "&account_origin=https%3A%2F%2Faccounts.example%2F", current, _ => false));
        Assert.Null(ShareLink.Parse(link + "&account_origin=https%3A%2F%2Fother.example", current, _ => false));
    }
}
