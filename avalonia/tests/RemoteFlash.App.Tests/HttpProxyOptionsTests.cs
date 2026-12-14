using System.Net;
using RemoteFlash.App.Services;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class HttpProxyOptionsTests
{
    [Theory]
    [InlineData("")]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("not a URL")]
    public void DisabledProxyAlwaysConnectsDirectly(string address)
    {
        using var handler = new HttpProxyOptions(false, address).CreateHandler();

        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);
    }

    [Fact]
    public void BlankAddressUsesSystemProxy()
    {
        using var handler = new HttpProxyOptions(true, " ").CreateHandler();

        Assert.True(handler.UseProxy);
        Assert.Null(handler.Proxy);
    }

    [Theory]
    [InlineData("http://127.0.0.1:8080")]
    [InlineData("socks5://[::1]:1080")]
    public void UsesExplicitProxy(string address)
    {
        using var handler = new HttpProxyOptions(true, address).CreateHandler();

        Assert.True(handler.UseProxy);
        var proxy = Assert.IsType<WebProxy>(handler.Proxy);
        Assert.Equal(new Uri(address), proxy.GetProxy(new Uri("https://github.com/")));
    }

    [Theory]
    [InlineData("http://user:password@proxy.example:8080")]
    [InlineData("http://proxy.example:8080/path")]
    [InlineData("ftp://proxy.example:21")]
    [InlineData("socks5://proxy.example")]
    public void MalformedProxyDoesNotFallBackToDirect(string address)
    {
        Assert.Throws<InvalidOperationException>(() => new HttpProxyOptions(true, address).CreateHandler());
    }
}
