using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Xunit;

namespace Remoteflash.Master.Tests;

public sealed class SessionStateProtocolTests
{
    [Fact]
    public async Task BlockedWriterDoesNotStallOtherPeersOrShutdown()
    {
        using var stop = new CancellationTokenSource(TimeSpan.FromSeconds(8));
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var slow = new TcpClient { ReceiveBufferSize = 1024 };
        await slow.ConnectAsync(endpoint.Address, endpoint.Port, stop.Token);
        using var blocked = new TcpPeer(await listener.AcceptTcpClientAsync(stop.Token), stop.Token);
        using var fast = new TcpClient();
        await fast.ConnectAsync(endpoint.Address, endpoint.Port, stop.Token);
        using var ready = new TcpPeer(await listener.AcceptTcpClientAsync(stop.Token), stop.Token);
        var record = new byte[Wire.MaxRecordSize];
        for (int i = 0; i < 10000 && !blocked.Closed; i++)
            Assert.True(blocked.WriteRecordAsync(record).IsCompletedSuccessfully);
        await ready.WriteRecordAsync([61]);
        var received = new byte[3];
        await fast.GetStream().ReadExactlyAsync(received, stop.Token);
        Assert.Equal(new byte[] { 1, 0, 61 }, received);
        stop.Cancel();
        await Task.WhenAll(blocked.WriterCompletion, ready.WriterCompletion).WaitAsync(TimeSpan.FromSeconds(4));
    }

    [Fact]
    public void HostStateRequiresExactLayoutSignatureAndThirtySecondWindow()
    {
        var (key, pub) = TestKeys.Generate();
        byte[] body = [.. "TFR3=123456789"u8, .. Convert.FromHexString("00112233445566778899aabbccddeeff"),
            1, 100, 0, 0, 0, 0, 0, 0, 0];
        byte[] data = [.. body, .. TestKeys.Sign(key, body)];
        Assert.Equal(103, data.Length);
        Assert.True(Protocol.VerifySessionState(data, pub, 70, out var session, out var active, out var issued));
        Assert.Equal("00112233445566778899aabbccddeeff", session);
        Assert.True(active);
        Assert.Equal(100UL, issued);
        Assert.True(Protocol.VerifySessionState(data, pub, 130, out _, out _, out _));
        Assert.False(Protocol.VerifySessionState(data, pub, 131, out _, out _, out _));
        Assert.False(Protocol.VerifySessionState(data, pub, 69, out _, out _, out _));
        Assert.False(Protocol.VerifySessionState(data[..^1], pub, 100, out _, out _, out _));
        data[30] = 0;
        Assert.False(Protocol.VerifySessionState(data, pub, 100, out _, out _, out _));
    }

    [Fact]
    public void RevokeBindsDeviceAndJtiToIssuer()
    {
        Databases.Each(open =>
        {
            using var dir = new TempDirectory();
            using var store = open("state-test");
            var account = new AccountService(dir.Root, store);
            const string jti = "00112233445566778899aabbccddeeff";
            ulong before = Protocol.NowSeconds();
            var packet = Protocol.WriteSessionRevoke("123456789", jti, account);
            Assert.Equal(103, packet.Length);
            Assert.Equal("TFR3>123456789"u8.ToArray(), packet[..14]);
            Assert.Equal(Convert.FromHexString(jti), packet[14..30]);
            Assert.Equal(0, packet[30]);
            Assert.InRange(BinaryPrimitives.ReadUInt64LittleEndian(packet.AsSpan(31)), before, Protocol.NowSeconds());
            Assert.True(Ed25519Ops.Verify(account.PublicKey, packet[..39], packet[39..]));
        });
    }
}
