using System.Globalization;
using System.Resources;
using RemoteFlash.App.Services;
using Xunit;

namespace RemoteFlash.App.Tests;

[CollectionDefinition(nameof(LogManagementTests), DisableParallelization = true)]
[Collection(nameof(LogManagementTests))]
public sealed class LogManagementTests
{
    [Fact]
    public void ClientLogWritesStartupAndStructuredSingleLineEventsToTodaysFile()
    {
        const string variable = "REMOTEFLASH_CLIENT_LOG_DIR";
        var previous = Environment.GetEnvironmentVariable(variable);
        var root = Directory.CreateTempSubdirectory();
        try
        {
            Environment.SetEnvironmentVariable(variable, root.FullName);
            ClientLog.Initialize();
            ClientLog.Info("test_event", ("reason", "ok"), ("detail", "line1\nline2"));
            var path = Path.Combine(root.FullName, ClientLogFiles.LogFileName(DateTime.Now));
            Assert.True(File.Exists(path));
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
            using var reader = new StreamReader(stream);
            var text = reader.ReadToEnd();
            Assert.Contains("] [info] [client] event=startup ", text);
            Assert.Contains("] [info] [client] event=test_event reason=ok detail=line1\\nline2", text);
            Assert.DoesNotContain("] [client] line2", text);
        }
        finally
        {
            ClientLog.Shutdown();
            Environment.SetEnvironmentVariable(variable, previous);
            try
            {
                root.Delete(recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
    [Fact]
    public void ClientLogDirectoryUsesLocalAppDataOnWindowsAndUserDirectoriesElsewhere()
    {
        Assert.Equal(Path.Combine("/data", "remoteflash", "logs"),
            ClientLogFiles.ResolveClientLogDirectory(true, false, null, "/data", "/home/user", null));
        Assert.Equal(Path.Combine("/home/user", "Library", "Logs", "remoteflash"),
            ClientLogFiles.ResolveClientLogDirectory(false, true, null, "/data", "/home/user", null));
        Assert.Equal(Path.Combine("/state", "remoteflash", "logs"),
            ClientLogFiles.ResolveClientLogDirectory(false, false, null, "/data", "/home/user", "/state"));
        Assert.Equal(Path.Combine("/home/user", ".local", "state", "remoteflash", "logs"),
            ClientLogFiles.ResolveClientLogDirectory(false, false, null, "/data", "/home/user", null));
        Assert.Equal("/override/logs",
            ClientLogFiles.ResolveClientLogDirectory(true, false, "/override/logs", "/data", "/home/user", null));
    }

    [Theory]
    [InlineData("client_2026-12-17.log", true)]
    [InlineData("client_2024-02-29.log", true)]
    [InlineData("client_2023-02-29.log", false)]
    [InlineData("client_2026-2-8.log", false)]
    [InlineData("client_2026-13-08.log", false)]
    [InlineData("client_9999-99-99.log", false)]
    [InlineData("host_2026-12-17.log", false)]
    [InlineData("client_2026-12-17.log.bak", false)]
    [InlineData("CLIENT_2026-12-17.log", false)]
    public void ClientLogNamesAcceptOnlyValidDatedClientFiles(string name, bool valid) =>
        Assert.Equal(valid, ClientLogFiles.IsClientLogName(name));

    [Fact]
    public void ClientLogPruneKeepsThirtyOneCalendarDaysAndOnlyMatchingRegularFiles()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var directory = root.FullName;
            // 2026-12-17 minus 30 days = 2026-11-17 (kept); 2026-11-16 is removed.
            File.WriteAllText(Path.Combine(directory, "client_2026-11-16.log"), "old");
            File.WriteAllText(Path.Combine(directory, "client_2026-11-17.log"), "boundary");
            File.WriteAllText(Path.Combine(directory, "client_2026-12-17.log"), "today");
            File.WriteAllText(Path.Combine(directory, "client_2027-01-05.log"), "future");
            File.WriteAllText(Path.Combine(directory, "client_2026-02-30.log"), "invalid date");
            File.WriteAllText(Path.Combine(directory, "host_2026-11-16.log"), "other component");
            File.WriteAllText(Path.Combine(directory, "client_2026-11-16.log.bak"), "wrong suffix");
            Directory.CreateDirectory(Path.Combine(directory, "client_2020-01-01.log"));
            var target = Path.Combine(directory, "target.log");
            File.WriteAllText(target, "target");
            var link = Path.Combine(directory, "client_2020-01-02.log");
            var madeLink = false;
            try
            {
                File.CreateSymbolicLink(link, target);
                madeLink = true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
            {
            }

            var removed = ClientLogFiles.PruneClientLogs(directory, new DateTime(2026, 12, 17));

            Assert.Equal(1, removed);
            Assert.False(File.Exists(Path.Combine(directory, "client_2026-11-16.log")));
            Assert.True(File.Exists(Path.Combine(directory, "client_2026-11-17.log")));
            Assert.True(File.Exists(Path.Combine(directory, "client_2026-12-17.log")));
            Assert.True(File.Exists(Path.Combine(directory, "client_2027-01-05.log")));
            Assert.True(File.Exists(Path.Combine(directory, "client_2026-02-30.log")));
            Assert.True(File.Exists(Path.Combine(directory, "host_2026-11-16.log")));
            Assert.True(File.Exists(Path.Combine(directory, "client_2026-11-16.log.bak")));
            Assert.True(Directory.Exists(Path.Combine(directory, "client_2020-01-01.log")));
            if (madeLink)
            {
                Assert.True(File.Exists(link));
                Assert.True(File.Exists(target));
            }
            Assert.Equal(0, ClientLogFiles.PruneClientLogs(Path.Combine(root.FullName, "missing"),
                new DateTime(2026, 12, 17)));
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }

    [Fact]
    public void ClientLogLineHasTimestampLevelSourceAndNeverSplitsOnUserText()
    {
        var now = new DateTime(2026, 12, 17, 9, 8, 7, 65);
        var message = ClientLogFiles.FormatEventMessage("connect_failed",
            ("reason", "auth"), ("detail", "line1\r\nline2 \"quoted\""));
        var line = ClientLogFiles.FormatLine(now, "warning", "client", message);

        Assert.StartsWith("[2026-12-17 09:08:07.065] [warning] [client] event=connect_failed ", line);
        Assert.Contains("reason=auth", line);
        Assert.Contains("detail=\"line1\\r\\nline2 \\\"quoted\\\"\"", line);
        Assert.DoesNotContain("\n", line);
        Assert.DoesNotContain("\r", line);
        Assert.Equal("event=x key=\"a b\"",
            ClientLogFiles.FormatEventMessage("x", ("key", "a b")));
    }

    [Fact]
    public void LogFolderEntriesUseTheApprovedLocalizedLabels()
    {
        var manager = new ResourceManager(typeof(Strings));
        var chinese = CultureInfo.GetCultureInfo("zh-Hans");
        Assert.Equal("Open client log folder", manager.GetString(nameof(Strings.OpenClientLogFolder), CultureInfo.InvariantCulture));
        Assert.Equal("打开客户端日志文件夹", manager.GetString(nameof(Strings.OpenClientLogFolder), chinese));
        Assert.Equal("Open host log folder", manager.GetString(nameof(Strings.OpenHostLogFolder), CultureInfo.InvariantCulture));
        Assert.Equal("打开主机日志文件夹", manager.GetString(nameof(Strings.OpenHostLogFolder), chinese));
    }

    [Fact]
    public void HostLogFolderSelectionMirrorsPortableServiceAndDeniedModes()
    {
        var root = Directory.CreateTempSubdirectory();
        try
        {
            var portable = root.CreateSubdirectory("portable").FullName;
            var service = root.CreateSubdirectory("service").FullName;
            File.WriteAllText(Path.Combine(portable, "host_2026-12-08.log"), "x");
            File.WriteAllText(Path.Combine(service, "host_2026-12-09.log"), "x");

            var activeService = HostManager.SelectDiagnosticLogFolder(serviceActive: true, portableActive: false,
                serviceInstalled: true, portable, service);
            Assert.Equal(DiagnosticLogFolderLookupStatus.FoundService, activeService.Status);
            Assert.Equal(service, activeService.Directory);

            var portableOnly = HostManager.SelectDiagnosticLogFolder(serviceActive: false, portableActive: true,
                serviceInstalled: true, portable, service);
            Assert.Equal(DiagnosticLogFolderLookupStatus.FoundPortable, portableOnly.Status);
            Assert.Equal(portable, portableOnly.Directory);

            var denied = HostManager.SelectDiagnosticLogFolder(serviceActive: true, portableActive: false,
                serviceInstalled: true, portable, service, directory =>
                    directory == service ? throw new UnauthorizedAccessException() : null);
            Assert.Equal(DiagnosticLogFolderLookupStatus.ServiceAccessDenied, denied.Status);
            Assert.Null(denied.Directory);

            var missing = HostManager.SelectDiagnosticLogFolder(serviceActive: false, portableActive: false,
                serviceInstalled: false, Path.Combine(root.FullName, "missing"), service);
            Assert.Equal(DiagnosticLogFolderLookupStatus.NotFound, missing.Status);
            Assert.Null(missing.Directory);
        }
        finally
        {
            root.Delete(recursive: true);
        }
    }
}
