using Avalonia.Controls;
using RemoteFlash.App.Views;
using Xunit;

namespace RemoteFlash.App.Tests;

public sealed class MainWindowCloseTests
{
    [Theory]
    [InlineData(WindowCloseReason.WindowClosing, true)]
    [InlineData(WindowCloseReason.Undefined, true)]
    [InlineData(WindowCloseReason.ApplicationShutdown, false)]
    [InlineData(WindowCloseReason.OSShutdown, false)]
    public void OnlyUserClosesHideToTray(WindowCloseReason reason, bool hides) =>
        Assert.Equal(hides, MainWindow.HidesToTray(reason, exitRequested: false, isWindows: true));

    [Fact]
    public void TrayQuitAndOtherPlatformsClose()
    {
        Assert.False(MainWindow.HidesToTray(WindowCloseReason.WindowClosing, exitRequested: true, isWindows: true));
        Assert.False(MainWindow.HidesToTray(WindowCloseReason.WindowClosing, exitRequested: false, isWindows: false));
    }
}
