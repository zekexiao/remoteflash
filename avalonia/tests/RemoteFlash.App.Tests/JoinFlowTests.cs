using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;
using RemoteFlash.Native;
using Xunit;

namespace RemoteFlash.App.Tests;

[CollectionDefinition(nameof(JoinFlowTests), DisableParallelization = true)]
[Collection(nameof(JoinFlowTests))]
public sealed class JoinFlowTests
{
    [Theory]
    [InlineData("https://accounts.example", "https://accounts.example", "deployment", null, true)]
    [InlineData("https://accounts.example", "https://accounts.example", "deployment", "deployment", true)]
    [InlineData("https://accounts.example", "https://accounts.example", "deployment", "other", false)]
    [InlineData("https://accounts.example", "https://accounts.example", "deployment", "", false)]
    [InlineData("https://accounts.example", "https://other.example", "deployment", null, false)]
    [InlineData("", "https://accounts.example", "deployment", null, false)]
    public void LogoutUsesSavedOriginBeforeDeploymentDiscoveryButRejectsConfirmedMismatch(
        string saved, string configured, string deployment, string? confirmed, bool allowed)
    {
        Assert.Equal(allowed, SettingsViewModel.CanLogoutSavedAccount(saved, configured, deployment, confirmed));
    }

    private const string Token = "0123456789abcdefghijklmnopqrstuvwxyzABCDEFG"; // 43 chars, base64url alphabet
    private const string IssuerKey =
        "0123456789abcdef0123456789abcdef0123456789abcdef0123456789abcdef";

