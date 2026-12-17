using System.Runtime.InteropServices;
using RemoteFlash.App.Services;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class InjectedInputTests
{
    private const long Tag = 0x52464C4D;

    [DllImport("user32.dll")]
    private static extern IntPtr GetMessageExtraInfo();

    [DllImport("user32.dll")]
    private static extern IntPtr SetMessageExtraInfo(IntPtr lParam);

    [Fact]
    public void TagValueMatchesHostConstant()
    {
        Assert.Equal(0x52464C4D, InjectedInput.Tag);
    }

    [Fact]
    public void IsEchoRecognisesTaggedExtraInfoAndRestoresThreadState()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.False(InjectedInput.IsEcho());
            Assert.True(InjectedInput.ShouldIgnorePointerInput(true));
            Assert.False(InjectedInput.ShouldIgnorePointerInput(false));
            return;
        }

        var original = GetMessageExtraInfo();
        try
        {
            // Low 32 bits are the tag; the high 32 bits may carry other data.
            SetMessageExtraInfo(new IntPtr(0x12345678_5246_4C4D));
            Assert.True(InjectedInput.IsEcho());
            Assert.True(InjectedInput.ShouldIgnorePointerInput(false));

            SetMessageExtraInfo(new IntPtr(Tag));
            Assert.True(InjectedInput.IsEcho());

            SetMessageExtraInfo(IntPtr.Zero);
            Assert.False(InjectedInput.IsEcho());
            Assert.False(InjectedInput.ShouldIgnorePointerInput(false));
            Assert.True(InjectedInput.ShouldIgnorePointerInput(true));

            SetMessageExtraInfo(new IntPtr(Tag - 1));
            Assert.False(InjectedInput.IsEcho());

            SetMessageExtraInfo(new IntPtr(0x12345678_0000_0000));
            Assert.False(InjectedInput.IsEcho());
        }
        finally
        {
            SetMessageExtraInfo(original);
        }

        Assert.Equal(original, GetMessageExtraInfo());
    }
}
