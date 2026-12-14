using RemoteFlash.App.Services;
using Xunit;

namespace RemoteFlash.App.Tests;

public class IncomingSessionTests
{
    [Fact]
    public void SnapshotListsEachClientWithItsOwnPermissionsAndStartTime()
    {
        const string payload = "100,1700000000,0,127.0.0.1:40001 101,1700000030,95,relay";
        Assert.True(IncomingSession.TryParseSnapshot(payload, out var sessions));
        Assert.Collection(sessions,
            first =>
            {
                Assert.Equal(100UL, first.Id);
                Assert.Equal("127.0.0.1:40001", first.DisplayPeer);
                Assert.Equal(Strings.IncomingViewPermission, first.Permissions);
                Assert.Equal("00:01:05", first.Duration(1700000065));
            },
            second =>
            {
                Assert.Equal(101UL, second.Id);
                Assert.Equal(Strings.IncomingRelayClient, second.DisplayPeer);
                Assert.Contains(Strings.IncomingControlPermission, second.Permissions);
                Assert.Contains(Strings.IncomingClipboardPermission, second.Permissions);
                Assert.Contains(Strings.IncomingUploadPermission, second.Permissions);
                Assert.DoesNotContain(Strings.IncomingBrowsePermission, second.Permissions);
                Assert.Equal("00:00:35", second.Duration(1700000065));
            });
    }

    [Fact]
    public void EmptySnapshotClearsClientsAndManagedPeerDisplaysActorId()
    {
        Assert.True(IncomingSession.TryParseSnapshot("", out var empty));
        Assert.Empty(empty);
        const string actor = "91979bb4-abce-4295-bf42-0f2154896f15";
        Assert.True(IncomingSession.TryParseSnapshot($"10,1700000000,0,account:{actor}", out var managed));
        Assert.Equal(actor, Assert.Single(managed).DisplayPeer);
    }

    [Theory]
    [InlineData("0,1700000000,0,relay")]
    [InlineData("1,1700000000,0,relay 1,1700000000,7,relay")]
    [InlineData("1,1700000000,0,missing")]
    [InlineData("1,-1,0,relay")]
    public void RejectsInvalidSnapshot(string payload)
    {
        Assert.False(IncomingSession.TryParseSnapshot(payload, out var sessions));
        Assert.Empty(sessions);
    }
}
