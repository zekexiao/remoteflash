using RemoteFlash.App.Services;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class ImeInputSessionTests
{
    private sealed class FakeBridge : ImeInputBridge
    {
        public int Starts { get; private set; }
        public int Stops { get; private set; }
        public Action<string>? Send { get; private set; }
        public Action? Dismissed { get; private set; }

        public void Start(Action<string> send, Action dismissed)
        {
            Starts++;
            Send = send;
            Dismissed = dismissed;
        }

        public void Stop() => Stops++;
    }

    [Fact]
    public void StartForwardsCallbacksAndStopClosesBridgeOnce()
    {
        var session = new ImeInputSession();
        var bridge = new FakeBridge();
        var dismissed = 0;
        var sent = "";

        session.Start(bridge, text => sent = text, () => dismissed++);

        Assert.True(session.IsOpen);
        Assert.True(session.UsesNativeBridge);
        Assert.Equal(1, bridge.Starts);
        bridge.Send!(".bj");
        Assert.Equal(".bj", sent);

        session.Stop();
        session.Stop();
        Assert.False(session.IsOpen);
        Assert.False(session.UsesNativeBridge);
        Assert.Equal(1, bridge.Stops);

        bridge.Dismissed!();
        Assert.Equal(0, dismissed);
    }

    [Fact]
    public void BridgeDismissalStopsBridgeAndNotifiesOwnerOnce()
    {
        var session = new ImeInputSession();
        var bridge = new FakeBridge();
        var dismissed = 0;

        session.Start(bridge, _ => { }, () =>
        {
            dismissed++;
            // Reentrant Stop from the owner callback must be harmless.
            session.Stop();
        });
        var callback = bridge.Dismissed!;
        callback();
        callback();
        bridge.Dismissed?.Invoke();

        Assert.Equal(1, dismissed);
        Assert.Equal(1, bridge.Stops);
        Assert.False(session.IsOpen);
        Assert.False(session.UsesNativeBridge);
    }

    [Fact]
    public void StartingAgainReplacesPreviousBridge()
    {
        var session = new ImeInputSession();
        var first = new FakeBridge();
        var second = new FakeBridge();

        session.Start(first, _ => { }, () => { });
        session.Start(second, _ => { }, () => { });

        Assert.Equal(1, first.Stops);
        Assert.Equal(1, second.Starts);
        Assert.True(session.IsOpen);
    }

    [Fact]
    public void FallbackSessionHasNoNativeBridge()
    {
        var session = new ImeInputSession();

        session.Start(null, _ => { }, () => { });

        Assert.True(session.IsOpen);
        Assert.False(session.UsesNativeBridge);
        session.Stop();
        Assert.False(session.IsOpen);
    }

    [Theory]
    [InlineData(true, false, true, true)]
    [InlineData(false, false, true, false)]
    [InlineData(true, true, true, false)]
    [InlineData(true, false, false, false)]
    [InlineData(false, true, false, false)]
    public void CanSendRequiresOpenNonWatchModeAndImePermission(
        bool imeOn, bool watchMode, bool canUseIme, bool expected)
    {
        Assert.Equal(expected, ImeInputSession.CanSend(imeOn, watchMode, canUseIme));
    }
}
