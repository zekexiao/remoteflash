using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;
using RemoteFlash.Native;
using Xunit;

namespace RemoteFlash.App.Tests;

[CollectionDefinition(nameof(ServerToggleTests), DisableParallelization = true)]
[Collection(nameof(ServerToggleTests))]
public sealed class ServerToggleTests
{
    [Theory]
    [InlineData(ServerMode.Enterprise)]
    [InlineData(ServerMode.Forward)]
    public void ServerToggleRestoresTheSavedProfileAndCredentialsAfterRestart(ServerMode mode)
    {
        const string variable = "REMOTEFLASH_STATE_DIR";
        var previousDirectory = Environment.GetEnvironmentVariable(variable);
        var previousStore = SecretStore.Current;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Environment.SetEnvironmentVariable(variable, directory.FullName);
            SecretStore.Current = new TestSecretStore();
            const string address = "127.0.0.1:47810";
            var profile = new ServerProfile(mode, address,
                mode == ServerMode.Enterprise ? "https://127.0.0.1:1" : "");
            var settings = new ControlSettings
            {
                ServerProfile = profile,
                AccountTokenBlob = mode == ServerMode.Forward ? "" : "test:account-token",
                AccountServerAddress = profile.AccountServer,
                AccountDeploymentId = mode == ServerMode.Enterprise ? "deployment" : "",
                AutomaticUpdateChecks = false,
                ConnectDeviceId = "123456789",
                ConnectByDeviceId = true,
            };
            if (mode == ServerMode.Forward)
                settings.ServerKeyBlobs[profile.CredentialScope] = "test:access-key";

            using (var app = new MainViewModel(settings))
            {
                Assert.True(app.Preferences.UseServer);
                Assert.Equal(mode != ServerMode.Forward, app.Preferences.AccountSignedIn);
                app.Preferences.UseServer = false;
                Assert.False(app.Preferences.RelayEnabled);
                Assert.False(app.RemoteSession.ConnectByDeviceId);
            }

            var persisted = ControlSettings.Load();
            Assert.Equal(address, persisted.EffectiveServer.Address);
            Assert.Equal(mode, persisted.LastServerMode);
            if (mode != ServerMode.Forward)
                Assert.Equal("test:account-token", persisted.AccountTokenBlob);
            if (mode != ServerMode.Enterprise)
                Assert.Equal("test:access-key", persisted.ServerKeyBlobs[profile.CredentialScope]);
            using var restarted = new MainViewModel(persisted);
            var preferences = restarted.Preferences;
            Assert.False(preferences.UseServer);
            Assert.False(preferences.RelayEnabled);
            Assert.False(preferences.AccountSignedIn);
            Assert.False(restarted.RemoteSession.ConnectByDeviceId);
            preferences.UseServer = true;

            Assert.Equal(profile, preferences.Server);
            Assert.True(preferences.RelayEnabled);
            Assert.Equal(mode != ServerMode.Forward, preferences.AccountSignedIn);
            if (mode != ServerMode.Enterprise)
                Assert.Equal("access-key", preferences.RelayKey);
        }
        finally
        {
            SecretStore.Current = previousStore;
            Environment.SetEnvironmentVariable(variable, previousDirectory);
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, false, true)]
    [InlineData(true, false, false)]
    [InlineData(true, true, true)]
    public void SavedDeviceConnectUsesScopedPasswordsAndCanOpenOptions(bool matchingScope, bool openOptions, bool showsSheet)
    {
        var previousStore = SecretStore.Current;
        try
        {
            SecretStore.Current = new TestSecretStore();
            const string deviceId = "123456789";
            var selected = new ServerProfile(ServerMode.Forward, "127.0.0.1:47810");
            var other = selected with { Address = "127.0.0.1:47820" };
            var settings = new ControlSettings
            {
                ServerProfile = selected,
                AutomaticUpdateChecks = false,
                Devices = [new ManagedDevice { Id = deviceId, DeploymentScope = selected.DeviceScope("") }],
            };
            settings.PasswordBlobs[(matchingScope ? selected : other).PasswordScope(deviceId, "")] =
                "test:sample-password";
            using var app = new MainViewModel(settings);
            var entry = Assert.Single(app.DeviceList.DeviceEntries);
            if (openOptions)
                app.OpenConnectOptionsCommand.Execute(entry);
            else
                app.ConnectDeviceCommand.Execute(entry);

            Assert.Equal(showsSheet, app.SheetVisible);
            if (!showsSheet)
                Assert.Equal(Strings.ForwardAccessKeyRequired, app.RemoteSession.Error);
            else
            {
                Assert.True(app.RemoteSession.ConnectByDeviceId);
                Assert.Equal(matchingScope ? "sample-password" : "", app.RemoteSession.Password);
            }
        }
        finally
        {
            SecretStore.Current = previousStore;
        }
    }

    [Theory]
    [InlineData(SessionFail.Auth, true, true)]
    [InlineData(SessionFail.Auth, false, false)]
    [InlineData(SessionFail.RelayAuth, true, false)]
    [InlineData(SessionFail.HostKeyRejected, true, false)]
    public void OneClickHandshakeTimeoutOffersPasswordRetryWithoutForgettingIt(
        SessionFail failure, bool usedRememberedPassword, bool showsSheet)
    {
        const string variable = "REMOTEFLASH_STATE_DIR";
        const string key = "127.0.0.1:47800";
        var previousDirectory = Environment.GetEnvironmentVariable(variable);
        var previousStore = SecretStore.Current;
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Environment.SetEnvironmentVariable(variable, directory.FullName);
            SecretStore.Current = new TestSecretStore();
            var settings = new ControlSettings
            {
                AutomaticUpdateChecks = false,
                Devices = [new ManagedDevice { Host = "127.0.0.1" }],
                PasswordBlobs = { [key] = "test:sample-password" },
            };
            using var app = new MainViewModel(settings);
            var entry = Assert.Single(app.DeviceList.DeviceEntries);
            var session = new SessionViewModel(app)
            {
                RememberedDevice = usedRememberedPassword ? (entry, DeviceConnectMode.Watch) : null,
                Error = SessionMessages.DescribeFailure((int)failure),
            };
            app.Sessions.Add(session);
            app.ActiveSession = session;

            app.RemoveSession(session, keepError: true, failure);

            Assert.Equal("test:sample-password", settings.PasswordBlobs[key]);
            Assert.Empty(app.Sessions);
            Assert.Equal(showsSheet, app.SheetVisible);
            if (showsSheet)
            {
                Assert.Equal("sample-password", app.RemoteSession.Password);
                Assert.Equal(DeviceConnectMode.Watch, app.RemoteSession.PendingConnectMode);
                Assert.Equal(Strings.PasswordMayHaveChanged, app.SheetError);
            }
        }
        finally
        {
            SecretStore.Current = previousStore;
            Environment.SetEnvironmentVariable(variable, previousDirectory);
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData(false, "", true)]
    [InlineData(true, "", false)]
    [InlineData(true, "bad", false)]
    [InlineData(true, "sample-password", true)]
    public void OnlyPasswordlessOrUsablePasswordsSkipThePasswordSheet(bool needsPassword, string password, bool skips) =>
        Assert.Equal(skips, MainViewModel.CanSkipPasswordSheet(needsPassword, password));

    private sealed class TestSecretStore : ISecretStore
    {
        public string Protect(string plaintext) => "test:" + plaintext;
        public string? Unprotect(string blob) => blob.StartsWith("test:", StringComparison.Ordinal) ? blob[5..] : null;
    }
}
