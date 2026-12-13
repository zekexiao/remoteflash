using RemoteFlash.App.ViewModels;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class DeviceAddressTests
{
    [Theory]
    [InlineData("192.168.1.20", "192.168.1.20", 47800)]
    [InlineData(" 192.168.1.20 ", "192.168.1.20", 47800)]
    [InlineData("192.168.1.20:47801", "192.168.1.20", 47801)]
    [InlineData("192.168.1.20：47801", "192.168.1.20", 47801)]
    [InlineData("::1", "::1", 47800)]
    [InlineData("2001:db8::1234", "2001:db8::1234", 47800)]
    [InlineData("[2001:db8::1234]", "2001:db8::1234", 47800)]
    [InlineData("[2001:db8::1234]:47801", "2001:db8::1234", 47801)]
    [InlineData("[::1]：65535", "::1", 65535)]
    [InlineData("127.0.0.1:1", "127.0.0.1", 1)]
    public void AddressParsesHostAndOptionalPort(string address, string expectedHost, int expectedPort)
    {
        Assert.True(DevicesViewModel.TryParseLanTarget(address, out var host, out var port));
        Assert.Equal(expectedHost, host);
        Assert.Equal(expectedPort, port);
    }

    [Theory]
    [InlineData("127.0.0.1:0")]
    [InlineData("127.0.0.1:65536")]
    [InlineData("127.0.0.1:-1")]
    [InlineData("127.0.0.1:abc")]
    [InlineData("127.0.0.1:")]
    [InlineData("127.0.0.1：65536")]
    [InlineData("[::1]:0")]
    [InlineData("[::1]:65536")]
    [InlineData("[::1]:abc")]
    public void InvalidPortIsRejected(string address)
    {
        Assert.False(DevicesViewModel.TryParseLanTarget(address, out _, out _));
    }
}
