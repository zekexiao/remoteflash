using System.Reflection;
using Avalonia.Controls;
using RemoteFlash.App.Services;
using RemoteFlash.App.ViewModels;
using RemoteFlash.App.Views;
using Xunit;

namespace RemoteFlash.App.Tests;

[CollectionDefinition(nameof(MainWindowCloseTests), DisableParallelization = true)]
[Collection(nameof(MainWindowCloseTests))]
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

    [Fact]
    public void ConnectedUserCloseNeedsConfirmationButShutdownAndNoSessionsDoNot()
    {
        Assert.True(MainWindow.NeedsExitConfirmation(
            WindowCloseReason.WindowClosing, exitRequested: false, hasSessions: true));
        Assert.False(MainWindow.NeedsExitConfirmation(
            WindowCloseReason.WindowClosing, exitRequested: false, hasSessions: false));
        Assert.False(MainWindow.NeedsExitConfirmation(
            WindowCloseReason.ApplicationShutdown, exitRequested: false, hasSessions: true));
        Assert.False(MainWindow.NeedsExitConfirmation(
            WindowCloseReason.OSShutdown, exitRequested: false, hasSessions: true));
        Assert.False(MainWindow.NeedsExitConfirmation(
            WindowCloseReason.WindowClosing, exitRequested: true, hasSessions: true));
    }

    [Fact]
    public async Task ConfirmedCloseWaitsForEveryDisconnectThenMinimizesAndIgnoresRepeats()
    {
        var flow = new MainWindow.DisconnectAndMinimizeFlow();
        var first = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var second = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var starts = 0;
        var minimizations = 0;
        var events = new List<string>();
        async Task<bool> DisconnectAsync()
        {
            await Task.WhenAll(first.Task, second.Task);
            return true;
        }
        var run = flow.RunAsync(
            () =>
            {
                starts++;
                events.Add("disconnect");
                return DisconnectAsync();
            },
            () =>
            {
                minimizations++;
                events.Add("minimize");
            },
            () => false);

        Assert.True(flow.IsRunning);
        var repeated = flow.RunAsync(
            () =>
            {
                starts++;
                return Task.FromResult(true);
            },
            () => minimizations++,
            () => false);
        Assert.True(repeated.IsCompleted);
        Assert.Equal(1, starts);

        first.TrySetResult();
        Assert.False(run.IsCompleted);
        Assert.Equal(0, minimizations);

        second.TrySetResult();
        await run;
        Assert.False(flow.IsRunning);
        Assert.Equal(1, minimizations);
        Assert.Equal(["disconnect", "minimize"], events);
    }

    [Fact]
    public async Task IncompleteDisconnectDoesNotMinimizeAndAllowsRetry()
    {
        var flow = new MainWindow.DisconnectAndMinimizeFlow();
        var minimizations = 0;

        await flow.RunAsync(() => Task.FromResult(false), () => minimizations++, () => false);
        Assert.False(flow.IsRunning);
        Assert.Equal(0, minimizations);

        await flow.RunAsync(() => Task.FromResult(true), () => minimizations++, () => false);
        Assert.Equal(1, minimizations);
    }

    [Fact]
    public async Task ExplicitExitDuringDisconnectSkipsMinimize()
    {
        var flow = new MainWindow.DisconnectAndMinimizeFlow();
        var gate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var exited = false;
        var minimizations = 0;
        async Task<bool> DisconnectAsync()
        {
            await gate.Task;
            return true;
        }
        var run = flow.RunAsync(DisconnectAsync, () => minimizations++, () => exited);

        exited = true;
        gate.TrySetResult();
        await run;

        Assert.False(flow.IsRunning);
        Assert.Equal(0, minimizations);
    }

    [Fact]
    public async Task ConfirmedCloseCancelsPendingSessionsAndWaitsForTheirNormalCleanup()
    {
        var previousState = Environment.GetEnvironmentVariable("REMOTEFLASH_STATE_DIR");
        var previousHost = Environment.GetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", directory.FullName);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", directory.FullName);
            var settings = new ControlSettings { AutomaticUpdateChecks = false };
            using var app = new MainViewModel(settings);
            var first = new SessionViewModel(app);
            var second = new SessionViewModel(app);
            var closing = new SessionViewModel(app);
            var inFlight = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            SetField(closing, "_closing", true);
            SetField(closing, "_closeTask", inFlight.Task);
            app.Sessions.Add(first);
            app.Sessions.Add(second);
            app.Sessions.Add(closing);

            var closeAll = app.CloseAllSessionsForMinimizeAsync();

            Assert.True(GetField<bool>(first, "_cancelPending"));
            Assert.True(GetField<bool>(second, "_cancelPending"));
            Assert.Equal(3, app.Sessions.Count);
            Assert.False(closeAll.IsCompleted);

            // A pending tab must stay in the collection until ConnectAsync has
            // observed cancellation and its normal RemoveSession path runs.
            app.RemoveSession(first, keepError: true);
            Assert.False(closeAll.IsCompleted);
            app.RemoveSession(second, keepError: true);
            Assert.False(closeAll.IsCompleted);

            inFlight.TrySetResult();
            Assert.False(await closeAll);
            Assert.Single(app.Sessions); // the simulated in-flight close still owns its removal
            app.RemoveSession(closing, keepError: true);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", previousState);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", previousHost);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task DisconnectFaultKeepsSessionForRetryAndShowsError()
    {
        var previousState = Environment.GetEnvironmentVariable("REMOTEFLASH_STATE_DIR");
        var previousHost = Environment.GetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", directory.FullName);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", directory.FullName);
            var settings = new ControlSettings { AutomaticUpdateChecks = false };
            using var app = new MainViewModel(settings);
            var session = new SessionViewModel(app);
            var releases = 0;
            var grant = new ManagedSessionGrant(new byte[175], 0, TimeSpan.Zero);
            grant.BindRelease(() =>
            {
                if (Interlocked.Increment(ref releases) == 1)
                    throw new InvalidOperationException("lease release failed");
            });
            SetField(session, "_leaseOwner", grant);
            app.Sessions.Add(session);

            var allClosed = await app.CloseAllSessionsForMinimizeAsync();

            Assert.False(allClosed);
            Assert.Single(app.Sessions);
            Assert.Equal("lease release failed", session.Error);
            Assert.Equal("lease release failed", app.RemoteSession.Error);

            var retry = app.CloseAllSessionsForMinimizeAsync();
            Assert.False(retry.IsCompleted);
            app.RemoveSession(session, keepError: true);
            Assert.True(await retry);
            Assert.Empty(app.Sessions);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", previousState);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", previousHost);
            directory.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task FailedInitialConnectRemovesPendingSessionAndPreservesError()
    {
        var previousState = Environment.GetEnvironmentVariable("REMOTEFLASH_STATE_DIR");
        var previousHost = Environment.GetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA");
        var directory = Directory.CreateTempSubdirectory();
        try
        {
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", directory.FullName);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", directory.FullName);
            var settings = new ControlSettings { AutomaticUpdateChecks = false };
            using var app = new MainViewModel(settings);
            SessionViewModel? captured = null;

            await app.ConnectNewSessionAsync(connect: session =>
            {
                captured = session;
                return Task.FromException(new InvalidOperationException("native start failed"));
            });

            Assert.NotNull(captured);
            Assert.Equal("native start failed", captured!.Error);
            Assert.Equal("native start failed", app.RemoteSession.Error);
            Assert.True(captured.Removed.IsCompletedSuccessfully);
            Assert.Empty(app.Sessions);
            Assert.Null(app.ActiveSession);
        }
        finally
        {
            Environment.SetEnvironmentVariable("REMOTEFLASH_STATE_DIR", previousState);
            Environment.SetEnvironmentVariable("REMOTEFLASH_HOST_APPDATA", previousHost);
            directory.Delete(recursive: true);
        }
    }

    private static void SetField(object instance, string name, object? value) =>
        typeof(SessionViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .SetValue(instance, value);

    private static T GetField<T>(object instance, string name) =>
        (T)typeof(SessionViewModel).GetField(name, BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(instance)!;
}
