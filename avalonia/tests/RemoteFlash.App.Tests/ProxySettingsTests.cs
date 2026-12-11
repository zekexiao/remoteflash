using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class ProxySettingsTests
{
    [Fact]
    public void SettingsTogglesPersistAndRefreshOnlyTheAffectedProxyRoute()
    {
        const string stateDirectory = "REMOTEFLASH_STATE_DIR";
        var previous = Environment.GetEnvironmentVariable(stateDirectory);
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Environment.SetEnvironmentVariable(stateDirectory, directory.FullName);
            var settings = new ControlSettings { UseAppProxy = true, UseUpdateProxy = false };
            var appRefreshes = 0;
            var updateRefreshes = 0;
            var proxy = new ProxySettingsViewModel(settings, () => updateRefreshes++, () => appRefreshes++);
            var notifications = new List<string?>();
            proxy.PropertyChanged += (_, e) => notifications.Add(e.PropertyName);
            using var updates = new UpdatesViewModel(settings, "0.0.0");

            Assert.True(proxy.UseAppProxy);
            Assert.False(proxy.UseUpdateProxy);
            Assert.True(updates.AutomaticChecks);
            proxy.UseAppProxy = false;
            proxy.UseAppProxy = false;
            Assert.False(proxy.ProxyEnabled);
            Assert.Equal(new[] { nameof(proxy.UseAppProxy), nameof(proxy.ProxyEnabled) }, notifications);
            proxy.UseUpdateProxy = true;
            updates.AutomaticChecks = false;

            Assert.True(proxy.ProxyEnabled);
            Assert.Equal(1, appRefreshes);
            Assert.Equal(1, updateRefreshes);
            var saved = ControlSettings.Load();
            Assert.False(saved.UseAppProxy);
            Assert.True(saved.UseUpdateProxy);
            Assert.False(saved.AutomaticUpdateChecks);
        }
        finally
        {
            Environment.SetEnvironmentVariable(stateDirectory, previous);
            directory.Delete(recursive: true);
        }
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{\"UseUpdateProxy\":true}", true)]
    [InlineData("{\"UseUpdateProxy\":false}", false)]
    public void LegacyUpdateRouteIsPreserved(string json, bool enabled)
    {
        var settings = JsonSerializer.Deserialize(json, ControlSettingsJsonContext.Default.ControlSettings)!;

        Assert.Equal(enabled, settings.UpdateProxy.Enabled);
        Assert.False(settings.AppProxy.Enabled);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public void PerUseTogglesRoundTripIndependently(bool useApp, bool useUpdate)
    {
        const string address = "socks5://proxy.example:1080";
        var settings = new ControlSettings
        {
            UseAppProxy = useApp,
            UseUpdateProxy = useUpdate,
            ProxyAddress = address,
        };
        var json = JsonSerializer.Serialize(settings, ControlSettingsJsonContext.Default.ControlSettings);
        var loaded = JsonSerializer.Deserialize(json, ControlSettingsJsonContext.Default.ControlSettings)!;

        Assert.Equal(useApp, loaded.UseAppProxy);
        Assert.Equal(useUpdate, loaded.UseUpdateProxy);
        Assert.Equal(new HttpProxyOptions(useApp, useApp ? address : ""), loaded.AppProxy);
        Assert.Equal(new HttpProxyOptions(useUpdate, useUpdate ? address : ""), loaded.UpdateProxy);
    }

    [Fact]
    public void ExplicitRelayProxyDoesNotDependOnSystemBypass()
    {
        var proxy = new HttpProxyOptions(true, "http://proxy.example:8080");

        Assert.Equal(new Uri(proxy.Address), proxy.RelayProxy(new Uri("https://127.0.0.1:47810")));
        Assert.Null(new HttpProxyOptions(false, proxy.Address).RelayProxy(new Uri("https://127.0.0.1:47810")));
    }

    [Fact]
    public void SystemProxyBypassIsEvaluatedForEachRelayDestination()
    {
        var proxy = new Uri("http://proxy.example:8080");
        var system = new WebProxy(proxy) { BypassList = [@"^https://master\.example:47810$"] };
        var options = new HttpProxyOptions(true, "");

        Assert.Null(options.RelayProxy(new Uri("https://master.example:47810"), system));
        Assert.Equal(proxy, options.RelayProxy(new Uri("https://forwarder.example:47811"), system));
    }

    [Fact]
    public async Task AccountDiscoveryUsesTheCurrentAppProxy()
    {
        using var proxy = new TcpListener(IPAddress.Loopback, 0);
        proxy.Start();
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        var settings = new ControlSettings
        {
            ProxyAddress = $"http://{proxy.LocalEndpoint}",
            UseUpdateProxy = false,
        };
        var account = new AccountApi(() => settings.AppProxy);
        settings.UseAppProxy = true;
        var discover = account.MetaAsync("http://127.0.0.1:47810", timeout.Token);

        using var client = await proxy.AcceptTcpClientAsync(timeout.Token);
        using var stream = client.GetStream();
        using var reader = new StreamReader(stream, Encoding.ASCII, leaveOpen: true);
        Assert.Equal("GET http://127.0.0.1:47810/v1/meta HTTP/1.1", await reader.ReadLineAsync(timeout.Token));
        while (await reader.ReadLineAsync(timeout.Token) is { Length: > 0 })
        {
        }
        const string json = "{\"account_required\":true}";
        var response = Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\nContent-Length: {json.Length}\r\n\r\n{json}");
        await stream.WriteAsync(response, timeout.Token);

        Assert.True((await discover).AccountRequired);
    }
}