    [Fact]
    public async Task TheJoinClaimCarriesThisComputersOwnControlSwitch()
    {
        if (HostManager.ServiceInstalled)
            return; // The installed service owns the host identity, not the state directory.

        const string stateVariable = "REMOTEFLASH_STATE_DIR";
        const string hostVariable = "REMOTEFLASH_HOST_APPDATA";
        var previousState = Environment.GetEnvironmentVariable(stateVariable);
        var previousHost = Environment.GetEnvironmentVariable(hostVariable);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Environment.SetEnvironmentVariable(stateVariable, directory.FullName);
            Environment.SetEnvironmentVariable(hostVariable, directory.FullName);
            // The host identity the claim is made with.
            var state = Directory.CreateDirectory(HostManager.PortableStateDirectory);
            await File.WriteAllBytesAsync(Path.Combine(state.FullName, "identity.key"),
                Enumerable.Range(0, 96).Select(i => (byte)i).ToArray());

            await using var master = new TestMaster();
            var settings = new ControlSettings
            {
                AutomaticUpdateChecks = false,
                ServerProfile = new ServerProfile(ServerMode.Enterprise, "relay.example:47810", master.Origin),
                RelayAddress = "relay.example:47810",
            };
            using var app = new MainViewModel(settings);
            app.Preferences.AccountHostName = "Office PC";
            // This computer does not want to control other computers.
            app.Preferences.ServerAllowControl = false;
            app.Preferences.JoinLinkInput = master.Origin + "/join#" + Token;

            await app.Preferences.JoinServerCommand.ExecuteAsync(null);

            var claim = Assert.Single(master.Requests, request => request.Path == "/v1/join/claim");
            using var request = JsonDocument.Parse(claim.Body);
            Assert.Equal(Token, request.RootElement.GetProperty("token").GetString());
            Assert.Equal("Office PC", request.RootElement.GetProperty("name").GetString());
            Assert.False(request.RootElement.GetProperty("allow_control").GetBoolean());
            // The reply echoes the policy the server stored; it never replaces
            // this computer's own switch.
            Assert.False(app.Preferences.ServerAllowControl);
        }
        finally
        {
            Environment.SetEnvironmentVariable(stateVariable, previousState);
            Environment.SetEnvironmentVariable(hostVariable, previousHost);
            directory.Delete(recursive: true);
        }
    }

    // A tiny stand-in for the master: it answers the two join endpoints and
    // the capability probe, and records what the controller sent.
    [Fact]
    public async Task JoinLinkOnMacAndAndroidOnlyConfiguresServerWithoutEnrollment()
    {
        await using var master = new TestMaster();
        var directory = Directory.CreateTempSubdirectory();
        var previousState = Environment.GetEnvironmentVariable("REMOTEFLASH_STATE_DIR");
        var previousHost = Environment.GetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA");
        var previous = SharingViewModel.CanShareHostOverride;
        try
        {
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", directory.FullName);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", directory.FullName);
            SharingViewModel.CanShareHostOverride = () => false;
            var settings = new ControlSettings
            {
                AutomaticUpdateChecks = false,
                ServerProfile = new ServerProfile(ServerMode.Enterprise, "relay.example:47810", master.Origin),
                RelayAddress = "relay.example:47810",
            };
            using var app = new MainViewModel(settings);
            app.Preferences.JoinLinkInput = master.Origin + "/join#" + Token;
            await app.Preferences.JoinServerCommand.ExecuteAsync(null);
            Assert.Equal(ServerMode.Enterprise, app.Preferences.ConnectionMode);
            Assert.Equal("relay.example:47810", app.Preferences.RelayAddress);
            Assert.Equal(master.Origin, app.Preferences.AccountServer);
            Assert.Equal("deployment", app.Preferences.DeploymentId);
            Assert.Equal("", app.Preferences.JoinLinkInput);
            Assert.DoesNotContain(master.Requests, request => request.Path == "/v1/join/claim");
            Assert.DoesNotContain("account.cert", Directory.EnumerateFiles(directory.FullName).Select(path => Path.GetFileName(path)));
        }
        finally
        {
            SharingViewModel.CanShareHostOverride = previous;
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", previousState);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", previousHost);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task RevokedDeviceControlPolicyEndsInProgressOutboundSession()
    {
        await using var master = new TestMaster();
        var directory = Directory.CreateTempSubdirectory();
        var previousState = Environment.GetEnvironmentVariable("REMOTEFLASH_STATE_DIR");
        var previousHost = Environment.GetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA");
        var previousService = HostManager.ServiceInstalledOverride;
        try
        {
            HostManager.ServiceInstalledOverride = false;
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", directory.FullName);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", directory.FullName);
            var state = Directory.CreateDirectory(Path.Combine(directory.FullName, "remoteflash"));
            await File.WriteAllBytesAsync(Path.Combine(state.FullName, "identity.key"),
                Enumerable.Range(0, 96).Select(i => (byte)i).ToArray());
            byte[] cert = new byte[138];
            cert[0] = 2;
            System.Text.Encoding.ASCII.GetBytes("123456789").CopyTo(cert, 1);
            ulong expires = (ulong)DateTimeOffset.UtcNow.AddDays(10).ToUnixTimeSeconds();
            System.Buffers.Binary.BinaryPrimitives.WriteUInt64LittleEndian(cert.AsSpan(1 + 9 + 32 + 16 + 8), expires);
            await File.WriteAllBytesAsync(Path.Combine(state.FullName, "account.cert"), cert);
            await File.WriteAllTextAsync(Path.Combine(state.FullName, "account.id"), "123456789");
            await File.WriteAllTextAsync(Path.Combine(state.FullName, "account.refresh"), "refresh-token");
            var settings = new ControlSettings
            {
                AutomaticUpdateChecks = false,
                ServerProfile = new ServerProfile(ServerMode.Enterprise, "relay.example:47810", master.Origin),
                RelayAddress = "relay.example:47810",
                HostEnrollmentDeploymentId = "deployment",
            };
            using var app = new MainViewModel(settings);
            await app.Preferences.RefreshCapabilitiesAsync();
            Assert.Equal("deployment", app.Preferences.DeploymentId);
            var session = new SessionViewModel(app);
            // Mark closing so the test observes the policy path without creating
            // a native session handle; CloseSessionAsync keeps the error assigned.
            typeof(SessionViewModel).GetField("_closing",
                System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic)!.SetValue(session, true);
            app.Sessions.Add(session);
            await app.Preferences.RefreshDevicePolicyAsync();
            Assert.False(app.Preferences.ServerAllowControl);
            Assert.Equal(Strings.ControlPolicyControlledOnly, session.Error);
        }
        finally
        {
            HostManager.ServiceInstalledOverride = previousService;
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", previousState);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", previousHost);
            directory.Delete(recursive: true);
        }
    }

    private sealed class TestMaster : IAsyncDisposable
    {
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new();
        private readonly List<(string Path, string Body)> _requests = [];
        private readonly Task _accept;

        public TestMaster()
        {
            _listener.Start();
            _accept = Task.Run(AcceptAsync);
        }

        public string Origin => $"http://127.0.0.1:{((IPEndPoint)_listener.LocalEndpoint).Port}";

        public IReadOnlyList<(string Path, string Body)> Requests
        {
            get
            {
                lock (_requests)
                    return _requests.ToList();
            }
        }

        public async ValueTask DisposeAsync()
        {
            await _stop.CancelAsync();
            _listener.Stop();
            try
            {
                await _accept;
            }
            catch (Exception)
            {
            }
            _stop.Dispose();
        }

        private async Task AcceptAsync()
        {
            while (!_stop.IsCancellationRequested)
            {
                TcpClient client;
                try
                {
                    client = await _listener.AcceptTcpClientAsync(_stop.Token);
                }
                catch (Exception)
                {
                    return;
                }
                _ = Task.Run(() => HandleAsync(client));
            }
        }

        private async Task HandleAsync(TcpClient client)
        {
            using (client)
            {
                using var stream = client.GetStream();
                using var reader = new StreamReader(stream, Encoding.UTF8, leaveOpen: true);
                var requestLine = await reader.ReadLineAsync();
                if (requestLine is null)
                    return;
                var path = requestLine.Split(' ')[1];
                var length = 0;
                while (await reader.ReadLineAsync() is { Length: > 0 } line)
                    if (line.StartsWith("Content-Length: ", StringComparison.OrdinalIgnoreCase))
                        length = int.Parse(line.AsSpan("Content-Length: ".Length));
                var body = new char[length];
                if (length > 0)
                    await reader.ReadBlockAsync(body.AsMemory());
                lock (_requests)
                    _requests.Add((path, new string(body)));

                var response = Response(path);
                await stream.WriteAsync(Encoding.UTF8.GetBytes(response));
                await stream.FlushAsync();
            }
        }

        private string Response(string path) => path switch
        {
            "/v1/join" => Json($$"""
                {"mode":"enterprise","deployment_id":"deployment","issuer_key":"{{IssuerKey}}","relay":"relay.example:47810","account_origin":"{{Origin}}","organization":"Org","name":"Office PC","expires_in":600}
                """),
            "/v1/join/claim" => Json($$"""
                {"device_id":"123456789","cert":"{{Convert.ToBase64String(new byte[] { 2 }.Concat(new byte[137]).ToArray())}}","refresh_token":"refresh-token","plan":"custom","allow_control":true,"organization":"Org"}
                """),
            "/v1/device/policy" => Json("""{"allow_control":false,"resourcePolicy":{"name":"Custom","limits":{"control":false}}}"""),
            "/v1/meta" => Json($$"""
                {"mode":"enterprise","deployment_id":"deployment","account_required":true,"issuer_key":"{{IssuerKey}}","oidc":false,"relay":"relay.example:47810","account_origin":"{{Origin}}"}
                """),
            _ => "{\"error\":\"not_found\"}",
        };

        private string Json(string body) =>
            $"HTTP/1.1 200 OK\r\nContent-Type: application/json\r\nContent-Length: {Encoding.UTF8.GetByteCount(body)}\r\n\r\n{body}";
    }
}
